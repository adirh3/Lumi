using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Copilot;
using Lumi.Features.Factory;
using Lumi.Localization;
using Lumi.Mobile.Appearance;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Appearance;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.UI;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// The whole phone feature end to end: the real desktop server, over a real socket, driven by the
/// real mobile client and the real mobile view models. Nothing is substituted — if pairing,
/// authorization, projection, live push or a remote command breaks, one of these fails.
///
/// <para>Everything runs on a pumped Avalonia UI thread because the command router marshals to
/// <c>Dispatcher.UIThread</c>, exactly as it does in the shipping app.</para>
/// </summary>
[Collection("Headless UI")]
public sealed class RemoteEndToEndTests
{
    private sealed class Rig : IAsyncDisposable
    {
        public required DataStore DataStore { get; init; }
        public required MainViewModel Main { get; init; }
        public required LumiRemoteServer Server { get; init; }
        public required LumiRemoteClient Client { get; init; }
        public required MobileSettingsStore PhoneStore { get; init; }
        public required MobileShellViewModel Shell { get; init; }

        public string BaseUrl => $"http://127.0.0.1:{Server.Port}";

        public async ValueTask DisposeAsync()
        {
            await Shell.DisposeAsync();
            await Server.DisposeAsync();
            Main.Dispose();
        }
    }

    /// <summary>
    /// Builds a desktop + phone pair and runs <paramref name="body"/> to completion on the UI thread.
    ///
    /// <para><c>HeadlessUnitTestSession.Dispatch(Func&lt;Task&gt;)</c> cannot be used for this. It
    /// abandons an async body at its first yielding await and returns, so the test finished green in
    /// ~400 ms while every assertion past the first <c>await</c> — which here is all of them, since
    /// each test starts by pairing over a real socket — never ran at all. The body is started
    /// explicitly and the dispatcher is pumped until it genuinely finishes; pumping is required
    /// because the server marshals commands through <c>Dispatcher.UIThread.InvokeAsync</c>, so the
    /// UI thread must keep servicing work while the body waits on it.</para>
    /// </summary>
    private static async Task RunAsync(
        Func<Rig, Task> body,
        Action<AppData>? seed = null,
        Func<IReadOnlySet<IPAddress>>? tailscaleAddressProvider = null,
        IDesktopPresenceProbe? presence = null,
        WebPushSender? webPush = null,
        ChatStore? chatStore = null,
        RemoteTailscaleServe? tailscaleServe = null,
        AgentRuntime? agent = null)
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(() =>
        {
            try
            {
                var work = RunBodyAsync();
                PumpUntilComplete(work, TimeSpan.FromMinutes(2));
                work.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, CancellationToken.None);

        failure?.Throw();
        return;

        async Task RunBodyAsync()
        {
            Rig? rig = null;
            try
            {
                rig = CreateRig(seed, tailscaleAddressProvider, presence, webPush, chatStore, tailscaleServe, agent);
                await body(rig);
            }
            finally
            {
                if (rig is not null)
                {
                    // MainViewModel initializes the shared test Copilot service in the background.
                    // Give that startup a chance to finish before tearing down this rig; otherwise
                    // the next real send can coalesce onto work abandoned by the previous test.
                    var settleDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                    while (rig.Main.IsConnecting && DateTime.UtcNow < settleDeadline)
                        await Task.Delay(20);

                    await rig.DisposeAsync();
                }
            }
        }
    }

    /// <summary>Runs queued UI-thread work until <paramref name="task"/> completes.</summary>
    private static void PumpUntilComplete(Task task, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();

            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The end-to-end body did not finish within the timeout.");

            Thread.Sleep(1);
        }
    }

    private static Rig CreateRig(
        Action<AppData>? seed,
        Func<IReadOnlySet<IPAddress>>? tailscaleAddressProvider,
        IDesktopPresenceProbe? presence = null,
        WebPushSender? webPush = null,
        ChatStore? chatStore = null,
        RemoteTailscaleServe? tailscaleServe = null,
        AgentRuntime? agent = null)
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                AutoSaveChats = chatStore is not null,
                EnableMemoryAutoSave = false,
                UserName = "Adir",
                RemoteAccessEnabled = true,
                // MUST be an explicit free port, never 0. LumiRemoteServer.Start treats a
                // non-positive port as "use the production default" (47653) and only falls back to
                // an ephemeral one if that bind fails — so 0 here made every test deterministically
                // seize the real companion port. A phone paired to the developer's own Lumi then
                // reconnected into the test server, which knows no devices, got a 401 and silently
                // dropped its pairing token.
                RemoteAccessPort = FreePort()
            }
        };

        seed?.Invoke(data);

        var skillsDirectory = Path.Combine(TestProfile.Root, "remote-e2e-skills", Guid.NewGuid().ToString("N"));
        var dataStore = chatStore is null
            ? new DataStore(data, skillsDirectory)
            : new DataStore(data, chatStore, skillsDirectory);
        var surfaces = agent is null ? null : new ChatSurfaceRegistry();
        var main = new MainViewModel(
            dataStore,
            TestCopilot.Shared,
            new UpdateService(),
            chatSurfaceRegistry: surfaces,
            chatSessionStore: surfaces is null ? null : new ChatSessionStore(dataStore, TestCopilot.Shared, surfaces, static (vm, chat) => vm.LoadChatAsync(chat),
                agentRuntimes: new AgentRuntimeRegistry(TestCopilot.Shared, agent!)),
            initializeCopilotOnStartup: false);
        var server = tailscaleAddressProvider is null && presence is null && webPush is null && tailscaleServe is null
            ? new LumiRemoteServer(dataStore, main)
            : new LumiRemoteServer(
                dataStore,
                main,
                tailscaleAddressProvider ?? LumiRemoteServer.GetVerifiedTailscaleAddresses,
                presence,
                webPush, tailscaleServe);
        main.SettingsVM.AttachRemoteServer(server);
        Assert.False(server.IsRunning);
        server.Start();

        var client = new LumiRemoteClient("test-device", "Test Phone");
        var phoneStore = new MobileSettingsStore(NewTempDir());
        // The offer to keep chats follows pairing a moment later, and Back would answer it first.
        var phone = phoneStore.Load();
        phone.KeepChatsPromptAnswered = true;
        phoneStore.Save(phone);
        var shell = new MobileShellViewModel(client, new LumiDiscoveryClient(), phoneStore);

        return new Rig
        {
            DataStore = dataStore,
            Main = main,
            Server = server,
            Client = client,
            PhoneStore = phoneStore,
            Shell = shell
        };
    }

    private static string NewTempDir() =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lumi-remote-e2e", Guid.NewGuid().ToString("n"));

    private sealed class SideQuestionAgent() : AcpAgentTests.Recorder(new() { HasIsolatedHelpers = true }), IAgentService
    {
        public List<string> Prompts { get; } = [];
        public CancellationToken LastToken { get; private set; }
        public TaskCompletionSource<string?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<string?> IAgentService.RunHelperAsync(LightweightSessionOptions options, string prompt, TimeSpan timeout, CancellationToken ct)
        {
            Assert.Equal(AiFeatureIds.SideQuestions, options.Feature);
            Assert.Null(options.Tools);
            Prompts.Add(prompt);
            LastToken = ct;
            options.OnChunk!("Part one");
            return Prompts.Count == 1 ? Answer.Task.WaitAsync(ct) : new TaskCompletionSource<string?>().Task.WaitAsync(ct);
        }
    }

    [Fact]
    public Task AskLumiInDevicesStreamsOnlyToTheAskingCardAndStopsWithoutChangingTheChat() => RunAsync(async viewer =>
    {
        var chat = new Chat { Title = "Analysis", MessageCount = 2 };
        chat.Messages.Add(new() { Role = "user", Content = "Compare them." });
        chat.Messages.Add(new() { Role = "assistant", Content = "The second is faster." });
        var agent = new SideQuestionAgent();
        await using var host = CreateRig(data =>
        {
            data.Chats.Add(chat);
            data.Settings.AiFeatureModels[AiFeatureIds.SideQuestions] = "agent:local";
        }, null, agent: new AgentRuntime("local", "Local", agent));
        await OpenComputerAsync(viewer.Main.Hub, host);
        var shell = viewer.Main.Hub.Session!;
        var window = new Window { Width = 1100, Height = 800, Content = new RemoteChatHost { DataContext = shell } };
        window.Show();
        try
        {
            await WaitAsync(() => shell.IsConnected, "the paired computer");
            shell.OpenLinkedChat(chat.Id);
            await WaitAsync(() => shell.Chat.CanAskLumi && Answer() is not null, "the confirmed answer");
            var answer = Answer()!;
            Assert.True(answer.CanAsk);
            shell.Chat.PromptText = "Unsent";
            answer.RaiseEvent(new StrataAskRequestedEventArgs(StrataChatMessage.AskRequestedEvent, "second"));
            var card = Assert.Single(window.GetVisualDescendants().OfType<SideChatHost>());
            var side = Assert.IsType<SideChatSession>(card.Content);
            Assert.Equal("second", side.Selection);
            side.Draft = "Why?";
            var sending = side.SendCommand.ExecuteAsync(null);
            await WaitAsync(() => sending.IsCompleted || side.Turns.SingleOrDefault()?.Answer == "Part one", "partial answer");
            Assert.Null(side.Error);
            Assert.False(sending.IsCompleted);
            var prompt = Assert.Single(agent.Prompts);
            Assert.Contains("The second is faster.", prompt);
            Assert.Contains("Selected text: second", prompt);
            Assert.Contains("Latest question: Why?", prompt);
            Assert.DoesNotContain("Unsent", prompt);
            agent.Answer.SetResult("The final answer.");
            await sending;
            Assert.Equal("The final answer.", Assert.Single(side.Turns).Answer);
            side.Draft = "How much?";
            var followUp = side.SendCommand.ExecuteAsync(null);
            await WaitAsync(() => agent.Prompts.Count == 2, "the follow-up");
            Assert.Contains("Answer: The final answer.", agent.Prompts[1]);
            side.SendCommand.Cancel();
            await followUp;
            await WaitAsync(() => agent.LastToken.IsCancellationRequested, "the PC to stop only its helper");
            Assert.Equal("How much?", side.Draft);
            Assert.Equal("Unsent", shell.Chat.PromptText);
            Assert.Equal(2, chat.Messages.Count);
            Assert.NotEqual(chat.Id, host.Main.ChatVM.CurrentChat?.Id);
        }
        finally
        {
            window.Close();
        }

        StrataChatMessage? Answer() => window.GetVisualDescendants().OfType<StrataChatMessage>()
            .FirstOrDefault(message => message.DataContext is AssistantItemViewModel);
    });

    [Fact]
    public Task PromptCompletion_ReturnsOneScopedMatchOnlyToPairedDevices()
    {
        var project = new Project { Name = "Review" };
        return RunAsync(async rig =>
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var response = await http.PostAsync(rig.BaseUrl + RemoteProtocol.Routes.PromptCompletion, null);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

            await PairAsync(rig);
            Assert.Equal("Review the current changes",
                await rig.Client.FindPromptCompletionAsync("Review", project.Id, CancellationToken.None));
            Assert.Equal("Please check the current changes",
                await rig.Client.FindPromptCompletionAsync("Please check the curr", project.Id, CancellationToken.None));
            Assert.Equal("", await rig.Client.FindPromptCompletionAsync("Review", null, CancellationToken.None));

            using var oversized = new HttpRequestMessage(HttpMethod.Post, rig.BaseUrl + RemoteProtocol.Routes.PromptCompletion);
            oversized.Headers.TryAddWithoutValidation(RemoteProtocol.DeviceTokenHeader, rig.Client.Token);
            oversized.Content = new StringContent(new string('x', RemotePromptCompletion.MaxJsonBytes + 1));
            using var rejected = await http.SendAsync(oversized, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
        }, data =>
        {
            data.Projects.Add(project);
            data.Chats.Add(new Chat
            {
                ProjectId = project.Id,
                Messages =
                [
                    new() { Role = "user", Content = "Review the current changes" },
                    new() { Role = "user", Content = "Review the current changes" }
                ]
            });
        });
    }

    [Fact]
    public Task BrowserSignInReturnToApiOpensThePwaWithoutAuthorizingTheDevice() => RunAsync(async rig =>
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        using var navigation = new HttpRequestMessage(HttpMethod.Get, rig.BaseUrl + RemoteProtocol.Routes.Snapshot);
        navigation.Headers.Add("Sec-Fetch-Mode", "navigate");
        navigation.Headers.Add("Sec-Fetch-Dest", "document");
        navigation.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
        using var landing = await http.SendAsync(navigation);

        Assert.Equal(HttpStatusCode.Found, landing.StatusCode);
        Assert.Equal("/app/", landing.Headers.Location?.OriginalString);
        Assert.Contains("no-store", landing.Headers.CacheControl?.ToString());
        Assert.Empty(rig.DataStore.SnapshotRemotePairedDevices());

        using var api = await http.GetAsync(rig.BaseUrl + RemoteProtocol.Routes.Snapshot);
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        Assert.Null(api.Headers.Location);
        using var events = await http.GetAsync(rig.BaseUrl + RemoteProtocol.Routes.Events);
        Assert.Equal(HttpStatusCode.Unauthorized, events.StatusCode);
        using var htmlFetch = new HttpRequestMessage(HttpMethod.Get, rig.BaseUrl + RemoteProtocol.Routes.Snapshot);
        htmlFetch.Headers.Add("Sec-Fetch-Mode", "cors");
        htmlFetch.Headers.Add("Sec-Fetch-Dest", "empty");
        htmlFetch.Headers.Accept.ParseAdd("text/html");
        using var deniedFetch = await http.SendAsync(htmlFetch);
        Assert.Equal(HttpStatusCode.Unauthorized, deniedFetch.StatusCode);
        using var wrongHost = new HttpRequestMessage(HttpMethod.Get, rig.BaseUrl + RemoteProtocol.Routes.Snapshot);
        wrongHost.Headers.Host = "untrusted.example";
        wrongHost.Headers.Add("Sec-Fetch-Mode", "navigate");
        wrongHost.Headers.Add("Sec-Fetch-Dest", "document");
        using var deniedHost = await http.SendAsync(wrongHost);
        Assert.Equal(HttpStatusCode.Forbidden, deniedHost.StatusCode);
        using var command = new HttpRequestMessage(HttpMethod.Post, rig.BaseUrl + RemoteProtocol.Routes.Command)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        command.Headers.Add("Sec-Fetch-Mode", "navigate");
        command.Headers.Add("Sec-Fetch-Dest", "document");
        command.Headers.ExpectContinue = true;
        using var deniedCommand = await http.SendAsync(command, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Unauthorized, deniedCommand.StatusCode);

        await PairAsync(rig);
        Assert.NotNull(await rig.Client.GetSnapshotAsync(CancellationToken.None));
    });

    [Fact]
    public Task TunnelCredentialRouteRequiresPairingAndAnActivePrivateTunnel() => RunAsync(async rig =>
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var url = rig.BaseUrl + RemoteProtocol.Routes.TunnelAccess;
        using var anonymous = await http.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await PairAsync(rig);
        http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceTokenHeader, rig.Client.Token);
        http.DefaultRequestHeaders.Add("Origin", "https://other-47653.inc1.devtunnels.ms");
        using var pairedLan = await http.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.Forbidden, pairedLan.StatusCode);
        using var wrongMethod = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.StatusCode);
    });

#if WINDOWS
    [Fact]
    public Task LiveBrowserGrantsDefaultOnForPhonesAndAreOriginBoundAndSingleUse() => RunAsync(async rig =>
    {
        var chat = new Chat { Title = "Only this chat", Messages = [new() { Role = "user", Content = "Sample" }] };
        rig.DataStore.Data.Chats.Add(chat);
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        var browser = rig.Main.ChatVM.GetOrCreateBrowserService(chat.Id);
        var url = rig.BaseUrl + RemoteProtocol.Routes.BrowserTicket + "?chatId=" + chat.Id;
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var anonymous = await http.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await PairAsync(rig);
        http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceTokenHeader, rig.Client.Token);
        http.DefaultRequestHeaders.Add("Origin", rig.BaseUrl);
        var device = Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
        Assert.True(device.AllowLiveBrowser);
        Assert.True(await rig.Server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, false));
        using var unapproved = await http.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.Forbidden, unapproved.StatusCode);
        using var upload = new HttpRequestMessage(HttpMethod.Post,
            $"{rig.BaseUrl}{RemoteProtocol.Routes.Upload}?chatId={chat.Id}&browserField={Guid.NewGuid()}")
        {
            Content = new ByteArrayContent("unused"u8.ToArray())
        };
        upload.Headers.Add(RemoteProtocol.UploadFileNameHeader, Convert.ToBase64String("file.txt"u8.ToArray()));
        upload.Headers.ExpectContinue = true;
        using var missingField = await http.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Conflict, missingField.StatusCode);
        Assert.False(await rig.Server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt.AddSeconds(-1), true));
        Assert.True(await rig.Server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, true));
        rig.DataStore.Data.Settings.RemoteAllowInsecureLan = true;
        using var insecure = await http.PostAsync(url, null);
        Assert.Equal(HttpStatusCode.Forbidden, insecure.StatusCode);
        rig.DataStore.Data.Settings.RemoteAllowInsecureLan = false;
        using var noBrowser = await http.PostAsync(url.Replace(chat.Id.ToString(), Guid.NewGuid().ToString()), null);
        Assert.Equal(HttpStatusCode.NotFound, noBrowser.StatusCode);
        using var response = await http.PostAsync(url, null);
        var grant = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), RemoteJsonContext.Default.RemoteBrowserTicket);
        Assert.NotNull(grant?.Ticket);
        Assert.False(browser.HasLiveView);
        var endpoint = new Uri($"ws://127.0.0.1:{rig.Server.Port}{RemoteProtocol.Routes.BrowserLive}");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ClientWebSocket Socket(string origin)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", origin);
            socket.Options.AddSubProtocol(RemoteBrowser.Protocol);
            socket.Options.AddSubProtocol(RemoteBrowser.TicketPrefix + grant.Ticket);
            return socket;
        }
        using var wrongOrigin = Socket("https://other.example");
        await Assert.ThrowsAsync<WebSocketException>(() => wrongOrigin.ConnectAsync(endpoint, deadline.Token));
        using var accepted = Socket(rig.BaseUrl);
        await accepted.ConnectAsync(endpoint, deadline.Token);
        Assert.Equal(RemoteBrowser.Protocol, accepted.SubProtocol);
        var (type, _) = await RemoteBrowser.ReceiveAsync(accepted, new byte[4096], deadline.Token);
        Assert.Equal(WebSocketMessageType.Text, type);
        Assert.True(browser.HasLiveView);
        using var duplicate = Socket(rig.BaseUrl);
        await Assert.ThrowsAsync<WebSocketException>(() => duplicate.ConnectAsync(endpoint, deadline.Token));
        Assert.True(await rig.Server.RevokeDeviceAsync(device.DeviceId));
        await WaitAsync(() => !browser.HasLiveView, "the live view to stop when the phone is unpaired");
    });

    [Fact]
    public Task LiveBrowserStaysOffWhenTheSamePhonePairsAgainAfterOptingOut() => RunAsync(async rig =>
    {
        Assert.True((await rig.Client.PairAsync(rig.BaseUrl, rig.Server.BeginPairing(), default)).Ok);
        var device = Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
        Assert.True(await rig.Server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, false));
        Assert.True((await rig.Client.PairAsync(rig.BaseUrl, rig.Server.BeginPairing(), default)).Ok);
        Assert.False(Assert.Single(rig.DataStore.SnapshotRemotePairedDevices()).AllowLiveBrowser);
    });
#endif

    /// <summary>Reserves a port from the OS ephemeral range so parallel runs never collide.</summary>
    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    private static async Task PairAsync(Rig rig)
    {
        var code = rig.Server.BeginPairing();
        var bootstrapSnapshot = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(RemoteEventFrame frame)
        {
            if (frame.Event == RemoteProtocol.Events.Snapshot)
                bootstrapSnapshot.TrySetResult();
        }

        rig.Shell.Connect.ManualAddress = rig.BaseUrl;
        await rig.Shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);

        rig.Client.FrameReceived += OnFrame;
        try
        {
            rig.Shell.Connect.PairingCode = code;
            await rig.Shell.Connect.SubmitCodeCommand.ExecuteAsync(null);

            Assert.True(rig.Shell.IsPaired, rig.Shell.Connect.ErrorText ?? "pairing failed");
            await bootstrapSnapshot.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            rig.Client.FrameReceived -= OnFrame;
        }
    }

    /// <summary>Opens <paramref name="host"/> in the window with the code it shows.</summary>
    private static async Task OpenComputerAsync(HubViewModel hub, Rig host, string? address = null)
    {
        hub.Open();
        hub.Address = address ?? host.BaseUrl;
        await hub.ConnectCommand.ExecuteAsync(null);
        Assert.True(hub.PairTarget is not null, hub.Error);
        hub.Code = host.Server.BeginComputerPairing();
        await hub.PairCommand.ExecuteAsync(null);
        Assert.Null(hub.Error);
    }

    private static Rig CreateAnsweringComputer()
    {
        var agent = new AgentRuntime("local", "Local", AcpPeer.Service());
        return CreateRig(data =>
        {
            data.Settings.DeviceName = "Office";
            data.Settings.HubEnabled = true;
            data.Settings.DefaultAgentModel = agent.Selection("flash");
            data.Settings.SuggestFollowUps = false;
            data.Settings.NotificationsEnabled = false;
        }, null, agent: agent);
    }

    [SkippableFact]
    public Task AskLumiToolReturnsOnlyTheOtherComputersAnswerAndFollowsUpWithoutSwitchingWindows() => RunAsync(async viewer =>
    {
        await using var host = CreateAnsweringComputer();
        var hub = viewer.Main.Hub;
        await OpenComputerAsync(hub, host);
        await WaitAsync(() => hub.Session?.IsConnected == true, "the paired computer");
        await hub.LocalCommand.ExecuteAsync(null);
        var desktop = host.Main.ChatVM;
        desktop.PromptText = "Unsent at work";
        viewer.Main.ChatVM.PromptText = "Local draft";
        var tool = Assert.Single(ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(viewer.Main.ChatVM), t => t.Name == "ask_lumi");
        Assert.DoesNotContain(ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(viewer.Main.ChatVM,
            new LumiAgent { ToolNames = ["read_chat"] }), t => t.Name == "ask_lumi");

        var listed = await Call("list");
        var paired = Assert.Single(viewer.DataStore.Data.Settings.HubComputers);
        Assert.Contains("Office", listed);
        Assert.Contains(paired.HostId.ToString(), listed);
        Assert.DoesNotContain(host.BaseUrl, listed);
        Assert.DoesNotContain(Assert.Single(host.DataStore.SnapshotRemotePairedDevices()).Token, listed);

        const string request = "js{ think('private'); state.build = '42'; say(offered.lumi.includes('ask_lumi') ? 'loop' : 'Build passed.'); }js";
        var result = await Call("ask", "office", request);
        Assert.EndsWith("Build passed.", result);
        Assert.DoesNotContain("private", result);
        var conversation = Assert.Single(host.DataStore.Data.Chats);
        var first = Assert.IsType<string>(conversation.LastRemoteRequestId);
        Assert.Contains(first, result);
        var sent = Assert.Single(conversation.Messages, m => m.Role == "user");
        Assert.Equal(request, sent.Content);
        Assert.Null(sent.SenderChatId);
        Assert.Equal("Lumi · Home", RemoteChatSender.TitleOf(sent.Author));
        Assert.Equal(paired.DeviceId, conversation.LastRemoteDeviceId);
        Assert.Null(typeof(ChatViewModel).GetMethod("CreateMemoryCheckpoint", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(desktop, [conversation]));

        var accepted = await Call("ask", paired.HostId.ToString(), "js{ say('Build ' + state.build); }js", first, 0);
        Assert.Contains("accepted", accepted);
        var second = Assert.IsType<string>(conversation.LastRemoteRequestId);
        Assert.NotEqual(first, second);
        Assert.Contains(second, accepted);
        Assert.EndsWith("Build 42", await Call("status", "Office", questionId: second, waitSeconds: 20));
        Assert.DoesNotContain("Build 42", await Call("status", "Office", questionId: first, failure: true));
        Assert.Single(host.DataStore.Data.Chats);
        Assert.Equal(2, conversation.Messages.Count(m => m.Role == "user"));
        Assert.Same(desktop, host.Main.ChatVM);
        Assert.NotEqual(conversation.Id, host.Main.ActiveChatId);
        Assert.Equal("Unsent at work", desktop.PromptText);
        Assert.Equal("Local draft", viewer.Main.ChatVM.PromptText);
        Assert.Null(hub.Session);

        // The user's own turn gets the tool back, but the old question cannot see or follow it.
        Assert.True(await host.Main.OpenChatByIdAsync(conversation.Id));
        var owner = host.Main.ChatVM;
        owner.PromptText = "js{ say(offered.lumi.includes('ask_lumi') ? 'Ask Lumi restored' : 'Ask Lumi missing'); }js";
        await owner.SendMessageCommand.ExecuteAsync(null);
        await WaitAsync(() => !conversation.IsRunning, "the user's own reply");
        Assert.Equal("Ask Lumi restored", ChatViewModel.LatestAnswerText(conversation));
        Assert.DoesNotContain("Ask Lumi restored", await Call("status", "Office", questionId: second, failure: true));
        await Call("ask", "Office", "More", second, failure: true);
        Assert.Equal("Ask Lumi restored", conversation.Messages[^1].Content);
        Assert.True(await host.Server.RevokeDeviceAsync(paired.DeviceId));
        await Call("ask", "Office", "No longer paired", failure: true);
        Assert.Single(host.DataStore.Data.Chats);

        async Task<string> Call(string action, string? device = null, string? message = null, string? questionId = null,
            int? waitSeconds = null, bool failure = false)
        {
            var response = Assert.IsType<ToolResultAIContent>(await tool.InvokeAsync(new Microsoft.Extensions.AI.AIFunctionArguments
            {
                ["action"] = action, ["device"] = device, ["message"] = message,
                ["questionId"] = questionId, ["waitSeconds"] = waitSeconds
            }));
            Assert.True(response.Result.ResultType == (failure ? "failure" : "success"), response.Result.TextResultForLlm);
            return response.Result.TextResultForLlm!;
        }
    }, data =>
    {
        data.Settings.HubEnabled = true;
        data.Settings.DeviceName = "Home";
    });

    [SkippableFact]
    public Task AskLumiFollowsUpInTheProjectTheUserMovedTheConversationTo() => RunAsync(async viewer =>
    {
        await using var host = CreateAnsweringComputer();
        var project = new Project { Name = "Builds", WorkingDirectory = TestProfile.Root, Instructions = "BUILD_CONTEXT" };
        host.DataStore.Data.Projects.Add(project);
        await OpenComputerAsync(viewer.Main.Hub, host);
        await WaitAsync(() => viewer.Main.Hub.Session?.IsConnected == true, "the paired computer");
        var client = viewer.Main.Hub.Session!.Client;
        var first = new RemoteCommand(RemoteProtocol.Actions.AskLumi).With("message", "js{ say('Ready'); }js");
        var accepted = await client.SendCommandAsync(first, default);
        Assert.True(accepted.Ok, accepted.Error);
        var chat = Assert.Single(host.DataStore.Data.Chats);
        await WaitAsync(() => !chat.IsSessionActive, "the first question to finish");
        Assert.True(await host.Main.OpenChatByIdAsync(chat.Id));
        host.Main.ChatVM.SetProjectId(project.Id);

        var next = new RemoteCommand(RemoteProtocol.Actions.AskLumi).With("questionId", first.RequestId)
            .With("message", "js{ say(setup._meta.instructions.includes('BUILD_CONTEXT') ? 'In Builds' : 'Wrong project'); }js");
        var result = await client.SendCommandAsync(next, default);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(chat.Id, result.ChatId);
        await WaitAsync(() => !chat.IsRunning, "the follow-up in the project");
        Assert.Equal("In Builds", ChatViewModel.LatestAnswerText(chat));
    });

    [SkippableFact]
    public Task AskLumiCanAddressEachPairingOfTheSameComputer() => RunAsync(async viewer =>
    {
        await using var host = CreateAnsweringComputer();
        var hub = viewer.Main.Hub;
        await OpenComputerAsync(hub, host);
        await WaitAsync(() => hub.Session?.IsConnected == true, "the first pairing");
        await OpenComputerAsync(hub, host, host.BaseUrl.Replace("127.0.0.1", "localhost"));
        await WaitAsync(() => hub.Session?.IsConnected == true, "the second pairing");
        await hub.LocalCommand.ExecuteAsync(null);
        var tool = Assert.Single(ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(viewer.Main.ChatVM), t => t.Name == "ask_lumi");
        var listed = Assert.IsType<ToolResultAIContent>(await tool.InvokeAsync(new() { ["action"] = "list" }));
        var ids = System.Text.RegularExpressions.Regex.Matches(listed.Result.TextResultForLlm!, @"\(id: ([^)]+)\)")
            .Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal(2, ids.Length);
        Assert.NotEqual(ids[0], ids[1]);
        Assert.DoesNotContain("http", listed.Result.TextResultForLlm);
        var ask = Assert.IsType<ToolResultAIContent>(await tool.InvokeAsync(new()
            { ["action"] = "ask", ["device"] = ids[1], ["message"] = "js{ say('Here'); }js" }));
        Assert.EndsWith("Here", ask.Result.TextResultForLlm);
        var receipt = Assert.Single(host.DataStore.Data.Chats).LastRemoteRequestId;
        foreach (var id in ids)
        {
            var status = Assert.IsType<ToolResultAIContent>(await tool.InvokeAsync(new()
                { ["action"] = "status", ["device"] = id, ["questionId"] = receipt }));
            Assert.Equal(id == ids[1] ? "success" : "failure", status.Result.ResultType);
        }
    }, data => data.Settings.HubEnabled = true);

    [Theory]
    [InlineData("agent:disconnected")]
    [InlineData(null)]
    public Task AskLumiDoesNotCreateAnEmptyChatWhenTheDefaultModelIsUnavailable(string? agentModel) => RunAsync(async viewer =>
    {
        await using var host = CreateRig(data => data.Settings.HubEnabled = true, null);
        await OpenComputerAsync(viewer.Main.Hub, host);
        await WaitAsync(() => viewer.Main.Hub.Session?.IsConnected == true, "the paired computer");
        var settings = host.DataStore.Data.Settings;
        settings.DefaultAgentModel = agentModel;
        settings.PreferredModel = "gpt-6-luna";
        settings.UseBYOKOnly = agentModel is null;
        var result = await viewer.Main.Hub.Session!.Client.SendCommandAsync(
            new RemoteCommand(RemoteProtocol.Actions.AskLumi).With("message", "Hello"), default);
        Assert.False(result.Ok);
        Assert.NotEmpty(result.Error!);
        Assert.Empty(host.DataStore.Data.Chats);
    });

    [SkippableFact]
    public Task AskLumiDoesNotRepeatDeliveryOrAnswerOverTheUserWhenTheOtherComputerNeedsInput() => RunAsync(async viewer =>
    {
        await using var host = CreateAnsweringComputer();
        await OpenComputerAsync(viewer.Main.Hub, host);
        await WaitAsync(() => viewer.Main.Hub.Session?.IsConnected == true, "the paired computer");
        var client = viewer.Main.Hub.Session!.Client;
        var send = new RemoteCommand(RemoteProtocol.Actions.AskLumi).With("message",
            "js{ const answer = await call('ask_question', {question:'Which build?',options:['Debug','Release']}); say('Selected: ' + answer); }js");
        var accepted = await client.SendCommandAsync(send, default);
        Assert.True(accepted.Ok, accepted.Error);
        Assert.Equal(accepted.ChatId, (await client.SendCommandAsync(send, default)).ChatId);
        var chat = Assert.Single(host.DataStore.Data.Chats);
        Task<RemoteCommandResult> Read() => client.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.GetLumiReply)
            .With("questionId", send.RequestId).With("waitSeconds", "10"), default);
        var pending = await Read();
        Assert.Equal("needs_input", pending.Message);
        Assert.Null(pending.Text);
        var followUp = new RemoteCommand(RemoteProtocol.Actions.AskLumi)
            .With("message", "Don't interrupt").With("questionId", send.RequestId);
        Assert.False((await client.SendCommandAsync(followUp, default)).Ok);
        Assert.Single(chat.Messages, m => m.Role == "user");
        Assert.True(host.Main.ChatSurfaceRegistry.TryGetLiveOwner(chat.Id, out var owner));
        var question = Assert.Single(owner.GetPendingBlockingQuestions(chat));
        Assert.True(owner.TryAnswerPendingQuestion(question.QuestionId!, "Debug"));
        await WaitAsync(() => !chat.IsAwaitingInput, "the receiving chat to settle its question card");
        var reply = await Read();
        Assert.Equal("answered", reply.Message);
        Assert.Contains("Debug", reply.Text);
    });

    [Fact]
    public Task AskLumiRejectsAmbiguousAndOffNetworkDestinationsAndPhoneRequests() => RunAsync(async rig =>
    {
        var settings = rig.DataStore.Data.Settings;
        var tools = ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(rig.Main.ChatVM);
        Assert.DoesNotContain(tools, t => t.Name == "ask_lumi");
        rig.Main.SettingsVM.HubEnabled = true;
        settings.HubComputers.AddRange([
            new("Office", "http://100.81.1.1:47653", "one", Guid.NewGuid()),
            new("Office", "http://100.81.1.2:47653", "two", Guid.NewGuid()),
            new("Excluded", "http://192.168.1.2:47653", "three", Guid.NewGuid()),
            new("This computer", rig.BaseUrl, "four", settings.RemoteHostId)
        ]);
        var tool = Assert.Single(ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(rig.Main.ChatVM), t => t.Name == "ask_lumi");
        var result = Assert.IsType<ToolResultAIContent>(await tool.InvokeAsync(new() { ["action"] = "list" }));
        var listing = result.Result.TextResultForLlm!;
        Assert.DoesNotContain("Excluded", listing);
        Assert.DoesNotContain("This computer", listing);
        var ambiguous = Assert.IsType<ToolResultAIContent>(await tool.InvokeAsync(new()
            { ["action"] = "ask", ["device"] = "Office", ["message"] = "Hello" }));
        Assert.Equal("failure", ambiguous.Result.ResultType);
        Assert.Contains("More than one", ambiguous.Result.TextResultForLlm);

        await PairAsync(rig);
        var phone = new RemoteCommand(RemoteProtocol.Actions.AskLumi) { KeepHostInBackground = true }.With("message", "Hello");
        Assert.False((await rig.Client.SendCommandAsync(phone, default)).Ok);
        Assert.Empty(rig.DataStore.Data.Chats);
        rig.Main.SettingsVM.HubEnabled = false;
        var disabled = Assert.IsType<ToolResultAIContent>(await tool.InvokeAsync(new() { ["action"] = "list" }));
        Assert.Equal("failure", disabled.Result.ResultType);
    });

    [Fact]
    public Task HubSwitchKeepsDesktopDensityAndTheWindowsSidebarWidth() => RunAsync(async viewer =>
    {
        await using var host = CreateRig(data => data.Chats.Add(new Chat { Title = "Remote design notes" }), null);
        var hub = viewer.Main.Hub;
        var window = new MainWindow { Width = 820, Height = 720, DataContext = viewer.Main };
        window.Show();
        try
        {
            window.UpdateLayout();
            var sidebarWidth = window.FindControl<Border>("SidebarBorder")!.Bounds.Width;
            var local = window.GetVisualDescendants().OfType<StrataChatComposer>().Single(c => c.IsEffectivelyVisible);
            var localInput = local.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PART_Input");
            viewer.Main.SettingsVM.Devices!.OpenCommand.Execute(null);
            Assert.True(hub.IsOpen);
            await OpenComputerAsync(hub, host);
            await WaitAsync(() => hub.Session is { IsConnected: true, Launchpad.HasCategories: true } && !local.IsEffectivelyVisible,
                "the remote launchpad to arrive");
            window.UpdateLayout();
            var remote = Assert.Single(window.GetVisualDescendants().OfType<RemoteChatHost>());
            var drawer = remote.GetVisualDescendants().OfType<StrataNavigationDrawer>().Single();
            Assert.Equal(sidebarWidth, drawer.PanelWidth, 1);
            // The bell is called the same whichever computer shows.
            string? BellOf(Visual root, string name) => root.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name)
                .GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "UnreadSummaryLabel").Text;
            Assert.Equal(BellOf(window, "UnreadInboxToggle"), BellOf(remote, "DrawerInboxButton"));
            var categories = remote.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "LaunchpadCategories");
            Assert.True(categories.IsEffectivelyVisible);
            Assert.NotEmpty(categories.GetRealizedContainers());
            Assert.All(categories.GetRealizedContainers(), tab =>
                Assert.InRange(tab.TranslatePoint(new Point(tab.Bounds.Width, 0), categories)!.Value.X, 0, categories.Bounds.Width + 1));
            var actions = remote.GetVisualDescendants().OfType<Button>().Where(b => b.Name is
                "DrawerCollapseButton" or "DrawerNewChatButton" or "HeaderListButton" or "HeaderNewChatButton").ToArray();
            Assert.Equal(["DrawerCollapseButton", "DrawerNewChatButton"],
                actions.Where(b => b.IsEffectivelyVisible).Select(b => b.Name).Order());
            var composer = remote.GetVisualDescendants().OfType<StrataChatComposer>().Single(c => c.IsEffectivelyVisible);
            var remoteInput = composer.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PART_Input");
            Assert.Equal(localInput.FontSize, remoteInput.FontSize);
            Assert.Equal(localInput.FontFamily, remoteInput.FontFamily);
            Assert.False(composer.IsCompact);
            // What it says is as wide as in this window's own chats, so its lines break in the same places.
            var column = remote.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_ScrollContent");
            Assert.Equal(local.FindResource("Chat.ReadingColumnWidth"), column.MaxWidth - column.Padding.Left - column.Padding.Right);
            Assert.False(local.IsEffectivelyVisible);
            // The next words go to the chat that shows, on either computer.
            await WaitAsync(() => remoteInput.IsFocused, "the other computer's composer to take the keyboard");
            var heldEditor = ControlAutomationPeer.CreatePeerForElement(remoteInput);
            Assert.NotNull(heldEditor.GetParent());
            var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.Minus, command);
            Assert.Equal(90, viewer.Main.SettingsVM.UiScalePercent);
            window.KeyPressQwerty(PhysicalKey.Equal, command);
            Assert.Equal(100, viewer.Main.SettingsVM.UiScalePercent);
            var shell = hub.Session;
            shell.SelectPlace(MobilePlace.Settings);
            window.UpdateLayout();
            var settings = remote.GetVisualDescendants().OfType<Lumi.Mobile.Views.MobileSettingsView>().Single();
            Assert.True(settings.IsEffectivelyVisible);
            var page = settings.FindControl<StackPanel>("SettingsDetailContent")!.GetVisualDescendants().OfType<Control>().ToArray();
            Assert.True(page.Single(control => control.Name == "ChatDefaultsSettings").IsEffectivelyVisible);
            Assert.Contains(shell.HostName, page.OfType<TextBlock>().Single(text => text.Name == "ChatDefaultsHost").Text);
            Assert.False(settings.FindControl<Button>("SettingsAppearanceRow")!.IsEffectivelyVisible);
            Assert.False(settings.FindControl<ToggleSwitch>("SendWithEnterSwitch")!.IsEffectivelyVisible);
            Assert.True(settings.FindControl<TextBlock>("HubLocalSettingsHint")!.IsEffectivelyVisible);
            Assert.Same(shell, hub.Session);
            Assert.Equal(0, viewer.Main.SelectedNavIndex);
            // Its shortcuts work with the focus nowhere too.
            window.FocusManager!.Focus(null);
            window.KeyPressQwerty(PhysicalKey.K, command);
            Assert.True(shell.IsSearchPage);
            var search = remote.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "SearchField");
            await WaitAsync(() => search.IsFocused, "the other computer's search field to take the keyboard");
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var field = Assert.IsAssignableFrom<ControlAutomationPeer>(ControlAutomationPeer.CreatePeerForElement(search).GetParent());
            var header = Assert.IsAssignableFrom<ControlAutomationPeer>(field.GetParent());
            var fieldVisual = ElementComposition.GetElementVisual(field.Owner);
            var headerVisual = Assert.IsAssignableFrom<CompositionContainerVisual>(ElementComposition.GetElementVisual(header.Owner));
            Assert.Contains(fieldVisual, headerVisual.Children);
            Assert.Same(shell, search.DataContext);
            await hub.LocalCommand.ExecuteAsync(null);
            Assert.True(local.IsEffectivelyVisible);
            await WaitAsync(() => localInput.IsFocused, "this computer's composer to take the keyboard back");
            if (OperatingSystem.IsWindows())
            {
                // An accessibility client can still be holding the departed editor, including on a different page.
                Assert.Null(heldEditor.GetParent());
                Assert.Null(remoteInput.TemplatedParent);
                Assert.Null(remoteInput.ContextMenu);
                Assert.Null(field.GetParent());
                Assert.Null(search.DataContext);
                Assert.DoesNotContain(fieldVisual, headerVisual.Children);
                Assert.NotNull(localInput.ContextMenu);
            }
        }
        finally
        {
            window.Close();
        }
    }, data =>
    {
        data.Settings.IsOnboarded = true;
        data.Settings.HubEnabled = true;
        data.Settings.SidebarWidth = 308;
        data.Settings.ShowAnimations = false;
    });

    /// <summary>
    /// Another computer's chat lies exactly where this one's does: beside the list, beside the rail that stands in for a
    /// hidden one, and sharing the room with a file as with the Workspace. The two computers hide their list as one.
    /// </summary>
    [Fact]
    public Task AnotherComputersChatLiesWhereTheWindowsOwnDoes() => RunAsync(async viewer =>
    {
        var chat = new Chat { Title = "Shapes", PlanContent = "# Shapes\n\n- [x] Measure\n- [ ] Compare" };
        await using var host = CreateRig(data => data.Chats.AddRange([chat, new Chat { Title = "Unread", HasUnreadMessages = true }]), null);
        var file = Path.Combine(TestProfile.Root, $"shapes-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(file, "A line");
        var hub = viewer.Main.Hub;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = viewer.Main };
        window.Show();
        try
        {
            var local = window.FindControl<Panel>("LocalExperience")!;
            var own = new List<(Rect Chat, Rect? Panel)>();
            foreach (var hidden in new[] { false, true })
            {
                viewer.Main.IsSidebarCollapsed = hidden;
                own.Add(await AtRestAsync(local));
                Click(Part<Button>(local, "WorkspaceToggleButton"));
                await WaitAsync(() => ShapeOf(local).Panel is not null, "this computer's Workspace");
                own.Add(await AtRestAsync(local));
                viewer.Main.ChatVM.OpenFilePreview(file);
                own.Add(await AtRestAsync(local));
                Click(Part<Button>(local, "WorkspaceCloseButton"));
                await WaitAsync(() => ShapeOf(local).Panel is null, "the Workspace to close");
            }

            await OpenComputerAsync(hub, host);
            var remote = window.FindControl<Panel>("RemoteExperience")!;
            await WaitAsync(() => remote.Children is [{ IsHitTestVisible: true }] && !local.IsEffectivelyVisible, "the other computer to show");
            var shell = hub.Session!;
            shell.OpenLinkedChat(chat.Id);
            await WaitAsync(() => shell.Chat.ChatId == chat.Id && !shell.Chat.IsLoading, "its chat");

            // This window's list is hidden, so its own is too, and the rail has what the list and the header had.
            await AssertShapesAsync(own[3], own[4], own[5]);
            var rail = Part<StackPanel>(remote, "SidebarRail");
            Assert.DoesNotContain(remote.GetVisualDescendants().OfType<Button>(), b =>
                b is { Name: "HeaderListButton" or "HeaderNewChatButton", IsEffectivelyVisible: true });
            Assert.Equal("1", Assert.Single(rail.GetVisualDescendants().OfType<TextBlock>(), badge => badge.IsEffectivelyVisible).Text);
            Click(rail.Children.OfType<Button>().ElementAt(1));
            Assert.True(shell.IsJobsPlace && !rail.IsEffectivelyVisible);
            shell.SelectPlace(MobilePlace.Chats);
            window.UpdateLayout();
            Assert.True(rail.IsEffectivelyVisible);
            // Search has a Back of its own where the rail would be.
            shell.ShowPageCommand.Execute(nameof(MobilePage.Search));
            window.UpdateLayout();
            Assert.False(rail.IsEffectivelyVisible);
            shell.SelectPlace(MobilePlace.Chats);
            window.UpdateLayout();
            Assert.True(rail.IsEffectivelyVisible);

            Click(Part<Button>(remote, "SidebarToggleButton"));
            Assert.False(viewer.Main.IsSidebarCollapsed);
            await AssertShapesAsync(own[0], own[1], own[2]);
            Assert.False(rail.IsEffectivelyVisible);
            Click(Part<Button>(remote, "DrawerCollapseButton"));
            Assert.True(viewer.Main.IsSidebarCollapsed);

            // It leaves with the chat, and is back with it, at once.
            Click(Part<Button>(remote, "WorkspaceToggleButton"));
            await AtRestAsync(remote);
            shell.SelectPlace(MobilePlace.Jobs);
            Assert.False(Part<Panel>(remote, "FilePreviewHost").IsVisible);
            shell.SelectPlace(MobilePlace.Chats);
            Assert.True(Part<Panel>(remote, "FilePreviewHost").IsVisible && !shell.IsFilePreviewMoving);

            // Opened there, the Workspace is open here too.
            await hub.LocalCommand.ExecuteAsync(null);
            Assert.Equal(own[4], await AtRestAsync(local));

            async Task AssertShapesAsync((Rect, Rect?) alone, (Rect, Rect?) besideWorkspace, (Rect, Rect?) besideFile)
            {
                Assert.Equal(alone, await AtRestAsync(remote));
                shell.Chat.OpenFilePreviewCommand.Execute(new RemoteAttachment { FileName = "notes.md", Extension = ".md", MessageId = Guid.NewGuid() });
                // Its words make room as the pane slides in, as they do for the Workspace.
                Assert.True(shell.IsFilePreviewMoving && double.IsNaN(Part<Border>(remote, "ChatTranscriptSideInset").Width));
                Assert.Equal(besideFile, await AtRestAsync(remote));

                // Its plan opens there too, not in the sheet a phone has for it.
                shell.Chat.OpenPlanCommand.Execute(null);
                Assert.Equal(besideFile, await AtRestAsync(remote));
                Assert.Equal(("Shapes", "1 of 2 done"),
                    (Part<TextBlock>(remote, "ChatPageTitle").Text, Part<TextBlock>(remote, "ChatPageSubtitle").Text));
                Assert.DoesNotContain(remote.GetVisualDescendants().OfType<StrataBottomSheet>(), sheet => sheet.IsOpen);

                // Back from it is the Workspace, which only its button closes for good.
                Click(Part<Button>(remote, "ChatPageReturnButton"));
                Assert.Equal(besideWorkspace, await AtRestAsync(remote));
                Assert.False(viewer.DataStore.Data.Settings.WorkspacePanelOpen);
                Click(Part<Button>(remote, "WorkspaceCloseButton"));
                Assert.Equal(alone, await AtRestAsync(remote));
                Click(Part<Button>(remote, "WorkspaceToggleButton"));
                Assert.Equal(besideWorkspace, await AtRestAsync(remote));
                Assert.True(viewer.DataStore.Data.Settings.WorkspacePanelOpen);
                shell.Chat.OpenPlanCommand.Execute(null);
                Assert.Equal(besideFile, await AtRestAsync(remote));
                Click(Part<Button>(remote, "ChatPageCloseButton"));
                Assert.Equal(alone, await AtRestAsync(remote));
                Assert.False(viewer.DataStore.Data.Settings.WorkspacePanelOpen);
            }
        }
        finally
        {
            window.Close();
            File.Delete(file);
        }

        // Lists and panels slide into place.
        async Task<(Rect Chat, Rect? Panel)> AtRestAsync(Panel experience)
        {
            var shape = ShapeOf(experience);
            for (int still = 0, waited = 0; still < 10 && waited < 200; waited++)
            {
                await Task.Delay(20);
                var now = ShapeOf(experience);
                still = now == shape ? still + 1 : 0;
                shape = now;
            }

            return shape;
        }

        (Rect Chat, Rect? Panel) ShapeOf(Panel experience)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.UpdateLayout();
            Rect? PlaceOf(params string[] names) => experience.GetVisualDescendants().OfType<Control>()
                .SingleOrDefault(c => names.Contains(c.Name) && c is { IsEffectivelyVisible: true, Bounds.Width: > 0 }) is { } part
                    ? new Rect(part.TranslatePoint(default, window)!.Value, part.Bounds.Size) : null;
            return (PlaceOf("ChatIsland")!.Value, PlaceOf("WorkspacePanel", "FilePreviewSurface"));
        }

        static T Part<T>(Panel experience, string name) where T : Control =>
            experience.GetVisualDescendants().OfType<T>().Single(part => part.Name == name);
        static void Click(Button button) =>
            ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(button)).Invoke();
    }, data =>
    {
        data.Settings.IsOnboarded = true;
        data.Settings.HubEnabled = true;
        data.Settings.ShowAnimations = false;
    });

    /// <summary>
    /// Another computer's new chat is the desktop's own launchpad, not a phone's: a click on a setup starts there, its card
    /// keeps and changes it on that computer, and a chat that waits opens there once its card has closed.
    /// </summary>
    [Fact]
    public Task ANewChatOnAnotherComputerHasTheDesktopsLaunchpad() => RunAsync(async viewer =>
    {
        var projectId = Guid.NewGuid();
        var waiting = new Chat { Title = "Which region?", IsAwaitingInput = true, MessageCount = 2 };
        await using var host = CreateRig(data =>
        {
            data.Settings.PreferredModel = "gpt-6-luna";
            data.Projects.Add(new Project { Id = projectId, Name = "Trips" });
            for (var use = 0; use < 3; use++)
                data.Chats.Add(new Chat { Title = $"Trip {use}", ProjectId = projectId, MessageCount = 2 });
            data.Chats.Add(waiting);
        }, null);
        var hub = viewer.Main.Hub;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = viewer.Main };
        window.Show();
        try
        {
            await OpenComputerAsync(hub, host);
            await WaitAsync(() => hub.Session is { IsConnected: true, Launchpad: { HasCategories: true, HasNeedsYou: true } }
                && window.GetVisualDescendants().OfType<RemoteChatHost>().SingleOrDefault() is { IsHitTestVisible: true },
                "the other computer's new chat");
            window.UpdateLayout();
            var session = hub.Session!;
            var remote = window.GetVisualDescendants().OfType<RemoteChatHost>().Single();
            var welcome = Assert.Single(remote.GetVisualDescendants().OfType<LaunchpadWelcome>());
            var setups = Assert.Single(remote.GetVisualDescendants().OfType<LaunchpadSetups>());
            Assert.True(welcome.IsEffectivelyVisible && setups.IsEffectivelyVisible);
            Assert.False(remote.GetVisualDescendants().OfType<Border>().Single(part => part.Name == "WelcomeSideInset").IsVisible);

            // A click starts there, a second one takes it back, and a right-click opens its card, which keeps it on that PC.
            Button Capsule() => setups.GetVisualDescendants().OfType<Button>().Single(button =>
                button.Classes.Contains("launchpad-setup") && button.DataContext is ILaunchpadSetup { Title: "Trips" or "Journeys" });
            Click(Capsule());
            Assert.Equal(projectId.ToString(), session.Chat.ProjectValue);
            Assert.True(session.Launchpad.ActiveSetup is { Title: "Trips" });
            Click(Capsule());
            Assert.Null(session.Chat.ProjectValue);
            Capsule().RaiseEvent(new ContextRequestedEventArgs());
            var card = setups.FindControl<LaunchpadStarterCard>("LaunchpadStarterCard")!;
            await WaitAsync(() => card.IsEffectivelyVisible && TopLevel.GetTopLevel(card) is not null, "the setup's card");
            Assert.False(session.Launchpad.Editor.IsSheetOpen);
            Click(card.FindControl<Button>("LaunchpadStarterKeepButton")!);
            await WaitAsync(() => host.Main.DataStore.Data.PinnedSetups is [{ ProjectId: var kept, ModelId: null }] && kept == projectId,
                "that computer to keep it");
            await WaitAsync(() => session.Launchpad.Editor is { IsKept: true, IsBusy: false }, "the card to show it kept");
            card.FindControl<TextBox>("LaunchpadStarterName")!.Text = "Journeys";
            FlyoutBase.GetAttachedFlyout(setups.GetVisualDescendants().OfType<Control>().First(part => part.Name == "LaunchpadSetupRow"))!.Hide();
            await WaitAsync(() => host.Main.DataStore.Data.PinnedSetups is [{ Name: "Journeys" }], "its name to be kept as the card closes");
            await WaitAsync(() => session.Launchpad.Setups.Any(setup => setup.Title == "Journeys"), "the row to show its name");

            // What waits opens there, its card gone first.
            var needsYou = welcome.FindControl<Button>("LaunchpadNeedsYouButton")!;
            Click(needsYou);
            var list = welcome.FindControl<ItemsControl>("LaunchpadNeedsYouList")!;
            await WaitAsync(() => list.GetRealizedContainers().Any(), "the waiting chats");
            Click(list.GetVisualDescendants().OfType<Button>().Single());
            await WaitAsync(() => session.Chat.ChatId == waiting.Id && !needsYou.Flyout!.IsOpen && !welcome.IsActive, "the waiting chat to open");

            // The launchpad lies over the header, but not over what that has to press.
            session.ChatList.NewChatCommand.Execute(null);
            await WaitAsync(() => welcome.IsActive, "a new chat");
            host.Server.Stop();
            await WaitAsync(() => session.ShowConnectionBanner, "the lost connection to be said");
            session.IsConnectionOffline = true;
            var retry = remote.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "RetryConnectionButton");
            await WaitAsync(() => retry.IsEffectivelyVisible && window.InputHitTest(
                retry.TranslatePoint(new Point(retry.Bounds.Width / 2, retry.Bounds.Height / 2), window)!.Value) is Visual hit
                && (hit == retry || retry.IsVisualAncestorOf(hit)), "Retry to be in reach");
        }
        finally
        {
            window.Close();
        }

        static void Click(Button button) =>
            ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(button)).Invoke();
    }, data =>
    {
        data.Settings.IsOnboarded = true;
        data.Settings.HubEnabled = true;
        data.Settings.ShowAnimations = false;
    });

    /// <summary>
    /// Another computer's My Lumi changes in the dialog this one has, not in the phone's sheet. The model it talks on and
    /// turning it off come along, since that computer's settings have them.
    /// </summary>
    [Fact]
    public Task AnotherComputersMyLumiChangesInTheDesktopsDialog() => RunAsync(async viewer =>
    {
        var companion = new Chat { Title = "Nova", IsCompanion = true, MessageCount = 1, Messages = [new ChatMessage { Role = "assistant", Content = "Hi!" }] };
        companion.SessionCost = new(17, "credits");
        await using var host = CreateRig(data =>
        {
            data.Settings.PreferredModel = "gpt-6-luna";
            data.Settings.MyLumi = new MyLumiSettings { Enabled = true, ChatId = companion.Id, Name = "Nova", AvatarGlyph = "🦊", Personality = MyLumiSettings.PersonalityWarm };
            data.Chats.Add(companion);
        }, null);
        host.Main.SettingsVM.UpdateAvailableModels(["gpt-6-luna", "claude-haiku-5.5"]);
        var hub = viewer.Main.Hub;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = viewer.Main };
        var mark = new DrawingImage();
        Application.Current!.Resources["Image.LumiMark"] = mark;
        window.Show();
        try
        {
            await OpenComputerAsync(hub, host);
            await WaitAsync(() => hub.Session is { IsConnected: true, CanEditMyLumi: true, ChatList.CompanionChat: not null }
                && window.GetVisualDescendants().OfType<RemoteChatHost>().SingleOrDefault() is { IsHitTestVisible: true },
                "the other computer's My Lumi");
            var session = hub.Session!;
            session.OpenListedChatCommand.Execute(session.ChatList.CompanionChat);
            await WaitAsync(() => session.Chat is { IsCompanion: true, IsLoading: false, Turns.Count: > 0 }, "its chat");
            window.UpdateLayout();
            var dialog = window.FindControl<StrataDialog>("RemoteMyLumiSetupDialog")!;
            var remote = window.GetVisualDescendants().OfType<RemoteChatHost>().Single();

            // Lumi's mark is this window's, which draws it in its own accent.
            Assert.Same(mark, session.MyLumiMarkOrPhoto);

            // Its name in the header opens the dialog, and Escape leaves everything as it was.
            await OpenAsync();
            Assert.False(remote.GetVisualDescendants().OfType<StrataBottomSheet>().Single(sheet => sheet.Name == "MyLumiSheet").IsOpen);
            Assert.False(viewer.Main.MyLumi.IsSetupOpen);
            Assert.True(Part<SessionCostRow>("MyLumiSessionCost").IsEffectivelyVisible);
            Assert.Equal("17 credits", Part<TextBlock>("SessionCostValue").Text);
            Part<TextBox>("MyLumiNameBox").Text = "Never mind";
            Part<TextBox>("MyLumiNameBox").RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await WaitAsync(() => !session.IsMyLumiSetupOpen && !dialog.IsVisible, "the dialog to close");
            Assert.Equal("Nova", host.Main.DataStore.Data.Settings.MyLumi.Name);

            // Opened again, it starts from what is saved. Only what changes here is sent.
            await OpenAsync();
            Assert.Equal("Nova", Part<TextBox>("MyLumiNameBox").Text);
            Part<TextBox>("MyLumiNameBox").Text = "Mika";
            Click(Part<ItemsControl>("MyLumiMannerOptions").GetVisualDescendants().OfType<Button>().ElementAt(2));
            Assert.Contains("Mika", Assert.IsType<TextBlock>(Part<StrataChatBubble>("MyLumiPreviewBubble").Content).Text);
            var models = Part<ComboBox>("RemoteMyLumiModel");
            models.SelectedItem = models.Items.OfType<Lumi.Mobile.ViewModels.MyLumiChoice>().Single(model => model.Id == "claude-haiku-5.5");
            Click(Part<Button>("MyLumiSetupConfirm"));
            await WaitAsync(() => !dialog.IsVisible && host.Main.DataStore.Data.Settings.MyLumi is
                { Name: "Mika", Personality: MyLumiSettings.PersonalityCrisp, Model: "claude-haiku-5.5", AvatarGlyph: "🦊" }, "that computer to have it");

            await OpenAsync();
            Click(Part<Button>("RemoteMyLumiTurnOff"));
            await WaitAsync(() => !dialog.IsVisible && !host.Main.MyLumi.IsEnabled, "that computer to turn it off");
            Assert.False(viewer.Main.DataStore.Data.Settings.MyLumi.Enabled);

            async Task OpenAsync()
            {
                Click(remote.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CompanionIdentityButton"));
                await WaitAsync(() => dialog.IsVisible && dialog.GetVisualDescendants().OfType<MyLumiSetupView>().SingleOrDefault()
                    is { IsEffectivelyVisible: true, DataContext: Lumi.Mobile.ViewModels.MyLumiSetupDraft { IsEditing: true } }, "the desktop's dialog");
                window.UpdateLayout();
            }

            T Part<T>(string name) where T : Control =>
                dialog.GetVisualDescendants().OfType<T>().Single(part => part.Name == name);
        }
        finally
        {
            window.Close();
            Application.Current.Resources.Remove("Image.LumiMark");
        }

        static void Click(Button button) =>
            ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(button)).Invoke();
    }, data =>
    {
        data.Settings.IsOnboarded = true;
        data.Settings.HubEnabled = true;
        data.Settings.ShowAnimations = false;
    });

    [Fact]
    public Task AnotherComputersChatsRestOnTheWindowsOwnMaterial() => RunAsync(async viewer =>
    {
        var chat = new Chat { Title = "Materials" };
        await using var host = CreateRig(data => data.Chats.Add(chat), null);
        var window = new MainWindow { Width = 820, Height = 720, DataContext = viewer.Main };
        window.Show();
        try
        {
            window.UpdateLayout();
            var localChat = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ChatIsland");
            await OpenComputerAsync(viewer.Main.Hub, host);
            var shell = viewer.Main.Hub.Session!;
            await WaitAsync(() => shell.IsConnected && !localChat.IsEffectivelyVisible, "the other computer's chats");
            window.UpdateLayout();
            var remote = Assert.Single(window.GetVisualDescendants().OfType<RemoteChatHost>());

            // Subpixel text fringes over the material, which isn't opaque.
            Assert.All(new Control[] { remote, window.FindControl<HubSwitcher>("HubSwitcher")! }, control =>
                Assert.Equal(TextRenderingMode.Antialias, TextOptions.GetTextRenderingMode(control)));

            // Beside every place's list the material shows through, and the chat is the same glass as here.
            foreach (var place in Enum.GetValues<MobilePlace>())
            {
                shell.SelectPlace(place);
                window.UpdateLayout();
                Assert.True(shell.IsTwoPane);
                Assert.All(PaintedAt(remote, new Point(4, 300)), brush => Assert.Equal(0, OpacityOf(brush)));
            }
            shell.SelectPlace(MobilePlace.Chats);
            window.UpdateLayout();
            var remoteChat = remote.GetVisualDescendants().OfType<Lumi.Mobile.Layout.Island>().Single(i => i.Name == "ChatIsland");
            Assert.NotNull(localChat.Background);
            Assert.Same(localChat.Background, remoteChat.Background);


            // So is a file beside it.
            shell.OpenLinkedChat(chat.Id);
            await WaitAsync(() => shell.Chat.ChatId == chat.Id && !shell.Chat.IsLoading, "a chat to open a file from");
            shell.Chat.OpenFilePreviewCommand.Execute(new RemoteAttachment { FileName = "notes.md", Extension = ".md", MessageId = Guid.NewGuid() });
            Assert.True(shell.IsFilePreviewBeside);
            window.UpdateLayout();
            var remoteFile = remote.GetVisualDescendants().OfType<Lumi.Mobile.Layout.Island>().Single(i => i.Name == "FilePreviewSurface");
            Assert.True(remoteFile.IsEffectivelyVisible);
            Assert.Same(localChat.Background, remoteFile.Background);
            shell.Chat.CloseFilePreviewCommand.Execute(null);

            // Another window can change the accent meanwhile.
            viewer.Main.SettingsVM.AccentColor = "ocean";
            Assert.Equal("ocean", MobileAccentPalettes.AppliedId(remote.Resources));

            // A small window keeps its list, as beside its own chats. Text large enough to leave room for one pane
            // makes the list slide over the chat, so it hides what it covers.
            window.Height = 480;
            window.Width = 720;
            window.UpdateLayout();
            Assert.True(shell.IsTwoPane);
            viewer.Main.SettingsVM.UiScalePercent = 125;
            await WaitAsync(() => !shell.IsTwoPane, "room for one pane only");
            shell.IsNavigationOpen = true;
            await WaitAsync(() => PaintedAt(remote, new Point(4, 300)).Any(brush => OpacityOf(brush) == 1),
                "a list that hides the chat it slides over");
        }
        finally
        {
            viewer.Main.SettingsVM.AccentColor = AccentPalettes.DefaultId;
            window.Close();
        }

        // What is drawn there; a closed sheet's scrim is in the tree, but at no opacity.
        static IEnumerable<IBrush> PaintedAt(Visual root, Point point) => root.GetVisualDescendants()
            .Where(visual => visual.IsEffectivelyVisible && visual.GetSelfAndVisualAncestors().All(v => v.Opacity > 0)
                && visual.TranslatePoint(default, root) is { } origin
                && new Rect(origin, visual.Bounds.Size).Contains(point))
            .Select(visual => visual switch
            {
                Border border => border.Background,
                Panel panel => panel.Background,
                ContentPresenter presenter => presenter.Background,
                TemplatedControl control => control.Background,
                _ => null
            }).OfType<IBrush>();

        static double OpacityOf(IBrush brush) =>
            brush is ISolidColorBrush solid ? solid.Color.A / 255d * solid.Opacity : brush.Opacity;
    }, data =>
    {
        data.Settings.IsOnboarded = true;
        data.Settings.HubEnabled = true;
        data.Settings.ShowAnimations = false;
    });

    /// <summary>
    /// The window keeps what it shows until the other computer's chats are there, so nobody sees an empty list or a
    /// chat still taking shape, and then the two cross-fade.
    /// </summary>
    [Fact]
    public Task AnotherComputerShowsOnceItsChatsAreThereAndTheTwoCrossFade() => RunAsync(async viewer =>
    {
        await using var host = CreateRig(data => data.Chats.Add(new Chat { Title = "Over there" }), null);
        var hub = viewer.Main.Hub;
        var window = new MainWindow { Width = 1100, Height = 720, DataContext = viewer.Main };
        window.Show();
        try
        {
            window.UpdateLayout();
            var local = window.FindControl<Panel>("LocalExperience")!;
            var remote = window.FindControl<Panel>("RemoteExperience")!;
            var localPane = PlaceOf(ChatPaneIn(local));
            var localComposer = PlaceOf(ComposerIn(local));
            var localInput = ComposerIn(local).GetVisualDescendants().OfType<TextBox>().First(box => box.IsEffectivelyVisible);
            localInput.Focus();
            Assert.True(localInput.IsFocused);

            await OpenComputerAsync(hub, host);
            Assert.False(hub.IsOpen);
            Assert.True(local.IsVisible);
            Assert.False(local.IsHitTestVisible);
            Assert.False(local.IsKeyboardFocusWithin);
            Assert.False(localInput.Focus());
            await WaitAsync(() => remote.Children is [{ IsHitTestVisible: true }], "the other computer to show");
            var view = Assert.Single(remote.Children);
            Assert.NotNull(hub.Session!.ChatList.Groups.SelectMany(group => group.Chats).SingleOrDefault(c => c.Title == "Over there"));
            // What leaves is still drawn, and takes no click meant for what arrives.
            Assert.True(local.IsVisible);
            Assert.False(local.IsHitTestVisible);
            await WaitAsync(() => !local.IsVisible, "this PC's chats to be gone");

            // The chat and a new chat's composer rest where this PC's do, so nothing jumps between the two.
            Assert.Equal(localPane, PlaceOf(ChatPaneIn(remote)));
            var remoteComposer = PlaceOf(ComposerIn(remote));
            Assert.Equal((localComposer.X, localComposer.Width, localComposer.Bottom),
                (remoteComposer.X, remoteComposer.Width, remoteComposer.Bottom));

            // Restoring the window resumes the ambient field; an existing error isn't a new alert.
            var presence = Assert.Single(view.GetVisualDescendants().OfType<StrataPresence>());
            var lobes = presence.GetVisualDescendants().OfType<Border>().ToDictionary(b => b, b => b.Background);
            hub.Session.Chat.ErrorText = "The attachment was too large";
            var alert = Assert.Single(lobes.Keys, b => !ReferenceEquals(lobes[b], b.Background));
            var brush = alert.Background;
            window.WindowState = WindowState.Minimized;
            window.WindowState = WindowState.Normal;
            Assert.Same(brush, alert.Background);
            hub.Session.Chat.ErrorText = null;

            await hub.LocalCommand.ExecuteAsync(null);
            Assert.True(local.IsVisible && local.IsHitTestVisible);
            Assert.False(view.IsHitTestVisible);
            await WaitAsync(() => remote.Children.Count == 0, "the other computer to be gone");

            // Back before the other computer has shown: this PC never left, and nothing stays behind it.
            hub.Open();
            await hub.ChooseCommand.ExecuteAsync(Assert.Single(hub.Rows, row => row.IsSaved));
            await WaitAsync(() => remote.Children.Count == 1, "the other computer's view");
            await hub.LocalCommand.ExecuteAsync(null);
            await WaitAsync(() => remote.Children.Count == 0, "the unseen view to be gone");
            Assert.True(local.IsVisible && local.IsHitTestVisible);
            Assert.True(localInput.Focus());

            // From one other computer to the next: the first one's session is over, so it only stays to be looked at.
            await using (var next = CreateRig(data => data.Chats.Add(new Chat { Title = "Further away" }), null))
            {
                hub.Open();
                await hub.ChooseCommand.ExecuteAsync(Assert.Single(hub.Rows, row => row.IsSaved));
                await WaitAsync(() => remote.Children is [{ IsHitTestVisible: true }], "the other computer again");
                view = Assert.Single(remote.Children);
                ComposerIn(remote).GetVisualDescendants().OfType<TextBox>().First(box => box.IsEffectivelyVisible).Focus();
                Assert.True(view.IsKeyboardFocusWithin);
                await OpenComputerAsync(hub, next);
                Assert.Contains(view, remote.Children);
                Assert.False(view.IsHitTestVisible);
                Assert.False(view.IsKeyboardFocusWithin);
                await WaitAsync(() => remote.Children is [{ IsHitTestVisible: true } shown] && shown != view, "the next computer");
            }
        }
        finally
        {
            window.Close();
        }

        static Control ComposerIn(Panel experience) =>
            experience.GetVisualDescendants().OfType<StrataChatComposer>().Single(c => c.IsEffectivelyVisible);
        static Control ChatPaneIn(Panel experience) =>
            experience.GetVisualDescendants().OfType<Control>().Single(c => c is { Name: "ChatIsland", IsEffectivelyVisible: true });
        Rect PlaceOf(Control control)
        {
            window.UpdateLayout();
            return new Rect(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);
        }
    }, data =>
    {
        data.Settings.IsOnboarded = true;
        data.Settings.HubEnabled = true;
    });

    [Fact]
    public Task HubSwitchRestoresDraftOnEachComputerWithoutFollowingTheHostWindow() => RunAsync(async viewer =>
    {
        var sharedId = Guid.NewGuid();
        var firstChat = new Chat
        {
            Id = sharedId, Title = "First", MessageCount = 1,
            Messages = [new() { Role = "assistant", Content = "As you left it" }]
        };
        await using var first = CreateRig(data => data.Chats.Add(firstChat), null);
        await using var second = CreateRig(data => data.Chats.Add(new Chat { Id = sharedId, Title = "Second" }), null);
        var hub = viewer.Main.Hub;
        viewer.Main.ChatVM.PromptText = "Local draft";
        first.Main.ChatVM.PromptText = "Do not replace this";
        await PairComputer(first);
        var firstShell = Assert.IsType<MobileShellViewModel>(hub.Session);
        Assert.True(firstShell.IsDesktopHub);
        Assert.Equal("First", firstShell.ChatList.FindChat(sharedId)!.Title);
        firstShell.OpenLinkedChat(sharedId);
        await WaitAsync(() => firstShell.Chat.ChatId == sharedId && !firstShell.Chat.IsLoading, "first chat");
        firstShell.Chat.PromptText = "Only for the first PC";
        await firstShell.Chat.AttachFileAsync("hub-draft.txt", "Draft on the first PC"u8.ToArray());
        var upload = Assert.Single(firstShell.Chat.Attachments);
        Assert.StartsWith(TestProfile.Root, upload.Path, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Draft on the first PC", await File.ReadAllTextAsync(upload.Path));
        Assert.False(viewer.Main.ChatVM.IsDisplayedSurface);

        await PairComputer(second);
        var secondShell = Assert.IsType<MobileShellViewModel>(hub.Session);
        Assert.Equal("Second", secondShell.ChatList.FindChat(sharedId)!.Title);
        secondShell.OpenLinkedChat(sharedId);
        await WaitAsync(() => secondShell.Chat.ChatId == sharedId && !secondShell.Chat.IsLoading, "second chat");
        Assert.Empty(secondShell.Chat.PromptText);
        Assert.Empty(secondShell.Chat.Attachments);
        Assert.False(firstShell.Client.IsEventStreamActive);
        secondShell.Chat.PromptText = "Only for the second PC";

        firstChat.Messages[0].Content = "While you were away";
        hub.Open();
        var row = Assert.Single(hub.Rows, r => r.Computer.BaseUrl == first.BaseUrl);
        hub.SessionChanged += CheckReturn;
        await hub.ChooseCommand.ExecuteAsync(row);
        hub.SessionChanged -= CheckReturn;
        await WaitAsync(() => hub.Session?.Chat.ChatId == sharedId && hub.Session.IsConnected && !hub.Session.Chat.AwaitsPc,
            "the first PC to confirm the chat");
        Assert.False(hub.IsConnecting);
        Assert.Contains("While you were away", Answers(hub.Session!));
        Assert.True(hub.Session!.Client.Stats.Snapshot().BootstrapSectionsReused > 0);
        Assert.Equal(0, hub.Session.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Chats));
        Assert.Equal("Only for the first PC", hub.Session!.Chat.PromptText);
        Assert.Equal(upload, Assert.Single(hub.Session.Chat.Attachments));
        Assert.Equal("Do not replace this", first.Main.ChatVM.PromptText);
        hub.Session.SelectPlace(MobilePlace.Settings);
        Assert.True(hub.Session.IsSettingsPage);
        Assert.Equal(0, viewer.Main.SelectedNavIndex);
        hub.Session.SelectPlace(MobilePlace.Chats);
        Assert.Equal("Only for the first PC", hub.Session.Chat.PromptText);
        await hub.LocalCommand.ExecuteAsync(null);
        Assert.Null(hub.Session);
        Assert.True(viewer.Main.ChatVM.IsDisplayedSurface);
        Assert.Equal("Local draft", viewer.Main.ChatVM.PromptText);
        Assert.Equal(0, first.Main.SelectedNavIndex);

        static IEnumerable<string> Answers(MobileShellViewModel shell) => shell.Chat.Turns
            .SelectMany(t => t.Items).OfType<AssistantItemViewModel>().Select(a => a.Text);

        void CheckReturn(MobileShellViewModel? next)
        {
            var shell = Assert.IsType<MobileShellViewModel>(next);
            Assert.NotSame(firstShell.Client, shell.Client);
            Assert.True(hub.IsConnecting);
            Assert.False(shell.Client.HasCompatibleBootstrap);
            Assert.Equal("First", shell.ChatList.FindChat(sharedId)?.Title);
            Assert.Equal(["As you left it"], Answers(shell));
            Assert.True(shell.Chat.AwaitsPc);
            Assert.False(shell.Chat.SendCommand.CanExecute(null));
            Assert.Equal("Only for the first PC", shell.Chat.PromptText);
        }

        async Task PairComputer(Rig host)
        {
            await OpenComputerAsync(hub, host);
            await WaitAsync(() => hub.Session?.Client.BaseUrl == host.BaseUrl &&
                hub.Session.ChatList.FindChat(sharedId) is not null, "new host bootstrap");
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AComputerScreenBelongsOnlyToItsPairingAndGoesAwayOnRevocation(bool replaced) => RunAsync(async viewer =>
    {
        var chat = new Chat { Title = "Last visit" };
        await using var host = CreateRig(data => data.Chats.Add(chat), null);
        var store = new DesktopHubDeviceStore(viewer.DataStore, new FakeSecureKeyStore(), () => null);
        await using var hub = new HubViewModel(store);
        await OpenComputerAsync(hub, host);
        await WaitAsync(() => hub.Session?.ChatList.FindChat(chat.Id) is not null, "the first visit");
        hub.Session!.Chat.PromptText = "For that pairing";
        await hub.LocalCommand.ExecuteAsync(null);

        var settings = await store.LoadAsync(Assert.Single(store.Computers));
        Assert.True(await host.Server.RevokeDeviceAsync(settings.DeviceId));
        if (replaced)
        {
            // The address, host and device ids are unchanged, but the key store no longer holds that pairing.
            settings.Token = Guid.NewGuid().ToString("N");
            await store.RememberAsync(settings);
        }
        hub.SessionChanged += shell =>
        {
            Assert.Equal(!replaced, shell!.ChatList.FindChat(chat.Id) is not null);
            Assert.Equal(replaced ? "" : "For that pairing", shell.Chat.PromptText);
            Assert.False(shell.Chat.SendCommand.CanExecute(null));
        };
        hub.Open();
        await hub.ChooseCommand.ExecuteAsync(Assert.Single(hub.Rows));
        await WaitAsync(() => hub.IsOpen && hub.Session?.IsPaired == false && !store.Computers.Any(), "revocation");
        Assert.Null(hub.Session!.ChatList.FindChat(chat.Id));
        Assert.Empty(hub.Session.Chat.PromptText);
        Assert.False(hub.IsConnecting);
    });

    [Fact]
    public Task DevicesAdvertiseTheChosenNameAndRenameAPairedComputerWithoutReconnecting() => RunAsync(async rig =>
    {
        var settings = rig.Main.SettingsVM;
        var host = rig.DataStore.Data.Settings;
        settings.DeviceName = "  Studio  ";
        var id = host.RemoteHostId;
        Assert.Equal("Studio", AppDataSnapshotFactory.CreateIndexSnapshot(rig.DataStore.Data).Settings.DeviceName);
        Assert.Equal("Studio", (await rig.Client.HelloAsync(rig.BaseUrl, default))!.HostName);
        var outgoing = new DesktopHubDeviceStore(rig.DataStore, new FakeSecureKeyStore(), () => null);
        Assert.Equal("Studio", (await outgoing.LoadAsync(new("Laptop", "http://100.90.1.2:47653"))).DeviceName);

        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected && rig.Shell.HostName == "Studio", "the name sent at pairing");
        var epoch = rig.Server.InstanceId;
        using var secondary = new MainViewModel(rig.DataStore, TestCopilot.Shared, new UpdateService(),
            initializeCopilotOnStartup: false, startBackgroundJobs: false);
        secondary.SettingsVM.AttachRemoteServer(rig.Server);
        secondary.SettingsVM.DeviceName = "Office laptop";
        Assert.Equal("Office laptop", settings.DeviceName);
        Assert.Equal("Office laptop", rig.Main.Hub.LocalDeviceName);
        await WaitAsync(() => rig.Shell.HostName == "Office laptop", "a live device rename");
        Assert.Equal("Office laptop", rig.PhoneStore.Load().HostName);
        settings.RevertDeviceNameCommand.Execute(null);
        Assert.Equal(Program.RemoteDeviceName, secondary.Hub.LocalDeviceName);
        await WaitAsync(() => rig.Shell.HostName == Program.RemoteDeviceName, "the system device name");
        Assert.Equal(epoch, rig.Server.InstanceId);
        Assert.Equal(id, host.RemoteHostId);
        Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
    });

    [Fact]
    public Task HubRemembersOutgoingComputersSeparatelyFromTheirCredentialsAndIncomingGrants() => RunAsync(async viewer =>
    {
        var keys = new FakeSecureKeyStore();
        var devices = new DesktopHubDeviceStore(viewer.DataStore, keys, () => null);
        var target = new RemoteComputer("Other PC", "http://100.75.1.2:47653");
        var pairing = await devices.LoadAsync(target);
        pairing.HostId = Guid.NewGuid();
        pairing.Token = "outgoing-test-credential";
        await devices.RememberAsync(pairing);
        var snapshot = AppDataSnapshotFactory.CreateIndexSnapshot(viewer.DataStore.Data);
        Assert.DoesNotContain(pairing.Token, JsonSerializer.Serialize(snapshot.Settings, AppDataJsonContext.Default.UserSettings));
        Assert.Empty(snapshot.Settings.RemotePairedDevices);
        var reopened = new DesktopHubDeviceStore(new DataStore(snapshot), keys, () => null);
        var saved = await reopened.LoadAsync(Assert.Single(reopened.Computers));
        Assert.Equal(pairing.HostId, saved.HostId);
        Assert.Equal(pairing.Token, saved.Token);
        Assert.Empty((await reopened.LoadAsync(target with { BaseUrl = "http://100.75.1.3:47653" })).Token);
        await reopened.ForgetAsync(target);
        Assert.Empty(reopened.Computers);
        Assert.Equal(0, keys.Count);
    });

    [Fact]
    public Task HubCanLeaveAnOfflineHostAndReconnectButRevocationRequiresPairingAgain() => RunAsync(async viewer =>
    {
        await using var host = CreateRig(null, null);
        var hub = viewer.Main.Hub;
        viewer.Main.ChatVM.PromptText = "Local only";
        var address = host.BaseUrl;
        Assert.Null(await HubDiscovery.FindComputerAsync(address, null, default));
        host.Main.SettingsVM.HubEnabled = true;
        Assert.Null(await HubDiscovery.FindComputerAsync(address, null, default));
        host.Main.SettingsVM.RemoteAccessEnabled = false;
        Assert.False(host.Server.IsRunning);
        host.Main.SettingsVM.HubDiscoverable = true;
        Assert.True(host.Server.IsRunning);
        Assert.True(host.Main.SettingsVM.RemoteAccessEnabled);
        Assert.Null(await HubDiscovery.FindComputerAsync(address, null, default, RemoteNetwork.DevTunnel));
        Assert.Null(await HubDiscovery.FindComputerAsync(address, null, default, ownInstance: host.Server.InstanceId));
        var found = await HubDiscovery.FindComputerAsync(address, null, default);
        Assert.Equal(address, found?.BaseUrl);
        Assert.Null(host.Main.SettingsVM.DeviceRequest);
        hub.Open();
        hub.Address = address;
        var connecting = hub.ConnectCommand.ExecuteAsync(null);
        await WaitAsync(() => host.Main.SettingsVM.DeviceRequest is not null && hub.Approval.MatchNumber.Length != 0,
            "the two screens to show the same request");
        var request = host.Main.SettingsVM.DeviceRequest!;
        Assert.True(request.IsComputer);
        Assert.Equal(request.MatchNumber, hub.Approval.MatchNumber);
        Assert.Empty(host.DataStore.SnapshotRemotePairedDevices());
        Assert.Null(hub.Session);
        host.Main.SettingsVM.AllowDeviceCommand.Execute(request);
        await connecting;
        await WaitAsync(() => hub.Session?.IsConnected == true, "the paired computer");
        var device = Assert.Single(host.DataStore.SnapshotRemotePairedDevices());
        Assert.True(device.IsComputer);
        host.Main.SettingsVM.DeviceName = "Renamed host";
        await WaitAsync(() => hub.SelectedName == "Renamed host"
            && viewer.DataStore.Data.Settings.HubComputers.Single().HostName == "Renamed host", "the saved computer's new name");
        hub.Session!.Chat.PromptText = "Never for this PC";
        host.Main.SettingsVM.HubDiscoverable = false;
        Assert.False(host.Server.IsRunning);
        Assert.False(host.Main.SettingsVM.RemoteAccessEnabled);
        Assert.Null(await HubDiscovery.FindComputerAsync(address, null, default));
        Assert.Single(host.DataStore.SnapshotRemotePairedDevices());
        await hub.LocalCommand.ExecuteAsync(null);

        hub.Open();
        Assert.Equal("Renamed host", Assert.Single(hub.Rows).Name);
        await hub.ChooseCommand.ExecuteAsync(Assert.Single(hub.Rows));
        await WaitAsync(() => hub.Session?.Client.State is RemoteLinkState.Error or RemoteLinkState.Offline,
            "the saved destination to be unreachable");
        Assert.True(hub.IsRemote);
        Assert.False(hub.Session!.IsConnected);
        Assert.Equal("Local only", viewer.Main.ChatVM.PromptText);
        await hub.LocalCommand.ExecuteAsync(null);
        Assert.Null(hub.Session);

        host.Main.SettingsVM.HubDiscoverable = true;
        hub.Open();
        await hub.ChooseCommand.ExecuteAsync(Assert.Single(hub.Rows));
        await WaitAsync(() => hub.Session?.IsConnected == true, "reconnecting after the host restart");
        Assert.Equal("Never for this PC", hub.Session!.Chat.PromptText);
        Assert.Null(host.Main.SettingsVM.DeviceRequest);
        Assert.True(await host.Server.RevokeDeviceAsync(device.DeviceId));
        await WaitAsync(() => hub.IsOpen && hub.Session?.IsPaired == false && hub.Rows.Count == 0,
            "a revoked grant to leave the saved computers");
        Assert.NotEmpty(hub.Error!);
        Assert.Equal("Local only", viewer.Main.ChatVM.PromptText);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HubPairingSurvivesSwitchingWindowsToApproveOnTheOtherComputer(bool useCode) => RunAsync(async viewer =>
    {
        await using var host = CreateRig(null, null);
        var settings = host.Main.SettingsVM;
        settings.ShareThisComputerCommand.Execute(null);
        var hub = viewer.Main.Hub;
        var window = new MainWindow { DataContext = viewer.Main };
        window.Show();
        try
        {
            var popup = window.FindControl<HubSwitcher>("HubSwitcher")!.FindControl<Popup>("HubPickerHost")!;
            hub.Open();
            window.UpdateLayout();
            Assert.True(popup.IsOpen);
            // The headless window posts Deactivated from Hide; activating a second window alone
            // does not notify the first one.
            window.Hide();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.False(hub.IsOpen);

            window.Show();
            hub.Open();
            window.UpdateLayout();
            hub.Address = host.BaseUrl;
            var connecting = hub.ConnectCommand.ExecuteAsync(null);
            await WaitAsync(() => settings.DeviceRequest is not null && hub.Approval.MatchNumber.Length == 4, "the match number");
            var prompt = settings.DeviceRequest!;
            if (useCode)
            {
                hub.Approval.UseCodeCommand.Execute(null);
                await connecting;
                await WaitAsync(() => settings.DeviceRequest is null, "the request to be withdrawn");
            }

            window.Hide();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(popup.IsOpen);
            if (useCode)
            {
                var code = host.Server.BeginComputerPairing();
                window.Show();
                hub.Code = code;
                await hub.PairCommand.ExecuteAsync(null);
            }
            else
            {
                Assert.Equal(prompt.MatchNumber, hub.Approval.MatchNumber);
                settings.AllowDeviceCommand.Execute(prompt);
                await connecting;
            }
            Assert.False(popup.IsOpen);
            await WaitAsync(() => hub.Session?.IsConnected == true, "the pairing to complete");
        }
        finally
        {
            window.Close();
        }
    }, data =>
    {
        data.Settings.IsOnboarded = true;
        data.Settings.HubEnabled = true;
        data.Settings.ShowAnimations = false;
    });

    [Fact]
    public Task DeviceRequestFollowsThePrimaryWindowAndStartsFocusedOnReject() => RunAsync(async rig =>
    {
        var settings = rig.Main.SettingsVM;
        settings.ShareThisComputerCommand.Execute(null);
        var window = new MainWindow { IsPrimaryWindow = false, DataContext = rig.Main };
        window.Show();
        try
        {
            var phone = rig.Shell.Connect;
            phone.ManualAddress = rig.BaseUrl;
            var connecting = phone.ConnectManuallyCommand.ExecuteAsync(null);
            await WaitAsync(() => settings.DeviceRequest is not null && phone.Approval.MatchNumber.Length == 4, "request");
            var dialog = window.FindControl<DeviceRequestDialog>("DeviceRequestDialog")!.FindControl<StrataDialog>("RequestDialog")!;
            T? InDialog<T>(string name) where T : Control =>
                dialog.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
            Assert.False(dialog.IsDialogOpen);
            window.IsPrimaryWindow = true;
            await WaitAsync(() => dialog.IsDialogOpen && InDialog<Button>("DeviceRejectButton")?.IsFocused == true,
                "one focused approval dialog after promotion");
            Assert.Equal(phone.Approval.MatchNumber, InDialog<TextBlock>("DeviceRequestNumber")!.Text);
            var reject = InDialog<Button>("DeviceRejectButton")!;
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.True(InDialog<Button>("DeviceAllowButton")!.IsFocused);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
            Assert.True(reject.IsFocused);
            reject.Command!.Execute(reject.CommandParameter);
            await connecting;
            Assert.False(dialog.IsDialogOpen);
            Assert.Empty(rig.DataStore.SnapshotRemotePairedDevices());
        }
        finally
        {
            window.Close();
        }
    }, data =>
    {
        data.Settings.IsOnboarded = true;
        data.Settings.ShowAnimations = false;
    });

    [Fact]
    public Task DeviceRequestRejectCancelAndExpiryNeverGrantAccess() => RunAsync(async rig =>
    {
        var settings = rig.Main.SettingsVM;
        settings.ShareThisComputerCommand.Execute(null);
        var phone = rig.Shell.Connect;
        phone.ManualAddress = rig.BaseUrl;
        var first = phone.ConnectManuallyCommand.ExecuteAsync(null);
        await WaitAsync(() => settings.DeviceRequest is not null && phone.Approval.MatchNumber.Length > 0, "phone request");
        var cancelled = settings.DeviceRequest!;
        Assert.False(cancelled.IsComputer);
        Assert.Equal(cancelled.MatchNumber, phone.Approval.MatchNumber);
        phone.BackCommand.Execute(null);
        await first;
        await WaitAsync(() => settings.DeviceRequest is null, "cancel to dismiss the computer prompt");
        Assert.True(phone.IsFindStep);

        var second = phone.ConnectManuallyCommand.ExecuteAsync(null);
        await WaitAsync(() => settings.DeviceRequest is not null && phone.Approval.MatchNumber.Length > 0, "second request");
        settings.AllowDeviceCommand.Execute(cancelled);
        Assert.NotNull(settings.DeviceRequest);
        settings.RefreshRemoteState(DateTimeOffset.UtcNow + RemoteProtocol.PairingRequestLifetime + TimeSpan.FromSeconds(1));
        await second;
        Assert.Null(settings.DeviceRequest);
        Assert.False(rig.Shell.IsPaired);

        var third = phone.RequestApprovalCommand.ExecuteAsync(null);
        await WaitAsync(() => settings.DeviceRequest is not null, "a fresh approval request");
        settings.RejectDeviceCommand.Execute(settings.DeviceRequest);
        await third;
        Assert.NotEmpty(phone.ErrorText!);
        Assert.False(phone.Approval.IsWaiting);
        Assert.Null(settings.DeviceRequest);
        Assert.Empty(rig.DataStore.SnapshotRemotePairedDevices());

        phone.UseCodeCommand.Execute(null);
        Assert.False(phone.CanRequestApproval);
        phone.PairingCode = rig.Server.BeginPairing();
        await phone.SubmitCodeCommand.ExecuteAsync(null);
        Assert.True(rig.Shell.IsPaired);
        Assert.False(Assert.Single(rig.DataStore.SnapshotRemotePairedDevices()).IsComputer);
    });

    [Fact]
    public Task DeviceRequestCanUseCodeInsteadWithoutLeavingAnApprovalBehind() => RunAsync(async viewer =>
    {
        await using var host = CreateRig(null, null);
        var settings = host.Main.SettingsVM;
        settings.ShareThisComputerCommand.Execute(null);
        var hub = viewer.Main.Hub;
        hub.Open();
        hub.Address = host.BaseUrl;
        var connecting = hub.ConnectCommand.ExecuteAsync(null);
        await WaitAsync(() => hub.Approval.MatchNumber.Length == 4 && settings.DeviceRequest is not null, "approval");
        hub.Approval.UseCodeCommand.Execute(null);
        await connecting;
        await WaitAsync(() => settings.DeviceRequest is null, "fallback to withdraw its request");
        Assert.NotNull(hub.PairTarget);
        Assert.False(hub.Approval.IsWaiting);
        Assert.Empty(host.DataStore.SnapshotRemotePairedDevices());
        hub.Code = host.Server.BeginComputerPairing();
        await hub.PairCommand.ExecuteAsync(null);
        await WaitAsync(() => hub.Session?.IsConnected == true, "pairing with the fallback code");
    });

    /// <summary>
    /// In a window, another computer's chats have the menu and the keys of the window's own, and what they do happens on
    /// that computer.
    /// </summary>
    [Fact]
    public Task AnotherComputersChatsTakeThePointerAndTheKeysAsTheWindowsOwnDo() => RunAsync(async viewer =>
    {
        var parent = new Chat { Title = "Parent", UpdatedAt = DateTimeOffset.Now };
        var under = new Chat { Title = "Under it", ParentChatId = parent.Id, UpdatedAt = DateTimeOffset.Now.AddMinutes(-1) };
        var other = new Chat { Title = "Other", UpdatedAt = DateTimeOffset.Now.AddMinutes(-2), HasUnreadMessages = true };
        foreach (var chat in new[] { parent, under, other })
        {
            chat.Messages.Add(new ChatMessage { Role = "user", Content = chat.Title });
            chat.MessageCount = 1;
        }
        await using var host = CreateRig(data => data.Chats.AddRange([parent, under, other]), null);
        var hub = viewer.Main.Hub;
        hub.Open();
        hub.Address = host.BaseUrl;
        await hub.ConnectCommand.ExecuteAsync(null);
        hub.Code = host.Server.BeginComputerPairing();
        await hub.PairCommand.ExecuteAsync(null);
        var shell = hub.Session!;
        await WaitAsync(() => shell.IsConnected && shell.SupportsSubChats && shell.ChatList.Rows.Count > 0, "the other computer's chats");

        var window = new Window { Width = 1100, Height = 800, DataContext = viewer.Main, Content = new RemoteChatHost { DataContext = shell } };
        window.Show();
        try
        {
            await WaitAsync(() => Rows().Count() == 3, "its rows");
            // A press marks a chat before it opens; another on the open parent folds its sub-chats, as its pill does.
            Click(Middle(Row("Parent")), MouseButton.Left);
            Assert.Equal((parent.Id, "Parent"), (shell.Chat.ChatId, Marked()));
            Click(Middle(Row("Parent")) - new Point(40, 0), MouseButton.Left);
            await WaitAsync(() => Rows().Count() == 2, "the sub-chat to fold");
            Row("Parent").Focus(NavigationMethod.Tab);
            Press(Key.Right);
            await WaitAsync(() => Rows().Count() == 3, "the sub-chat to unfold");
            Assert.Equal("Under it", Press(Key.Down));
            Assert.Equal("Parent", Press(Key.Left));
            Assert.Equal(("Under it", "Parent"), (Press(Key.Down), Marked()));
            Press(Key.Enter);
            Assert.Equal((under.Id, "Under it"), (shell.Chat.ChatId, Marked()));

            Assert.Equal(["Pin", "Mark as unread", "Rename", "New Sub-Chat", "Delete"], await OpenAsync("Parent"));
            Pick("Pin");
            await WaitAsync(() => parent.IsPinned && ((ChatListItemViewModel)Row("Parent").DataContext!).IsPinned, "the pin");
            Assert.Equal("Unpin", (await OpenAsync("Parent"))[0]);
            await OpenAsync("Other");
            Pick("Mark as read");
            await WaitAsync(() => !other.HasUnreadMessages, "the chat to be read there");

            // A sub-chat has no pin of its own, and a way out of its family.
            Assert.Equal(["Mark as unread", "Rename", "New Sub-Chat", "Move to Top Level", "Delete"], await OpenAsync("Under it"));
            Pick("Move to Top Level");
            await WaitAsync(() => under.ParentChatId is null, "the sub-chat to move up there");
            Assert.False(shell.IsChatActionsOpen);

            // Deleting asks first, as it does from the sheet.
            await OpenAsync("Other");
            Pick("Delete");
            Assert.True(shell.IsConfirmingChatDelete);
            shell.IsChatActionsOpen = false;
            await WaitAsync(() => !shell.IsModalSheetPresented, "the question to go");
            Row("Parent").Focus(NavigationMethod.Tab);
            Assert.Equal("Under it", Press(Key.Down));
            Assert.Equal("Other", Press(Key.End));
            Assert.Equal("Parent", Press(Key.Home));

            // Where the list lies over the chat, writing on closes it.
            window.Width = 560;
            await WaitAsync(() => !shell.CanDockDrawer, "one pane");
            shell.IsDrawerOpen = true;
            await WaitAsync(() => Rows().Any(), "the list over the chat");
            Row("Parent").Focus(NavigationMethod.Tab);
            window.KeyPress(Key.L, RawInputModifiers.Control, PhysicalKey.None, null);
            await WaitAsync(() => !shell.IsDrawerOpen && window.FocusManager?.GetFocusedElement() is Visual writing
                && writing.FindAncestorOfType<StrataChatComposer>() is not null, "the composer");        }
        finally
        {
            window.Close();
        }

        IEnumerable<ListBoxItem> Rows() => window.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(row => row is { IsEffectivelyVisible: true, DataContext: ChatListItemViewModel });
        ListBoxItem Row(string title) => Rows().Single(row => ((ChatListItemViewModel)row.DataContext!).Title == title);
        string Marked() => ((ChatListItemViewModel)Rows().Single(row => row.IsSelected).DataContext!).Title;

        string? Press(Key key)
        {
            window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
            Dispatcher.UIThread.RunJobs();
            return ((window.FocusManager?.GetFocusedElement() as Control)?.DataContext as ChatListItemViewModel)?.Title;
        }

        async Task<List<string>> OpenAsync(string title)
        {
            Click(new Point(700, 300), MouseButton.Left);
            await WaitAsync(() => !Items().Any(), "the last menu to close");
            // What was done there comes back in its own time, and can move a row.
            for (var places = ""; places != (places = Places());)
                await Task.Delay(200);
            Click(Middle(Row(title)), MouseButton.Right);
            await WaitAsync(() => Items().Any(), "the menu");
            return Items().Select(item => (string)item.Header!).ToList();
        }

        string Places()
        {
            window.UpdateLayout();
            return string.Join('|', Rows().Select(row => $"{((ChatListItemViewModel)row.DataContext!).Title} {row.TranslatePoint(default, window)}"));
        }

        void Pick(string word) => Click(Middle(Items().Single(item => Equals(item.Header, word))), MouseButton.Left);

        // Where it is drawn: a row may just have moved.
        Point Middle(Control control)
        {
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        }

        void Click(Point at, MouseButton button)
        {
            window.MouseMove(at);
            window.MouseDown(at, button);
            window.MouseUp(at, button);
            Dispatcher.UIThread.RunJobs();
        }

        IEnumerable<MenuItem> Items()
        {
            // Menus come and go with a short animation.
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            return window.GetVisualDescendants().OfType<MenuItem>().Where(item => item.IsEffectivelyVisible);
        }
    });

    [Fact]
    public Task AnotherComputersComposerWaitsForTheAppExportingADrop() => RunAsync(async viewer =>
    {
        await using var host = CreateRig(null, null);
        await OpenComputerAsync(viewer.Main.Hub, host);
        var shell = viewer.Main.Hub.Session!;
        var remote = new RemoteChatHost { DataContext = shell };
        var window = new Window { Width = 1100, Height = 800, DataContext = viewer.Main, Content = remote };
        var export = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Show();
        try
        {
            await WaitAsync(() => shell.IsConnected, "the other computer");
            shell.Chat.PromptText = "Read this";
            Assert.True(shell.Chat.SendCommand.CanExecute(null));
            var file = DroppedFileMaterializerTests.FakeStorageFileProxy.Create(
                "notes.txt", new Uri("virtual-file:///notes.txt"), null, out var state);
            state.DeferredRead = export.Task;
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(file));
            remote.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, remote, new Point(100, 100), KeyModifiers.None));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(shell.Chat.IsUploading);
            Assert.False(shell.Chat.SendCommand.CanExecute(null));

            export.SetResult(new MemoryStream("Notes"u8.ToArray()));
            await WaitAsync(() => !shell.Chat.IsUploading, "the file to reach the other computer");
            Assert.Equal("notes.txt", Assert.Single(shell.Chat.PendingAttachmentItems).FileName);
            Assert.True(shell.Chat.SendCommand.CanExecute(null));
        }
        finally
        {
            export.TrySetCanceled();
            window.Close();
        }
    });

    [Fact]
    public Task AQuoteInDevicesRevealsTheUpdateInsideAClosedWorkRow() => RunAsync(async viewer =>
    {
        var chat = new Chat { Title = "Build" };
        chat.Messages.Add(new() { Role = "user", Content = "Check the build." });
        for (var i = 1; i <= 24; i++)
            chat.Messages.Add(new() { Role = "assistant", Content = $"Checking step {i}.", IsProgress = true });
        var source = chat.Messages[^1];
        var answer = new ChatMessage { Role = "assistant", Content = "All done.", IsProgress = false };
        chat.Messages.Add(answer);
        chat.Messages.Add(new() { Role = "user", Content = "What happened here?", ReplyTo = new() { MessageId = source.Id, Quote = source.Content } });
        chat.Messages.Add(new() { Role = "user", Content = "And here?", ReplyTo = new() { MessageId = answer.Id, Quote = answer.Content } });
        chat.MessageCount = chat.Messages.Count;
        await using var host = CreateRig(data => data.Chats.Add(chat), null);
        await OpenComputerAsync(viewer.Main.Hub, host);
        var shell = viewer.Main.Hub.Session!;
        var window = new Window { Width = 1100, Height = 800, DataContext = viewer.Main, Content = new RemoteChatHost { DataContext = shell } };
        window.Show();
        try
        {
            await WaitAsync(() => shell.IsConnected, "the other computer");
            shell.OpenLinkedChat(chat.Id);
            await WaitAsync(() => Quote() is not null, "the reply's quote");
            var fold = Assert.Single(shell.Chat.Turns[0].Items.OfType<WorkSummaryItemViewModel>());
            Assert.False(fold.IsExpanded);
            Assert.Empty(fold.InnerItems);

            // While its source is still on the PC, a second click goes to the answer already on screen.
            var quotes = shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<UserTurnItemViewModel>()
                .Where(message => message.HasReply).Select(message => message.Reply!.OpenReplySourceCommand!).ToList();
            quotes[0].Execute(null);
            quotes[1].Execute(null);
            await WaitAsync(() => shell.Client.Stats.Snapshot().Requests.GetValueOrDefault(RemoteProtocol.Routes.Activity).Bytes > 0
                && window.GetVisualDescendants().OfType<StrataChatMessage>().Any(message =>
                    message.DataContext is AssistantItemViewModel { Text: "All done." } && message.Classes.Contains("reply-flash")), "the later jump");
            await SettleAsync(Reads);
            Assert.False(fold.IsExpanded);

            var reads = Reads();
            ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(Quote()!)).Invoke();
            await WaitAsync(() => Target() is not null || shell.Chat.ErrorText is not null, "the quoted update");
            Assert.Null(shell.Chat.ErrorText);
            Assert.True(fold.IsExpanded);
            var target = Target()!;
            var scroller = target.FindAncestorOfType<WorkScroller>()!;
            Assert.InRange(target.TranslatePoint(default, scroller)!.Value.Y, -1, scroller.Viewport.Height - 1);
            Assert.Equal(reads + 2, Reads()); // The row that took the update, then its contents.

            fold.IsExpanded = false;
            window.UpdateLayout();
            ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(Quote()!)).Invoke();
            await WaitAsync(() => fold.IsExpanded && Target() is not null, "the same update without another read");
            Assert.Equal(reads + 2, Reads());

            int Reads() => shell.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Activity);
            Button? Quote() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "ReplyQuote" && b.IsEffectivelyVisible);
            StrataChatMessage? Target() => window.GetVisualDescendants().OfType<StrataChatMessage>().FirstOrDefault(message =>
                message.DataContext is AssistantItemViewModel answer && answer.Id == source.Id.ToString("N") && message.Classes.Contains("reply-flash"));
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// A row of the Workspace leads anywhere in the chat: far back, to a message in a turn that wasn't drawn yet, which lands
    /// where any jump does, or to a step behind a closed line; and from an old page on to a later one.
    /// </summary>
    [Fact]
    public Task AWorkspaceRowLeadsAnywhereInItsChat() => RunAsync(async viewer =>
    {
        var chat = new Chat { Title = "Research" };
        for (var i = 1; i <= 40; i++)
        {
            chat.Messages.Add(new() { Role = "user", Content = $"Question {i}" });
            chat.Messages.Add(new() { Role = "assistant", Content = "I'll look it up.", IsProgress = true });
            chat.Messages.Add(new()
            {
                Role = "tool", ToolCallId = $"search-{i}", ToolName = "web_search", ToolStatus = "Completed", Content = $$"""{"query":"topic {{i}}"}"""
            });
            chat.Messages.Add(new() { Role = "assistant", Content = string.Join("\n\n", Enumerable.Repeat($"What there is to know about topic {i}.", 6)) });
        }
        chat.MessageCount = chat.Messages.Count;
        await using var host = CreateRig(data => data.Chats.Add(chat), null);
        await OpenComputerAsync(viewer.Main.Hub, host);
        var shell = viewer.Main.Hub.Session!;
        var window = new Window { Width = 1300, Height = 800, DataContext = viewer.Main, Content = new RemoteChatHost { DataContext = shell } };
        window.Show();
        try
        {
            await WaitAsync(() => shell.IsConnected, "the other computer");
            shell.OpenLinkedChat(chat.Id);
            await WaitAsync(() => shell.Chat.Turns.Count > 0 && shell.Chat.CanOpenWorkspace, "its chat");
            shell.Chat.ToggleWorkspaceCommand.Execute(null);
            await WaitAsync(() => shell.Chat.Workspace is { IsRead: true } && !shell.IsFilePreviewMoving, "its Workspace");
            Assert.True(shell.Chat.HasEarlierMessages);
            var rows = shell.Chat.Workspace!.Overview;
            var transcript = window.GetVisualDescendants().OfType<StrataChatShell>().First(part => part.IsEffectivelyVisible);

            await LeadsToQuestionAsync(20);
            var step = chat.Messages[4 * 4 + 2].Id;
            Click(rows.Activity.All.Single(row => row.MessageId == step));
            await WaitAsync(() => Below(step) is >= 0 and < 200 || shell.Chat.ErrorText is not null, "the step");
            Assert.Null(shell.Chat.ErrorText);
            Assert.False(shell.Chat.IsLatestWindow);
            await LeadsToQuestionAsync(35);
            Assert.NotNull(shell.Chat.Workspace);

            async Task LeadsToQuestionAsync(int index)
            {
                var question = chat.Messages[index * 4].Id;
                Click(rows.Messages.All.Single(row => row.Message.Id == question));
                await WaitAsync(() => Below(question) is { } gap && Math.Abs(gap - transcript.ReadingLineGap) < 1 || shell.Chat.ErrorText is not null, $"question {index}");
                Assert.Null(shell.Chat.ErrorText);
            }

            // How far what shows a message lies below what covers the top of the transcript.
            double? Below(Guid messageId) => window.GetVisualDescendants().OfType<Control>().FirstOrDefault(part =>
                    part.IsEffectivelyVisible && part.DataContext is TranscriptItemViewModel item && item.Id == messageId.ToString("N")) is { } shown
                ? shown.TranslatePoint(default, window)!.Value.Y - transcript.GetUnobscuredTranscriptBounds(shown, window)!.Value.Top : null;
        }
        finally
        {
            window.Close();
        }

        static void Click(WorkspaceJumpRow row) => Dispatcher.UIThread.Post(() => row.JumpCommand.Execute(null), DispatcherPriority.Input);
    });

    [Fact]
    public Task AnotherComputersFactoryOpensBesideTheChatAndStaysWithTheTeam() => RunAsync(async viewer =>
    {
        var manager = new Chat { Title = "Studio" };
        var worker = new Chat { Title = "Matching", ParentChatId = manager.Id };
        await using var host = CreateRig(data => data.Chats.AddRange([manager, worker]), null);
        host.DataStore.SetFactory(manager, new FactoryState("Find any photo")
        {
            WorkerIds = [worker.Id],
            Deliveries = [new("D1", "Albums", null, "delivered", "Found them", null)]
        });
        await OpenComputerAsync(viewer.Main.Hub, host);
        var shell = viewer.Main.Hub.Session!;
        var window = new Window { Width = 1300, Height = 820, Content = new RemoteChatHost { DataContext = shell } };
        window.Show();
        try
        {
            await WaitAsync(() => shell.IsConnected, "the other computer");
            shell.OpenLinkedChat(manager.Id);
            await WaitAsync(() => Find<FactoryView>() is not null && !shell.IsFilePreviewMoving, "the shared Factory page");
            Assert.False(shell.Chat.KeepsWorkspace);
            // Dismissing a team's page must not change the preference for ordinary chats.
            shell.Chat.KeepsWorkspace = true;
            Assert.Null(Find<Button>("HeaderFactoryButton"));
            Assert.Null(Find<Button>("FactoryManagerButton"));
            var page = Assert.IsAssignableFrom<FactoryPage>(Find<FactoryView>()!.DataContext);
            var delivery = Assert.Single(page.Deliveries);
            delivery.ToggleCommand.Execute(null);
            var row = window.GetVisualDescendants().OfType<Button>().Single(button =>
                button.IsEffectivelyVisible && button.DataContext is FactoryWorker && button.Classes.Contains("worker"));
            Click(row);
            await WaitAsync(() => shell.Chat.ChatId == worker.Id && shell.Chat.Workspace is { IsRead: true, Page: not null }
                && !shell.IsFilePreviewMoving && Find<Button>("FactoryManagerButton") is not null,
                "the worker and the link back to its manager");
            Assert.Same(page, Find<FactoryView>()!.DataContext);
            Assert.True(delivery.ShowsText);
            Click(Find<Button>("WorkspaceReturnButton")!);
            await WaitAsync(() => shell.Chat.Workspace is { Page: null, IsRead: true } or { Note: not null }, "the overview");
            Assert.Null(shell.Chat.Workspace!.Note);
            Assert.Same(page, shell.Chat.Workspace.Overview.StrategyPage);
            window.UpdateLayout();
            Assert.NotNull(Find<Button>("WsFactoryCard"));
            Click(Find<Button>("WsFactoryCard")!);
            await WaitAsync(() => Find<FactoryView>() is not null, "the page again");
            Click(Find<Button>("WorkspaceCloseButton")!);
            await WaitAsync(() => Find<Button>("HeaderFactoryButton") is not null, "the header action");
            Assert.True(shell.Chat.KeepsWorkspace);
            shell.OpenLinkedChat(manager.Id);
            await WaitAsync(() => shell.Chat.ChatId == manager.Id && shell.Chat.StrategyPage is not null, "the manager");
            Assert.Null(shell.Chat.Workspace);
            Click(Find<Button>("HeaderFactoryButton")!);
            await WaitAsync(() => Find<FactoryView>() is not null, "the page after reopening");
        }
        finally
        {
            window.Close();
        }

        T? Find<T>(string? name = null) where T : Control => window.GetVisualDescendants().OfType<T>()
            .FirstOrDefault(control => control.IsEffectivelyVisible && (name is null || control.Name == name));
        static void Click(Button button) => new ButtonAutomationPeer(button).Invoke();
    });

    /// <summary>
    /// A window too narrow for both shows the chat, and the Workspace over it as a phone does. Back leads out of it, it follows
    /// along though the chat beneath hears of nothing, and what is new in it still leads to its place there.
    /// </summary>
    [Fact]
    public Task ANarrowWindowsWorkspaceIsAPageOverTheChat() => RunAsync(async viewer =>
    {
        var chat = new Chat { Title = "Research", MessageCount = 1, Messages = { new() { Role = "user", Content = "Look into it." } } };
        await using var host = CreateRig(data => data.Chats.Add(chat), null);
        Assert.True(await host.Main.OpenChatByIdAsync(chat.Id));
        await OpenComputerAsync(viewer.Main.Hub, host);
        var shell = viewer.Main.Hub.Session!;
        var there = shell.Chat;
        var window = new Window { Width = 1300, Height = 800, DataContext = viewer.Main, Content = new RemoteChatHost { DataContext = shell } };
        window.Show();
        try
        {
            await WaitAsync(() => shell.IsConnected, "the other computer");
            shell.OpenLinkedChat(chat.Id);
            await WaitAsync(() => there.Turns.Count > 0 && there.CanOpenWorkspace, "its chat");
            there.ToggleWorkspaceCommand.Execute(null);
            await WaitAsync(() => there.Workspace is { IsRead: true } && !shell.IsFilePreviewMoving, "its Workspace");

            window.Width = 600;
            await WaitAsync(() => there.Workspace is null, "the chat alone");
            there.ToggleWorkspaceCommand.Execute(null);
            Assert.True(shell.IsFilePreviewCoveringChat);
            there.LeavePaneCommand.Execute(null);
            Assert.False(there.HasPreview);

            var asked = new ChatMessage { Role = "user", Content = "And this." };
            host.Main.ChatVM.IsBusy = true;
            there.ToggleWorkspaceCommand.Execute(null);
            var overview = there.Workspace!.Overview;
            chat.Messages.Add(asked);
            host.Main.ChatVM.Messages.Add(new ChatMessageViewModel(asked));
            host.Main.ChatVM.PlanContent = "# What is next\n\n- [ ] Read";
            host.Main.ChatVM.RebuildWorkspacePanel();
            await WaitAsync(() => overview is { Messages.TotalCount: 2, PlanTitle: "What is next" }, "what is new");
            Dispatcher.UIThread.Post(
                () => overview.Messages.All.Single(row => row.Message.Id == asked.Id).JumpCommand.Execute(null), DispatcherPriority.Input);
            await WaitAsync(() => there.ErrorText is not null || window.GetVisualDescendants().OfType<StrataChatMessage>().Any(message =>
                message.IsEffectivelyVisible && message.DataContext is TranscriptItemViewModel item && item.Id == asked.Id.ToString("N")), "its place");
            Assert.Null(there.ErrorText);
            Assert.False(there.HasPreview);

            // With room again, it is where the user keeps it.
            window.Width = 1300;
            await WaitAsync(() => there.Workspace is not null, "the Workspace beside the chat");
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>In a window, another computer's bell opens the card this one's does, never the phone's sheet.</summary>
    [Fact]
    public Task AnotherComputersBellOpensTheWindowsOwnCard() => RunAsync(async viewer =>
    {
        var chats = new[] { "First", "Second", "Third" }.Select((title, index) => new Chat
        {
            Title = title, UpdatedAt = DateTimeOffset.Now.AddMinutes(-index), HasUnreadMessages = true, MessageCount = 1,
            Messages = { new ChatMessage { Role = "assistant", Content = title } }
        }).ToList();
        await using var host = CreateRig(data => data.Chats.AddRange(chats), null);
        var hub = viewer.Main.Hub;
        await OpenComputerAsync(hub, host);
        var shell = hub.Session!;
        var window = new Window { Width = 1100, Height = 800, DataContext = viewer.Main, Content = new RemoteChatHost { DataContext = shell } };
        window.Show();
        try
        {
            await WaitAsync(() => shell is { IsConnected: true, HasUnreadChats: true }, "what waits there");
            var bell = Named<Button>("DrawerInboxButton");
            var card = Named<SidebarCard>("RemoteInboxCard");
            Click(bell);
            Assert.True(card.IsVisible);
            Assert.False(shell.IsNeedsYouSheetOpen);
            Assert.Equal(["First", "Second", "Third"], Inbox().Select(row => ((IInboxChat)row.DataContext!).Title));

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.False(card.IsVisible);
            Assert.Same(bell, window.FocusManager?.GetFocusedElement());

            Click(bell);
            Click(Inbox()[1]);
            Assert.Equal((chats[1].Id, false), (shell.Chat.ChatId, card.IsVisible));
            await WaitAsync(() => !chats[1].HasUnreadMessages, "the opened chat to be read there");

            Click(bell);
            Click(Named<Button>("MarkAllReadButton"));
            await WaitAsync(() => chats.TrueForAll(chat => !chat.HasUnreadMessages), "the rest to be read there");
            await WaitAsync(() => !card.IsVisible, "the empty card to close");
        }
        finally
        {
            window.Close();
        }

        T Named<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
        List<Button> Inbox() => window.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "NotificationRow").ToList();

        void Click(Control control)
        {
            Dispatcher.UIThread.RunJobs();
            var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
    });

    /// <summary>
    /// In a window, another computer's chats are narrowed in the card this one's are: a tag applies at once, and a press
    /// that slides onto a project chooses it.
    /// </summary>
    [Fact]
    public Task AnotherComputersChatsAreNarrowedInTheWindowsOwnCard() => RunAsync(async viewer =>
    {
        var work = new Project { Name = "Work" };
        var home = new Project { Name = "Home" };
        var review = new ChatTag { Name = "Review" };
        Chat Made(string title, Project project, Guid? tag = null, bool unread = false) => new()
        {
            Title = title, ProjectId = project.Id, TagId = tag, HasUnreadMessages = unread, UpdatedAt = DateTimeOffset.Now,
            MessageCount = 1, Messages = { new ChatMessage { Role = "assistant", Content = title } }
        };
        await using var host = CreateRig(data =>
        {
            data.Projects.AddRange([work, home]);
            data.ChatTags.Add(review);
            data.Chats.AddRange([Made("Draft", work, review.Id, unread: true), Made("Plan", work, unread: true), Made("Garden", home, review.Id)]);
        }, null);
        var hub = viewer.Main.Hub;
        await OpenComputerAsync(hub, host);
        var shell = hub.Session!;
        var window = new Window { Width = 1100, Height = 800, DataContext = viewer.Main, Content = new RemoteChatHost { DataContext = shell } };
        window.Show();
        try
        {
            await WaitAsync(() => Listed() is ["Draft", "Garden", "Plan"], "every chat");
            var heading = Named<Button>("DrawerProjectButton");
            var shelf = window.GetVisualDescendants().OfType<ChatFilterShelf>().Single();
            Click(heading);
            Assert.Equal((true, true, false), (shelf.IsVisible, shell.IsProjectPickerOpen, shell.IsProjectSheetOpen));
            // Projects are set up on the computer they are on.
            Assert.False(shelf.Choices.GetControl<Button>("ProjectSwitcherNewButton").IsVisible);
            await WaitAsync(() => CountOf(work) == "2" && CountOf(home) == "", "each project's unread chats");

            Click(Choice(review.Id));
            await WaitAsync(() => Listed() is ["Draft", "Garden"], "the tag's chats");
            Assert.True(shelf.IsVisible);
            await WaitAsync(() => CountOf(work) == "1" && CountOf(home) == "1", "each project's chats with the tag");

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.Equal((false, false), (shelf.IsVisible, shell.IsProjectPickerOpen));
            Assert.Same(heading, window.FocusManager?.GetFocusedElement());

            // One stroke: press the heading, slide onto a project, let go.
            window.MouseMove(Middle(heading));
            window.MouseDown(Middle(heading), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(shelf.IsVisible);
            var target = Middle(Choice(work.Id));
            window.MouseMove(target);
            Assert.Contains("hot", Choice(work.Id).Classes);
            window.MouseUp(target, MouseButton.Left);
            Assert.Equal((work.Id, false), (shell.ActiveProjectId, shelf.IsVisible));
            await WaitAsync(() => Listed() is ["Draft"], "the project's chats with the tag");

            Click(heading);
            Click(shelf.Choices.GetControl<Button>("ShelfClearAllButton"));
            await WaitAsync(() => Listed() is ["Draft", "Garden", "Plan"], "every chat again");
            Assert.False(shell.HasChatScope);
        }
        finally
        {
            window.Close();
        }

        T Named<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
        string[] Listed() => window.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(row => row is { IsEffectivelyVisible: true, DataContext: ChatListItemViewModel })
            .Select(row => ((ChatListItemViewModel)row.DataContext!).Title).Order().ToArray();
        Button Choice(Guid id) => window.GetVisualDescendants().OfType<Button>().Single(button => button.Tag is ChatFilterOption option && option.Id == id);
        string? CountOf(Project project) => Choice(project.Id).GetVisualDescendants().OfType<TextBlock>()
            .Single(text => text.Classes.Contains("shelf-unread")).Text;
        Point Middle(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

        void Click(Control control)
        {
            Dispatcher.UIThread.RunJobs();
            var at = Middle(control);
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public Task CancellingWhileAPairingIsSavedStaysOnThisPc() => RunAsync(async viewer =>
    {
        await using var host = CreateRig(null, null);
        var saved = new TaskCompletionSource();
        var keys = new FakeSecureKeyStore { WriteGate = saved.Task };
        await using var hub = new HubViewModel(new DesktopHubDeviceStore(viewer.DataStore, keys, () => null));
        hub.Open();
        hub.Address = host.BaseUrl;
        await hub.ConnectCommand.ExecuteAsync(null);
        hub.Code = host.Server.BeginComputerPairing();
        var pairing = hub.PairCommand.ExecuteAsync(null);
        await WaitAsync(() => keys.SetCallCount == 1, "the accepted pairing to be saved");
        hub.CancelCommand.Execute(null);
        saved.SetResult();
        await pairing;
        Assert.Null(hub.Session);
        Assert.True(hub.IsChoosing);
        Assert.Null(hub.Error);
    });

    [Fact]
    public Task DeviceAvailabilityKeepsLegacyPhonesPrivateUntilTheOwnerChooses() => RunAsync(async rig =>
    {
        var settings = rig.Main.SettingsVM;
        var pair = await rig.Client.PairAsync(rig.BaseUrl, rig.Server.BeginPairing(), default);
        Assert.True(pair.Ok);
        Assert.False(settings.HubEnabled);
        settings.SelectMobileTailscaleCommand.Execute(null);
        Assert.True(settings.HubEnabled);
        Assert.True(settings.HasLegacyPhoneAccess);
        Assert.Null((await rig.Client.HelloAsync(rig.BaseUrl, default))!.DiscoveryNetwork);
        settings.PausePhoneAccessCommand.Execute(null);
        Assert.False(rig.Server.IsRunning);
        Assert.False(settings.HasLegacyPhoneAccess);
        Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
        settings.ShareThisComputerCommand.Execute(null);
        Assert.True(rig.Server.IsRunning);
        Assert.False(settings.HasLegacyPhoneAccess);
        var hello = await rig.Client.HelloAsync(rig.BaseUrl, default);
        Assert.True(hello!.IsPaired);
        Assert.Equal(RemoteNetwork.Tailscale, hello.DiscoveryNetwork);
        // Isolated profiles don't enumerate real peers without an explicit preview port list.
        Assert.Empty(await rig.Server.Discovery.FindAsync(rig.DataStore.Data.Settings, hello.InstanceId, default));
        settings.SelectMobileDevTunnelCommand.Execute(null);
        Assert.Equal(RemoteNetwork.DevTunnel, settings.PendingDeviceNetwork);
        Assert.Equal(RemoteNetwork.Tailscale, rig.DataStore.Data.Settings.DeviceNetwork);
        settings.CancelDeviceNetworkChangeCommand.Execute(null);
        Assert.True(rig.Server.IsRunning);
        settings.SelectMobileDevTunnelCommand.Execute(null);
        settings.ChangeDeviceNetworkCommand.Execute(null);
        Assert.False(rig.Server.IsRunning);
        Assert.Equal(RemoteNetwork.DevTunnel, rig.DataStore.Data.Settings.DeviceNetwork);
        Assert.False(settings.HubDiscoverable);
        Assert.Empty(rig.DataStore.Data.Settings.RemoteDevTunnelId);
        settings.SelectMobileTailscaleCommand.Execute(null);
        settings.HubDiscoverable = true;
        settings.HubEnabled = false;
        Assert.False(rig.Server.IsRunning);
        Assert.False(settings.HubDiscoverable);
        Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
    });

    [Fact]
    public Task DevicesManageOnlyTheSelectedHostAndRequireAComputerCode() => RunAsync(async viewer =>
    {
        await using var host = CreateRig(data =>
        {
            var chat = new Chat { Title = "Host job chat" };
            data.Chats.Add(chat);
            data.BackgroundJobs.Add(new BackgroundJob
            {
                Name = "Host job", ChatId = chat.Id, Prompt = "Fixture", NextRunAt = DateTimeOffset.Now.AddDays(1)
            });
            data.Memories.Add(new Memory { Key = "Host memory", Content = "On the other computer" });
        }, null);
        var hub = viewer.Main.Hub;
        var local = viewer.DataStore.Data;
        var peer = host.DataStore.Data;
        var localSuggestions = local.Settings.SuggestFollowUps;
        var originalSuggestions = peer.Settings.SuggestFollowUps;
        host.Main.ChatVM.PromptText = "Host draft";
        hub.Open();
        hub.Address = host.BaseUrl;
        await hub.ConnectCommand.ExecuteAsync(null);
        hub.Code = host.Server.BeginPairing();
        await hub.PairCommand.ExecuteAsync(null);
        Assert.NotNull(hub.Error);
        Assert.Null(hub.Session);
        Assert.Empty(peer.Settings.RemotePairedDevices);

        host.Main.SettingsVM.PairComputerCommand.Execute(null);
        hub.Code = host.Main.SettingsVM.RemotePairingCode;
        Assert.False((await host.Client.PairAsync(host.BaseUrl, hub.Code, default)).Ok);
        await hub.PairCommand.ExecuteAsync(null);
        Assert.Null(hub.Error);
        var shell = Assert.IsType<MobileShellViewModel>(hub.Session);
        await WaitAsync(() => shell.IsConnected && shell.HasChatDefaults, "computer settings on the client");
        Assert.Equal(1, shell.Library.MemoryCount);
        var catalog = await shell.Client.GetSnapshotAsync(null, default, new RemoteEventSubscription { ScopedPayloads = true });
        Assert.Equal(1, catalog!.Library.CatalogMemoryCount);
        Assert.Empty(catalog.Library.Memories);
        Assert.Empty(catalog.Library.Jobs);
        var grant = Assert.Single(peer.Settings.RemotePairedDevices);
        Assert.True(grant.IsComputer);
        Assert.False(grant.AllowLiveBrowser);
        Assert.False(host.Server.EventHub!.HasForegroundClient());
        // A window stores nothing of another computer's, so it never asks to, and it doesn't speak of a phone.
        Assert.False(shell.CanKeepChats);
        Assert.Contains(shell.HostName, shell.ChatWaitsForPcTitle);
        shell.Chat.PromptText = "Visiting draft";
        shell.SelectPlace(MobilePlace.Jobs);
        await WaitAsync(() => shell.Library.Entries.Any(e => e.Name == "Host job"), "host jobs");
        await shell.Library.ToggleEntryCommand.ExecuteAsync(Assert.Single(shell.Library.Entries));
        Assert.False(Assert.Single(peer.BackgroundJobs).IsEnabled);

        shell.SelectPlace(MobilePlace.Customize);
        shell.Library.Section = LibrarySection.Skills;
        shell.Library.BeginCreateCommand.Execute(null);
        shell.Library.EditName = "Remote notes";
        shell.Library.EditBody = "Read the notes.";
        await hub.LocalCommand.ExecuteAsync(null);
        Assert.Same(shell, hub.Session);
        Assert.NotEmpty(hub.Error!);
        hub.IsOpen = false;
        await shell.Library.SaveCommand.ExecuteAsync(null);
        Assert.Contains(peer.Skills, s => s.Name == "Remote notes");

        shell.SelectPlace(MobilePlace.Settings);
        shell.OpenChatDefaultPickerCommand.Execute(RemoteProtocol.ChatDefaults.SuggestFollowUps);
        await shell.PickChatDefaultCommand.ExecuteAsync(Assert.Single(shell.ChatDefaultChoices, c => !c.IsSelected));
        Assert.Equal(!originalSuggestions, peer.Settings.SuggestFollowUps);
        shell.ShowMemoriesCommand.Execute(null);
        await WaitAsync(() => shell.Library.Entries.Any(e => e.Name == "Host memory"), "host memories");
        shell.Library.BeginCreateCommand.Execute(null);
        shell.Library.EditName = "From the laptop";
        shell.Library.EditBody = "Belongs to the desktop.";
        await shell.Library.SaveCommand.ExecuteAsync(null);
        Assert.Contains(peer.Memories, m => m.Key == "From the laptop");

        shell.SelectPlace(MobilePlace.Chats);
        Assert.Same(shell, hub.Session);
        Assert.Equal("Visiting draft", shell.Chat.PromptText);
        Assert.Equal("Host draft", host.Main.ChatVM.PromptText);
        Assert.Null(host.Main.ChatVM.CurrentChat);
        Assert.Empty(local.Memories);
        Assert.Empty(local.Skills);
        Assert.Empty(local.BackgroundJobs);
        Assert.Equal(localSuggestions, local.Settings.SuggestFollowUps);
    });

    [Fact]
    public Task HubGrantReachesNeitherPhoneOnlyFeaturesNorTheHostsOwnWindow() => RunAsync(async rig =>
    {
        var code = rig.Server.BeginComputerPairing();
        Assert.False((await rig.Client.PairAsync(rig.BaseUrl, code, default)).Ok);
        await using var client = new LumiRemoteClient("hub-test", "Test PC") { IsDesktop = true };
        var pair = await client.PairAsync(rig.BaseUrl, code, default);
        Assert.True(pair.Ok, pair.Error);
        Assert.True((await client.HelloAsync(rig.BaseUrl, default))!.IsPaired);
        var device = Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
        Assert.True(device.IsComputer);
        Assert.False(device.AllowLiveBrowser);
        rig.Main.SettingsVM.RefreshRemoteState(DateTimeOffset.UtcNow);
        Assert.Equal(OperatingSystem.IsWindows(), Assert.Single(rig.Main.SettingsVM.RemoteDevices).ShowLiveBrowser);
        rig.DataStore.Data.Settings.RemoteAllowInsecureLan = true;
        rig.Main.SettingsVM.RefreshRemoteState(DateTimeOffset.UtcNow);
        Assert.False(Assert.Single(rig.Main.SettingsVM.RemoteDevices).ShowLiveBrowser);
        Assert.False(await rig.Server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, true));
        rig.DataStore.Data.Settings.RemoteAllowInsecureLan = false;
        var denied = await client.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.InstallVoice), default);
        Assert.False(denied.Ok);
        Assert.Equal(Loc.Get("Hub_NotAllowed"), denied.Error);
        rig.Main.ChatVM.PromptText = "Visible PC draft";
        var created = await client.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat)
            .With("title", "Remote only").With("open", "true"), default);
        Assert.True(created.Ok, created.Error);
        Assert.Null(rig.Main.ChatVM.CurrentChat);
        Assert.Equal("Visible PC draft", rig.Main.ChatVM.PromptText);
        Assert.Equal(created.ChatId, Assert.Single(rig.DataStore.Data.Chats).Id);
        await rig.Server.RevokeDeviceAsync(client.DeviceId);
        Assert.False((await client.HelloAsync(rig.BaseUrl, default))!.IsPaired);
    });

#if WINDOWS
    [Fact]
    public Task AnotherComputersBrowserUsesTheDesktopChromeAndLeavesItsChatAlone() => RunAsync(async viewer =>
    {
        var chat = new Chat { Title = "Browser", Messages = [new() { Role = "user", Content = "Read" }] };
        var other = new Chat { Title = "Keep open" };
        await using var host = CreateRig(data => data.Chats.AddRange([chat, other]), null);
        Assert.True(await host.Main.OpenChatByIdAsync(chat.Id));
        var tab = host.Main.ChatVM.GetOrCreateBrowserService(chat.Id);
        Assert.True(await host.Main.OpenChatByIdAsync(other.Id));
        await OpenComputerAsync(viewer.Main.Hub, host);
        var shell = viewer.Main.Hub.Session!;
        var device = Assert.Single(host.DataStore.SnapshotRemotePairedDevices());
        Assert.True(await host.Server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, true));
        var remote = new RemoteChatHost { DataContext = shell };
        var window = new Window { Width = 1260, Height = 800, DataContext = viewer.Main, Content = remote };
        window.Show();
        try
        {
            await WaitAsync(() => shell.IsConnected, "the computer");
            shell.OpenLinkedChat(chat.Id);
            await WaitAsync(() => shell.Chat.HasBrowser && !shell.Chat.AwaitsPc, "the chat's globe");
            shell.Chat.PromptText = "Keep my draft";
            Assert.False(tab.HasLiveView);
            Click("BrowserToggleButton");
            await WaitAsync(() => shell.Chat.LiveBrowser is { HasTabs: true } && !shell.IsFilePreviewMoving, "the tab strip");
            var chrome = Assert.Single(remote.GetVisualDescendants().OfType<BrowserView>());
            Assert.True(chrome.GetControl<Button>("NewBrowserTab").IsEffectivelyEnabled);
            Assert.True(chrome.GetControl<Button>("CopyUrlButton").IsEffectivelyVisible);
            Assert.True(Named("BrowserTab_" + tab.ActiveTabId).IsEffectivelyVisible);
            Assert.False(Named("BrowserTools").IsEffectivelyVisible);
            Assert.False(Named("BrowserTabsButton").IsEffectivelyVisible);
            Assert.False(Named("BrowserInput").IsEffectivelyVisible);
            Assert.True(Named("BrowserViewport").Bounds.Height > 300);
            Assert.True(shell.IsFilePreviewBeside);
            Click("BrowserEditAddress");
            await WaitAsync(() => Named("DesktopBrowserAddress").IsFocused, "the inline address field");
            Assert.False(shell.IsModalSheetPresented);
            window.KeyTextInput("file:///not-a-web-page");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.NotEmpty(shell.Chat.LiveBrowser!.AddressError!);
            Click("BrowserReturnButton");
            await WaitAsync(() => !tab.HasLiveView && shell.Chat.Workspace is { IsRead: true }, "the Workspace");
            Assert.True(shell.Chat.Workspace!.Overview.HasBrowser);
            Assert.Equal("Keep my draft", shell.Chat.PromptText);
            Assert.Same(other, host.Main.ChatVM.CurrentChat);
            Assert.Empty(viewer.Main.ChatVM.ChatBrowserServices);
        }
        finally { window.Close(); }

        Control Named(string name) => remote.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name);
        void Click(string name)
        {
            window.UpdateLayout();
            var control = Named(name);
            Assert.True(control.IsEffectivelyVisible && control.IsEffectivelyEnabled, name);
            var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
        }
    });

    [Fact]
    public Task HubBrowserUsesTheDesktopTunnelForTheTicketAndUpgradeOnlyAfterConsent() => RunAsync(async rig =>
    {
        const string origin = "https://lumi-0123456789abcdef0123456789abcdef-47653.uks1.devtunnels.ms";
        var host = (RemoteDevTunnelHost)typeof(LumiRemoteServer)
            .GetField("_devTunnel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Server)!;
        rig.DataStore.Data.Settings.RemoteUseDevTunnel = true;
        typeof(RemoteDevTunnelHost).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(host, new RemoteDevTunnelState(Origin: "https://short-name-47653.uks1.devtunnels.ms"));

        var chat = new Chat { Title = "Live page" };
        rig.DataStore.Data.Chats.Add(chat);
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        var tab = rig.Main.ChatVM.GetOrCreateBrowserService(chat.Id);
        var transport = new HubDevTunnel(origin, _ => Task.FromResult(new HubDevTunnel.Grant(
            new RemoteTunnelAccess { Token = "fixture", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) },
            _ => Task.CompletedTask)), new TestTunnelGateway(rig.BaseUrl));
        var client = new LumiRemoteClient("laptop", "Laptop", transport) { IsDesktop = true };
        await using var shell = new MobileShellViewModel(client, store: new MobileSettingsStore(NewTempDir()));
        Assert.True((await client.PairAsync(origin, rig.Server.BeginComputerPairing(), default)).Ok);
        Assert.True((await client.HelloAsync(origin, default))!.IsPaired);
        shell.Chat.Reset(chat.Id, chat.Title);
        shell.Chat.ApplyStatus(RemoteProjector.BuildStatus(rig.DataStore, rig.Main.ChatVM, chat));
        Assert.True(shell.Chat.HasBrowser);
        shell.Chat.OpenLiveBrowserCommand.Execute(null);
        var browser = Assert.IsType<LiveBrowserViewModel>(shell.Chat.LiveBrowser);
        await WaitAsync(() => browser.HasError, "the host to require browser permission");
        Assert.Contains("Settings", browser.Error);
        Assert.False(tab.HasLiveView);

        var settings = rig.Main.SettingsVM;
        settings.RefreshRemoteState(DateTimeOffset.UtcNow);
        await settings.ToggleRemoteBrowserCommand.ExecuteAsync(Assert.Single(settings.RemoteDevices));
        Assert.True(Assert.Single(settings.RemoteDevices).AllowLiveBrowser);
        browser.RetryCommand.Execute(null);
        await WaitAsync(() => browser.HasTabs || browser.HasError, "the desktop tunnel's browser upgrade");
        Assert.True(browser.HasTabs, browser.Error);
        Assert.True(tab.HasLiveView);
        Assert.Equal(tab.ActiveTabId, browser.State.TabId);
        await settings.ToggleRemoteBrowserCommand.ExecuteAsync(Assert.Single(settings.RemoteDevices));
        await WaitAsync(() => !tab.HasLiveView && browser.HasError, "the host to stop sharing immediately");
        Assert.Empty(browser.State.Tabs);
    });
#endif

    [Fact]
    public Task HubTunnelCarriesPairingEventsCommandsAndUploadsWithoutSharingTheGatewayGrant() => RunAsync(async host =>
    {
        const string origin = "https://lumi-0123456789abcdef0123456789abcdef-47653.uks1.devtunnels.ms";
        var gateway = new TestTunnelGateway(host.BaseUrl);
        var transport = new HubDevTunnel(origin, _ => Task.FromResult(new HubDevTunnel.Grant(
            new RemoteTunnelAccess { Token = "fixture", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) },
            _ => Task.CompletedTask)), gateway);
        await using var client = new LumiRemoteClient("laptop", "Laptop", transport) { IsDesktop = true };
        var pair = await client.PairAsync(origin, host.Server.BeginComputerPairing(), default);
        Assert.True(pair.Ok, pair.Error);
        Assert.True((await client.HelloAsync(origin, default))!.IsPaired);

        var snapshots = 0;
        client.FrameReceived += frame =>
        {
            if (frame.Event == RemoteProtocol.Events.Snapshot)
                Interlocked.Increment(ref snapshots);
        };
        await client.StartEventStreamAsync();
        await WaitAsync(() => Volatile.Read(ref snapshots) > 0, "the tunnel's initial snapshot");
        var created = await client.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat)
            .With("title", "From the laptop"), default);
        Assert.True(created.Ok, created.Error);
        var uploaded = await client.UploadAsync("draft.txt", "Hub"u8.ToArray(), default);
        Assert.True(uploaded.Ok, uploaded.Error);
        Assert.StartsWith(TestProfile.Root, uploaded.Path!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Hub", await File.ReadAllTextAsync(uploaded.Path!));
        await client.StopEventStreamAsync();
        var before = Volatile.Read(ref snapshots);
        await client.StartEventStreamAsync();
        await WaitAsync(() => Volatile.Read(ref snapshots) > before, "the tunnel's second snapshot");
        var page = await client.GetChatsAsync(0, 10, "laptop", null, default);
        Assert.Equal(created.ChatId, Assert.Single(page!.Groups.SelectMany(g => g.Chats)).Id);
        Assert.Null(host.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task AndroidTunnelPairsStreamsSignsInAgainAndHonorsRevocation() => RunAsync(async rig =>
    {
        const string origin = "https://lumi-0123456789abcdef0123456789abcdef-47653.uks1.devtunnels.ms";
        var host = (RemoteDevTunnelHost)typeof(LumiRemoteServer)
            .GetField("_devTunnel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Server)!;
        var state = new RemoteDevTunnelState(Origin: origin)
        {
            IssueConnectAccess = _ => Task.FromResult(new RemoteTunnelAccess
            {
                Token = "fixture", ExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
            })
        };
        rig.DataStore.Data.Settings.RemoteUseDevTunnel = true;
        typeof(RemoteDevTunnelHost).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, state);
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        await ExerciseAndroidTunnelAsync(rig, origin, new TunnelBrowser(browser, rig.BaseUrl),
            () => new TestTunnelGateway(rig.BaseUrl));
    });

    [SkippableFact]
    public async Task AndroidPhoneOverRealPrivateDevTunnel()
    {
        var cli = Environment.GetEnvironmentVariable("LUMI_DEVTUNNEL_TEST_CLI");
        Skip.If(!File.Exists(cli), "Requires the signed-in Microsoft Dev Tunnel CLI on PATH and LUMI_DEVTUNNEL_TEST_CLI.");
        Task<string> Run(string[] args, CancellationToken ct) => RemoteDevTunnelCli.RunAsync(cli!, args, ct);
        var owner = await RemoteDevTunnelHost.EnsureMicrosoftIdentityAsync(Run, () => { }, default);
        Skip.If(owner is null, "The live test never starts a sign-in.");

        var id = RemoteDevTunnelHost.CreateProfileTunnelId();
        string? owned = null;
        try
        {
            await RunAsync(async rig =>
            {
                try
                {
                    await WaitAsync(() => rig.Server.DevTunnelOrigin is not null || rig.Server.DevTunnelError is not null,
                        "the private relay to start");
                    Assert.True(rig.Server.DevTunnelOrigin is not null, rig.Server.DevTunnelError);
                    var origin = rig.Server.DevTunnelOrigin!;
                    Assert.True(RemoteTunnelSignIn.IsOrigin(origin));
                    // The test's signed-in owner takes the browser's place at Microsoft's gateway.
                    // The phone has no grant until the PC answers its proof through that gateway.
                    using var browser = new HttpClient(new HubDevTunnel(origin, async ct => new HubDevTunnel.Grant(
                        await RemoteDevTunnelHost.IssueConnectAccessAsync(rig.DataStore.Data.Settings.RemoteDevTunnelId,
                            rig.Server.Port, owner!.Value, Run, ct),
                        token => RemoteDevTunnelHost.RequireSameIdentityAsync(Run, owner.Value, token)),
                        new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }));
                    await ExerciseAndroidTunnelAsync(rig, origin, new TunnelBrowser(browser, origin));
                }
                finally
                {
                    var route = rig.DataStore.Data.Settings.RemoteDevTunnelId;
                    if (route.StartsWith(id + ".", StringComparison.Ordinal))
                        owned = route;
                }
            }, seed: data =>
            {
                data.Settings.RemoteUseDevTunnel = true;
                data.Settings.RemoteDevTunnelId = id;
            });
        }
        finally
        {
            if (owned is not null)
                await RemoteDevTunnelCli.RunAsync(cli!, ["delete", owned], default);
        }
    }

    private sealed class TunnelBrowser(HttpClient browser, string address) : IPhoneTunnelPlatform
    {
        private readonly Dictionary<string, RemoteTunnelAccess?> _storage = [];
        public RemoteTunnelAccess? Read(string key) => _storage.GetValueOrDefault(key);
        public void Write(string key, RemoteTunnelAccess? access) => _storage[key] = access;

        public async Task<string?> SignInAsync(string origin, string proof, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address + RemoteProtocol.Routes.TunnelSignIn);
            request.Headers.Add("Origin", origin);
            request.Headers.Add(RemoteTunnelSignIn.ProofHeader, proof);
            using var response = await browser.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return null;
            response.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(ct), RemoteJsonContext.Default.String);
        }
    }

    private static async Task ExerciseAndroidTunnelAsync(Rig rig, string origin, TunnelBrowser browser,
        Func<HttpMessageHandler>? transport = null)
    {
        rig.DataStore.Data.Settings.HubEnabled = rig.DataStore.Data.Settings.HubDiscoverable = true;
        rig.Server.BeginPhoneInvitation();
        var invite = rig.Server.PhoneInvitation!;
        var proof = RemoteTunnelSignIn.CreateProof(origin, invite, DateTimeOffset.UtcNow);
        var settings = rig.PhoneStore.Load();
        var store = new PhoneTunnelStore(browser);
        LumiRemoteClient Phone(PhoneTunnelStore credentials) =>
            new(settings.DeviceId, "Android", credentials.CreateHandler(transport?.Invoke()));
        var client = Phone(store);
        await using var shell = new MobileShellViewModel(client, new LumiDiscoveryClient(), rig.PhoneStore);
        await shell.HandleConnectionLaunchAsync(new(origin, invite));
        Assert.NotNull(rig.Server.PhoneInvitation);
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        Assert.True(shell.IsPaired, shell.Connect.ErrorText);
        await WaitAsync(() => shell.IsConnected, "Android's first snapshot");
        Assert.Null(rig.Server.PhoneInvitation);
        Assert.Null(await browser.SignInAsync(origin, proof, default));
        var created = await shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat) { KeepHostInBackground = true }
            .With("title", "Android tunnel chat"));
        Assert.True(created.Ok, created.Error);
        await WaitAsync(() => shell.ChatList.TotalChats == 1, "a chat list update through the relay");
        var uploaded = await client.UploadAsync("phone.txt", "phone"u8.ToArray(), default);
        Assert.True(uploaded.Ok, uploaded.Error);
        Assert.Equal("phone", await File.ReadAllTextAsync(uploaded.Path!));
        Assert.Null(rig.Main.ChatVM.CurrentChat);
#if WINDOWS
        // WebSocket upgrades don't use the HTTP test hop. Exercise the native socket over real WSS.
        if (transport is null)
        {
            var chat = Assert.Single(rig.DataStore.Data.Chats);
            Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
            var tab = rig.Main.ChatVM.GetOrCreateBrowserService(chat.Id);
            shell.Chat.Reset(chat.Id, chat.Title);
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.Id, HasBrowser = true });
            shell.Chat.OpenLiveBrowserCommand.Execute(null);
            Assert.NotNull(shell.Chat.LiveBrowser);
            await WaitAsync(() => tab.HasLiveView || shell.Chat.LiveBrowser.HasError, "the private WebSocket upgrade");
            Assert.True(tab.HasLiveView, shell.Chat.LiveBrowser.Error);
            shell.Chat.OpenLiveBrowserCommand.Execute(null);
        }
#endif
        await shell.NotifyApplicationDeactivatedAsync();
        await shell.NotifyApplicationActivatedAsync();
        await WaitAsync(() => shell.IsConnected, "the foreground stream to return");

        // A fresh process restores the saved grant; the foreground service opens its own client.
        var saved = rig.PhoneStore.Load();
        var notificationClient = Phone(new PhoneTunnelStore(browser));
        notificationClient.Configure(saved.BaseUrl, saved.Token, saved.HostId);
        var presenter = new RecordingPresenter();
        await using var service = new PhoneListener(new PhoneNotificationListener(notificationClient,
            presenter, new PhoneNotificationLedger(null)), notificationClient);
        service.Listener.Start();
        await WaitAsync(() => service.Listener.State == PhoneNotificationLinkState.Connected, "Android notifications");
        var test = await client.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.TestNotification), default);
        Assert.True(test.Ok, test.Error);
        await WaitAsync(() => presenter.Shown.Count == 1, "the notification on the second stream");

        await client.StopEventStreamAsync();
        store.Forget(origin, saved.Token);
        client.Configure(saved.BaseUrl, saved.Token, saved.HostId);
        Assert.Null(await client.HelloAsync(origin, default));
        Assert.Equal(RemoteLinkState.GatewaySignInRequired, client.State);
        await WaitAsync(() => shell.ShowGatewaySignInAction, "the phone's sign-in action");
        Assert.Equal(saved.Token, rig.PhoneStore.Load().Token);
        await shell.SignInToGatewayCommand.ExecuteAsync(null);
        await WaitAsync(() => shell.IsConnected, "signing in again without re-pairing");
        Assert.Equal(saved.Token, rig.PhoneStore.Load().Token);
        await rig.Server.RevokeDeviceAsync(client.DeviceId);
        await WaitAsync(() => !shell.IsPaired && service.Listener.State == PhoneNotificationLinkState.Unpaired,
            "the revoked pairing to leave both streams");
        Assert.Null(await browser.SignInAsync(origin, RemoteTunnelSignIn.CreateProof(origin, saved.Token, DateTimeOffset.UtcNow), default));
    }

    // Stand in only for Microsoft's HTTPS hop. The request still goes through the real client,
    // the native tunnel handler, the loopback listener and Lumi's own pairing/authorization.
    private sealed class TestTunnelGateway(string address) : DelegatingHandler(
        new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("tunnel fixture", Assert.Single(request.Headers.GetValues("X-Tunnel-Authorization")));
            if (request.RequestUri!.Scheme == "wss")
            {
                Assert.Equal(RemoteProtocol.Routes.BrowserLive, request.RequestUri.AbsolutePath);
                Assert.False(request.Headers.Contains(RemoteProtocol.DeviceTokenHeader));
            }
            request.Headers.Remove("X-Tunnel-Authorization");
            request.RequestUri = new Uri(address + request.RequestUri!.PathAndQuery);
            return base.SendAsync(request, ct);
        }
    }

    [Fact]
    public Task HubWindowsUsingTheSamePairingKeepIndependentChats() => RunAsync(async rig =>
    {
        using var events = new RemoteEventHub(rig.DataStore, rig.Main, () => []);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var original = Guid.NewGuid();
        var destination = Guid.NewGuid();
        using var a = events.AddClient(Stream.Null, "laptop", subscription: new() { WindowId = first, ChatId = original });
        using var b = events.AddClient(Stream.Null, "laptop", subscription: new() { WindowId = second, ChatId = original });
        await events.UpdateSubscriptionAsync("laptop", new() { WindowId = second, Generation = 1, ChatId = destination });
        Assert.True(a.WantsChat(original));
        Assert.False(a.WantsChat(destination));
        Assert.True(b.WantsChat(destination));
        Assert.False(b.WantsChat(original));
        Assert.False(events.IsChatOnPhoneScreen(destination));
        Assert.False(events.HasForegroundClient());
        using var phone = events.AddClient(Stream.Null, "phone", subscription: new() { ChatId = destination });
        Assert.True(events.IsChatOnPhoneScreen(destination));
        Assert.True(events.HasForegroundClient());
    });

    [Fact]
    public Task DevTunnelWithoutVerifiedHostRejectsAssetsHandshakeAndPairedApi() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        rig.DataStore.Data.Settings.RemoteUseDevTunnel = true;
        rig.DataStore.Data.Settings.RemoteAllowInsecureLan = true;
        Assert.Empty(rig.Server.ListenAddresses);
        rig.Main.SettingsVM.RefreshRemoteState(DateTimeOffset.UtcNow);
        Assert.False(rig.Main.SettingsVM.IsMobileSetupChoiceEnabled);
        Assert.False(rig.Main.SettingsVM.IsMobileAndroidSetupChoiceEnabled);
        Assert.False(rig.Main.SettingsVM.IsMobileLocalNetworkSelected);

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceTokenHeader, Assert.IsType<string>(rig.Client.Token));
        http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceIdHeader, rig.Client.DeviceId);
        foreach (var path in new[] { "/app/", RemoteProtocol.Routes.Hello, RemoteProtocol.Routes.Snapshot })
        {
            using var response = await http.GetAsync(rig.BaseUrl + path);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, rig.BaseUrl + RemoteProtocol.Routes.Pair)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.ExpectContinue = true;
        using var pairing = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Forbidden, pairing.StatusCode);

        using var browserNavigation = new HttpRequestMessage(HttpMethod.Get, rig.BaseUrl + RemoteProtocol.Routes.Snapshot);
        browserNavigation.Headers.Add("Sec-Fetch-Mode", "navigate");
        browserNavigation.Headers.Add("Sec-Fetch-Dest", "document");
        using var closedTunnelNavigation = await http.SendAsync(browserNavigation);
        Assert.Equal(HttpStatusCode.Forbidden, closedTunnelNavigation.StatusCode);
        Assert.Null(closedTunnelNavigation.Headers.Location);
    });

    private static async Task WaitAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;

            await Task.Delay(20);
        }

        Assert.Fail($"Timed out waiting for: {because}");
    }

    /// <summary>
    /// Waits until <paramref name="counter"/> stops moving, then returns its settled value. Lets a
    /// test measure only the events its own action caused, instead of ones still in flight.
    /// </summary>
    private static async Task<int> SettleAsync(Func<int> counter)
    {
        var last = counter();
        var stableSince = DateTime.UtcNow;

        while (DateTime.UtcNow - stableSince < TimeSpan.FromMilliseconds(400))
        {
            await Task.Delay(20);
            var current = counter();
            if (current == last)
                continue;

            last = current;
            stableSince = DateTime.UtcNow;
        }

        return last;
    }

    /// <summary>
    /// The rig must never bind <see cref="RemoteProtocol.DefaultPort"/>. It used to: the seed set
    /// <c>RemoteAccessPort = FreePort()</c> believing that meant "ask the OS for a free port", but
    /// <c>LumiRemoteServer.Start</c> reads a non-positive value as "use the production default".
    /// Whenever that port happened to be free, the test server claimed the real companion port, and
    /// a phone paired to the developer's own Lumi reconnected into a server with no known devices,
    /// took a 401 and threw its pairing token away. Running the suite silently unpaired a real phone.
    /// </summary>
    [Fact]
    public Task TheTestServerNeverBindsTheRealCompanionPort() => RunAsync(rig =>
    {
        Assert.NotEqual(RemoteProtocol.DefaultPort, rig.Server.Port);
        Assert.True(rig.Server.Port > 0);
        return Task.CompletedTask;
    });

    [Fact]
    public Task TailscaleAvailabilityRefreshesWithoutRestartingLumi()
    {
        var address = IPAddress.Parse("100.64.12.34");
        var available = 0;
        var probes = 0;
        IReadOnlySet<IPAddress> Provider()
        {
            var isAvailable = Volatile.Read(ref available) == 1;
            Interlocked.Increment(ref probes);
            return isAvailable
                ? new HashSet<IPAddress> { address }
                : new HashSet<IPAddress>();
        }

        return RunAsync(
            async rig =>
            {
                await WaitAsync(() => Volatile.Read(ref probes) > 0, "the initial Tailscale probe");
                Assert.Empty(rig.Server.VerifiedTailscaleAddresses);
                Assert.False(rig.Main.SettingsVM.IsMobileTailscaleAvailable);

                Volatile.Write(ref available, 1);
                await WaitAsync(
                    () => rig.Main.SettingsVM.IsMobileTailscaleAvailable,
                    "automatic Tailscale recovery without a network address change");
                Assert.Contains(address, rig.Server.VerifiedTailscaleAddresses);
                Assert.True(rig.Main.SettingsVM.IsMobileTailscaleSelected);

                rig.Main.SettingsVM.SelectMobileLocalNetworkCommand.Execute(null);
                Assert.Equal(RemoteNetwork.LocalNetwork, rig.Main.SettingsVM.DeviceNetwork);
                Assert.True(rig.Main.SettingsVM.IsMobileLocalNetworkSelected);

                rig.Main.SettingsVM.SelectMobileTailscaleCommand.Execute(null);
                Assert.Equal(RemoteNetwork.Tailscale, rig.Main.SettingsVM.DeviceNetwork);
                Assert.True(rig.Main.SettingsVM.IsMobileTailscaleSelected);
            },
            tailscaleAddressProvider: Provider);
    }

    [Fact]
    public Task StaleFirstTailscaleProbeDoesNotOverwriteNewerRun()
    {
        var address = IPAddress.Parse("100.64.12.35");
        var probeCalls = 0;
        var firstProbeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstProbeReturning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        IReadOnlySet<IPAddress> Provider()
        {
            if (Interlocked.Increment(ref probeCalls) == 1)
            {
                firstProbeStarted.TrySetResult();
                releaseFirstProbe.Task.Wait(TimeSpan.FromSeconds(30));
                firstProbeReturning.TrySetResult();
                return new HashSet<IPAddress>();
            }

            return new HashSet<IPAddress> { address };
        }

        return RunAsync(
            async rig =>
            {
                try
                {
                    await firstProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

                    // Switch mobile access off and back on while the original probe is pending.
                    rig.Main.SettingsVM.RemoteAccessEnabled = false;
                    Assert.False(rig.Server.IsRunning);
                    rig.Main.SettingsVM.RemoteAccessEnabled = true;
                    Assert.True(rig.Server.IsRunning);

                    await WaitAsync(
                        () => rig.Main.SettingsVM.IsMobileTailscaleAvailable,
                        "the restarted run to verify Tailscale");
                    Assert.Contains(address, rig.Server.VerifiedTailscaleAddresses);

                    releaseFirstProbe.TrySetResult();
                    await firstProbeReturning.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Task.Delay(150);
                    Dispatcher.UIThread.RunJobs();

                    Assert.Contains(address, rig.Server.VerifiedTailscaleAddresses);
                    Assert.True(rig.Server.IsTailscaleAvailable);
                    Assert.True(rig.Main.SettingsVM.IsMobileTailscaleAvailable);
                    Assert.Equal(2, Volatile.Read(ref probeCalls));
                }
                finally
                {
                    releaseFirstProbe.TrySetResult();
                }
            },
            tailscaleAddressProvider: Provider);
    }

    [Fact]
    public Task RestartingTheServerStartsANewTranscriptRevisionEpoch()
    {
        var chatId = Guid.NewGuid();
        return RunAsync(
            async rig =>
            {
                var firstHello = Assert.IsType<RemoteHello>(
                    await rig.Client.HelloAsync(rig.BaseUrl, CancellationToken.None));
                var pair = await rig.Client.PairAsync(
                    rig.BaseUrl,
                    rig.Server.BeginPairing(),
                    CancellationToken.None);
                Assert.True(pair.Ok, pair.Error);

                var firstTranscript = Assert.IsType<RemoteTranscript>(
                    await rig.Client.GetTranscriptAsync(chatId, CancellationToken.None));
                Assert.Equal(firstHello.InstanceId, firstTranscript.RevisionEpoch);

                rig.Server.Stop();
                rig.Server.Start();

                var secondHello = Assert.IsType<RemoteHello>(
                    await rig.Client.HelloAsync(rig.BaseUrl, CancellationToken.None));
                var secondTranscript = Assert.IsType<RemoteTranscript>(
                    await rig.Client.GetTranscriptAsync(chatId, CancellationToken.None));

                Assert.NotEqual(firstHello.InstanceId, secondHello.InstanceId);
                Assert.NotNull(firstHello.HostId);
                Assert.Equal(firstHello.HostId, secondHello.HostId);
                Assert.Equal(secondHello.InstanceId, secondTranscript.RevisionEpoch);
                Assert.NotEqual(firstTranscript.RevisionEpoch, secondTranscript.RevisionEpoch);
            },
            data =>
            {
                data.Chats.Add(new Chat
                {
                    Id = chatId,
                    Title = "Restart epoch",
                    Messages =
                    [
                        new ChatMessage
                        {
                            Id = Guid.NewGuid(),
                            Role = "assistant",
                            Content = "survives restart",
                            Timestamp = DateTime.UtcNow
                        }
                    ]
                });
            });
    }

    /// <summary>
    /// A restarted phone shows the chat it keeps before the desktop answers. The desktop then confirms it in place,
    /// corrects a chat that moved on meanwhile, and one deleted there leaves the phone.
    /// </summary>
    [Fact]
    public Task ARestartedPhoneShowsItsChatsAndTheDesktopThenConfirmsOrCorrectsThem()
    {
        var (same, moved, deleted) = (NewChat("Same"), NewChat("Moved"), NewChat("Deleted"));
        return RunAsync(
            async rig =>
            {
                rig.Shell.ShowStartupSurface();
                await PairAsync(rig);
                rig.Shell.KeepsChats = true;
                foreach (var chat in new[] { deleted, moved, same })
                    await OpenOnPhoneAsync(rig.Shell, chat, "As it was");
                await rig.Shell.NotifyApplicationDeactivatedAsync();
                await WaitAsync(() => rig.Shell.StoredChatsSummary.StartsWith('3'), "the three chats to be kept");

                rig.Server.Stop();
                moved.Messages.Add(new ChatMessage { Role = "user", Content = "And now?" });
                moved.Messages.Add(new ChatMessage { Role = "assistant", Content = "Moved on" });
                moved.UpdatedAt = DateTimeOffset.Now;
                rig.DataStore.Data.Chats.Remove(deleted);

                await using var phone = new MobileShellViewModel(
                    new LumiRemoteClient("test-device", "Test Phone"), new LumiDiscoveryClient(), rig.PhoneStore);
                phone.ShowStartupSurface();
                Assert.Equal(same.Id, phone.Chat.ChatId);
                Assert.Equal("As it was", LastAnswer(phone));
                Assert.True(phone.Chat.AwaitsPc);
                var turns = phone.Chat.Turns.ToArray();

                rig.Server.Start();
                await phone.StartAsync();
                await WaitAsync(() => !phone.Chat.AwaitsPc, "the desktop to confirm the chat on screen");
                Assert.Equal(turns, phone.Chat.Turns);
                // The list behind a chat isn't sent; it catches up as it opens.
                phone.IsNavigationOpen = true;
                await WaitAsync(() => phone.ChatList.FindLoadedChat(deleted.Id) is null, "the deleted chat to leave the list");
                await OpenOnPhoneAsync(phone, moved, "Moved on");
                await phone.NotifyApplicationDeactivatedAsync();
                await WaitAsync(() => phone.StoredChatsSummary.StartsWith('2'), "the deleted chat to leave the phone");
            },
            data => data.Chats.AddRange([same, moved, deleted]));

        static Chat NewChat(string title) => new()
        {
            Title = title,
            Messages =
            [
                new ChatMessage { Role = "user", Content = $"About {title}" },
                new ChatMessage { Role = "assistant", Content = "As it was" }
            ]
        };

        static string? LastAnswer(MobileShellViewModel phone) =>
            phone.Chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>().LastOrDefault()?.Text;

        static async Task OpenOnPhoneAsync(MobileShellViewModel phone, Chat chat, string answer)
        {
            await WaitAsync(() => phone.ChatList.FindChat(chat.Id) is not null, $"{chat.Title} in the list");
            phone.ChatList.OpenChatCommand.Execute(phone.ChatList.FindChat(chat.Id));
            await WaitAsync(
                () => phone.Chat.ChatId == chat.Id && !phone.Chat.AwaitsPc && LastAnswer(phone) == answer, $"{chat.Title} on the phone");
        }
    }

    [Fact]
    public Task DeletingASender_RemovesTheLinkFromACachedHandoff()
    {
        var sender = new Chat { Title = "Manager" };
        var chat = new Chat { Title = "Worker" };
        var author = RemoteChatSender.AuthorFor(sender.Title);
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Check it.", Author = author, SenderChatId = sender.Id });
        return RunAsync(async rig =>
        {
            await PairAsync(rig);
            var initial = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
                chat.Id, null, 48, null, CancellationToken.None));
            Assert.Equal(sender.Id, Assert.Single(initial.Turns.SelectMany(turn => turn.Items)).LinkedChatId);

            var deleted = await rig.Client.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.DeleteChat)
                .With("chatId", sender.Id.ToString()), CancellationToken.None);
            Assert.True(deleted.Ok, deleted.Error);
            var updated = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
                chat.Id, null, 48, initial.TranscriptVersion, CancellationToken.None));
            var handoff = Assert.Single(updated.Turns.SelectMany(turn => turn.Items));
            Assert.Equal(author, handoff.Author);
            Assert.Null(handoff.LinkedChatId);
            Assert.Equal(sender.Id, chat.Messages[0].SenderChatId);
        }, data => data.Chats.AddRange([sender, chat]));
    }

    /// <summary>
    /// The phone names the latest window it already shows; the real server answers an identical
    /// projection with no body, and any change it can show — an in-memory edit no event announced,
    /// a display setting — brings the whole window back. History pages are never conditional.
    /// </summary>
    [Fact]
    public Task AnUnchangedTranscriptComesBackWithoutItsBody()
    {
        var chatId = Guid.NewGuid();
        Chat? chat = null;
        return RunAsync(
            async rig =>
            {
                Assert.IsType<RemoteHello>(await rig.Client.HelloAsync(rig.BaseUrl, CancellationToken.None));
                var pair = await rig.Client.PairAsync(rig.BaseUrl, rig.Server.BeginPairing(), CancellationToken.None);
                Assert.True(pair.Ok, pair.Error);
                Assert.True(rig.Client.SupportsConditionalTranscript);

                var limit = RemoteProtocol.CompactTranscriptWindowVisibleItemLimit;
                var full = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
                    chatId, null, limit, knownVersion: null, CancellationToken.None));
                Assert.False(full.IsUnchanged);
                Assert.False(string.IsNullOrEmpty(full.TranscriptVersion));
                Assert.Contains(full.Turns.SelectMany(turn => turn.Items), item => item.Text == "first answer");

                var unchanged = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
                    chatId, null, limit, full.TranscriptVersion, CancellationToken.None));
                Assert.True(unchanged.IsUnchanged);
                Assert.Equal(full.TranscriptVersion, unchanged.TranscriptVersion);
                Assert.Empty(unchanged.Turns);
                Assert.Equal(chatId, unchanged.Status?.ChatId);
                Assert.Equal(1, rig.Client.Stats.Snapshot().TranscriptsUnchanged);

                chat!.Messages[1].IsProgress = false;
                var reclassified = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
                    chatId, null, limit, full.TranscriptVersion, CancellationToken.None));
                Assert.False(reclassified.IsUnchanged);
                Assert.NotEqual(full.TranscriptVersion, reclassified.TranscriptVersion);
                Assert.False(Assert.Single(reclassified.Turns.SelectMany(turn => turn.Items),
                    item => item.Kind == RemoteProtocol.ItemKinds.Assistant).IsProgress);

                chat.Messages.Add(new ChatMessage
                {
                    Id = Guid.NewGuid(),
                    Role = "assistant",
                    Content = "second answer",
                    IsProgress = false,
                    Timestamp = DateTime.UtcNow
                });
                var edited = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
                    chatId, null, limit, reclassified.TranscriptVersion, CancellationToken.None));
                Assert.False(edited.IsUnchanged);
                Assert.NotEqual(reclassified.TranscriptVersion, edited.TranscriptVersion);
                Assert.Contains(edited.Turns.SelectMany(turn => turn.Items), item => item.Text == "second answer");
                Assert.All(edited.Turns.SelectMany(turn => turn.Items)
                    .Where(item => item.Kind == RemoteProtocol.ItemKinds.Assistant),
                    item => Assert.False(item.IsProgress));

                rig.DataStore.Data.Settings.ShowToolCalls = !rig.DataStore.Data.Settings.ShowToolCalls;
                var resettled = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
                    chatId, null, limit, edited.TranscriptVersion, CancellationToken.None));
                Assert.False(resettled.IsUnchanged);
                Assert.NotEqual(edited.TranscriptVersion, resettled.TranscriptVersion);

                var history = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
                    chatId, 1, limit, resettled.TranscriptVersion, CancellationToken.None));
                Assert.False(history.IsUnchanged);
                Assert.Null(history.TranscriptVersion);
            },
            data =>
            {
                chat = new Chat
                {
                    Id = chatId,
                    Title = "Conditional",
                    Messages =
                    [
                        new ChatMessage { Id = Guid.NewGuid(), Role = "user", Content = "question", Timestamp = DateTime.UtcNow },
                        new ChatMessage { Id = Guid.NewGuid(), Role = "assistant", Content = "first answer", Timestamp = DateTime.UtcNow }
                    ]
                };
                data.Chats.Add(chat);
            });
    }

    /// <summary>
    /// A phone that reopens names the snapshot sections it holds; the server sends only those that
    /// changed. The chat page and library keep their versions while only a setting moves.
    /// </summary>
    [Fact]
    public Task ASnapshotSendsOnlyTheSectionsThePhoneDoesNotHave() => RunAsync(async rig =>
    {
        Assert.IsType<RemoteHello>(await rig.Client.HelloAsync(rig.BaseUrl, CancellationToken.None));
        var pair = await rig.Client.PairAsync(rig.BaseUrl, rig.Server.BeginPairing(), CancellationToken.None);
        Assert.True(pair.Ok, pair.Error);

        var first = Assert.IsType<RemoteSnapshot>(await rig.Client.GetSnapshotAsync(CancellationToken.None));
        Assert.Null(first.UnchangedSections);
        var known = new Dictionary<string, string>
        {
            [RemoteProtocol.SnapshotSections.Chats] = Assert.IsType<string>(first.ChatsVersion),
            [RemoteProtocol.SnapshotSections.Library] = Assert.IsType<string>(first.LibraryVersion),
            [RemoteProtocol.SnapshotSections.Settings] = Assert.IsType<string>(first.SettingsVersion)
        };

        var reopened = Assert.IsType<RemoteSnapshot>(await rig.Client.GetSnapshotAsync(known, CancellationToken.None));
        Assert.Equal(
            [RemoteProtocol.SnapshotSections.Chats, RemoteProtocol.SnapshotSections.Library, RemoteProtocol.SnapshotSections.Settings],
            reopened.UnchangedSections);
        Assert.Equal(first.ChatsVersion, reopened.ChatsVersion);
        Assert.Equal("", reopened.Settings.UserName);

        rig.DataStore.Data.Settings.UserName = "Adir Hudayfi";
        var renamed = Assert.IsType<RemoteSnapshot>(await rig.Client.GetSnapshotAsync(known, CancellationToken.None));
        Assert.Equal(
            [RemoteProtocol.SnapshotSections.Chats, RemoteProtocol.SnapshotSections.Library],
            renamed.UnchangedSections);
        Assert.NotEqual(first.SettingsVersion, renamed.SettingsVersion);
        Assert.Equal("Adir Hudayfi", renamed.Settings.UserName);
    });

    /// <summary>
    /// The whole composer-configuration surface, end to end. Before this existed the phone could
    /// only send text: it inherited whatever model, agent, project and skills the PC happened to be
    /// set to, with no way to see or change any of them. Each picker is exercised in one test
    /// because they share a single <c>configure_chat</c> round trip — if the routing breaks, all of
    /// them break together, and separate tests would only report the same failure four times.
    /// </summary>
    [Fact]
    public Task PhoneCanConfigureTheModelAgentProjectAndSkillsOfAChat() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Configurable"),
            "the chat list to arrive");

        var chat = rig.DataStore.Data.Chats.First(c => c.Title == "Configurable");
        rig.Shell.ChatList.OpenChatCommand.Execute(
            rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).First(c => c.Title == "Configurable"));

        // The catalogs must reach the phone, or its pickers would be empty and nothing below is
        // reachable by a real user.
        await WaitAsync(() => rig.Shell.Chat.AvailableAgents.Any(a => a.Name == "Scout"),
            "the agent catalog to reach the phone");
        Assert.Contains(rig.Shell.Chat.AvailableSkills, s => s.Name == "Deploy");
        Assert.Contains(rig.Shell.Chat.AvailableProjects, p => p.Name == "Apollo");

        // ── Model ──
        rig.Shell.Chat.Model = "claude-opus-5";
        await WaitAsync(() => rig.Main.ChatVM.CurrentChat?.Id == chat.Id,
            "configuration to activate the chat on the PC");
        await WaitAsync(() => rig.Main.ChatVM.SelectedModel == "claude-opus-5",
            "the model chosen on the phone to reach the PC");

        // ── Agent ──
        rig.Shell.Chat.AgentName = "Scout";
        await WaitAsync(() => rig.Main.ChatVM.SelectedAgentName == "Scout",
            "the agent chosen on the phone to reach the PC");

        // ── Project ──
        rig.Shell.Chat.ProjectName = "Apollo";
        await WaitAsync(() => rig.Main.ChatVM.SelectedProjectName == "Apollo",
            "the project chosen on the phone to reach the PC");

        // ── Skill add, via the same collection the composer's "+" menu writes into ──
        rig.Shell.Chat.SkillChips.Add(new StrataTheme.Controls.StrataComposerChip("Deploy"));
        await WaitAsync(
            () => rig.Main.ChatVM.ActiveSkillChips
                .OfType<StrataTheme.Controls.StrataComposerChip>()
                .Any(c => c.Name == "Deploy"),
            "the skill added on the phone to reach the PC");

        // ── Skill remove ──
        await rig.Shell.Chat.RemoveSkillCommand.ExecuteAsync(
            new StrataTheme.Controls.StrataComposerChip("Deploy"));
        await WaitAsync(
            () => !rig.Main.ChatVM.ActiveSkillChips
                .OfType<StrataTheme.Controls.StrataComposerChip>()
                .Any(c => c.Name == "Deploy"),
            "the skill removed on the phone to clear on the PC");
    },
    seed: data =>
    {
        data.Chats.Add(new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Configurable",
            UpdatedAt = DateTimeOffset.Now,
            MessageCount = 1,
            Messages =
            [
                new ChatMessage
                {
                    Id = Guid.NewGuid(),
                    Role = "assistant",
                    Content = "Existing conversation",
                    Timestamp = DateTime.UtcNow
                }
            ]
        });

        data.Projects.Add(new Project { Id = Guid.NewGuid(), Name = "Apollo" });
        data.Skills.Add(new Skill { Id = Guid.NewGuid(), Name = "Deploy", IconGlyph = "🚀" });
        data.Agents.Add(new LumiAgent { Id = Guid.NewGuid(), Name = "Scout", IconGlyph = "🛰" });
    });

    [Fact]
    public Task OpeningAChatOnThePhoneClearsItsUnreadStateOnTheDesktop() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats)
                .Any(chat => chat.Title == "Unread on phone"),
            "the unread chat to reach the phone");

        var item = rig.Shell.ChatList.Groups
            .SelectMany(group => group.Chats)
            .First(chat => chat.Title == "Unread on phone");
        rig.Shell.ChatList.OpenChatCommand.Execute(item);

        await WaitAsync(
            () => !rig.DataStore.Data.Chats.Single(chat => chat.Title == "Unread on phone").HasUnreadMessages,
            "opening the chat on the phone to mark it read");
    },
    seed: data =>
    {
        data.Chats.Add(new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Unread on phone",
            UpdatedAt = DateTimeOffset.Now,
            HasUnreadMessages = true
        });
    });

    [Fact]
    public async Task OpeningAnUnreadChatOnThePhoneIncludesInputMissingFromTheCachedDesktopList()
    {
        using var store = new ChatStore(Path.Combine(TestProfile.Root, $"remote-unread-{Guid.NewGuid():N}.db"));
        await RunAsync(async rig =>
        {
            var chat = await OpenChatWithStoredHistoryAsync(rig);
            var owner = rig.Main.ChatVM;
            rig.Main.NewChatCommand.Execute(null);
            Assert.Null(rig.Main.ActiveChatId);

            using var cancellation = new CancellationTokenSource();
            var waiting = owner.AskInputAsync(chat.Id, "form",
                """{"id":"trip","title":"Trip preferences","fields":[{"id":"city","label":"City"}]}""",
                cancellation.Token);
            try
            {
                await WaitAsync(() => chat.MessageCount == 5, "the input request to be saved");
                chat.HasUnreadMessages = true;
                await PairAsync(rig);

                var transcript = Assert.IsType<RemoteTranscript>(
                    await rig.Client.GetTranscriptAsync(chat.Id, CancellationToken.None));
                Assert.Equal(chat.MessageCount, transcript.TotalRawMessageCount);
                var input = Assert.Single(transcript.Turns.SelectMany(turn => turn.Items),
                    item => item.Kind == RemoteProtocol.ItemKinds.Input);
                Assert.Equal("Waiting", input.InputRequest!.Status);
                var row = Assert.IsType<ChatListItemViewModel>(rig.Shell.ChatList.FindChat(chat.Id));
                Assert.True(row.HasUnreadMessages);
                rig.Shell.ChatList.OpenChatCommand.Execute(row);
                await WaitAsync(() => !chat.HasUnreadMessages && !row.HasUnreadMessages,
                    "the phone to acknowledge the latest transcript on both devices");
                Assert.Null(rig.Main.ActiveChatId);
            }
            finally
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            }
        }, seed: SeedUnreadChat, chatStore: store);
    }

    [Fact]
    public async Task PhoneChecklistEditDoesNotReopenInterruptedInputWhenItLoadsTheChat()
    {
        using var store = new ChatStore(Path.Combine(TestProfile.Root, $"remote-input-{Guid.NewGuid():N}.db"));
        await RunAsync(async rig =>
        {
            var chat = Assert.Single(rig.DataStore.Data.Chats);
            var checklist = chat.Messages[1];
            checklist.Content = """
                ```checklist
                {"id":"prep","title":"Prep","items":[{"id":"passport","label":"Passport"}]}
                ```
                """;
            chat.Messages.Add(new ChatMessage
            {
                Role = "tool", ToolName = "ask_input", QuestionId = "trip", ToolStatus = "InProgress", InputKind = "form",
                InputDefinition = """{"id":"trip","title":"Trip preferences","fields":[{"id":"city","label":"City"}]}"""
            });
            await rig.DataStore.SaveChatAsync(chat);
            Assert.True(rig.DataStore.TryReleaseChatMessages(chat));
            await PairAsync(rig);

            Assert.Equal("Expired", await FormStatus());
            var result = await rig.Client.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.UpdateInteraction)
                .With("chatId", chat.Id.ToString()).With("messageId", checklist.Id.ToString())
                .With("blockId", "prep").With("state", new StrataTheme.Controls.InteractiveState { CheckedIds = ["passport"] }.ToJson()),
                CancellationToken.None);
            Assert.True(result.Ok, result.Error);
            Assert.True(rig.DataStore.GetTranscriptWindow(chat).IsLoaded);
            Assert.Equal("Expired", await FormStatus());

            async Task<string> FormStatus()
            {
                var transcript = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(chat.Id, CancellationToken.None));
                return Assert.Single(transcript.Turns.SelectMany(turn => turn.Items), item => item.InputRequest is not null)
                    .InputRequest!.Status;
            }
        }, seed: SeedUnreadChat, chatStore: store);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadFromAStreamingWindowDoesNotClearTheJustFinishedReply(bool recordedByQueuedFollowUp)
    {
        using var store = new ChatStore(Path.Combine(TestProfile.Root, $"remote-unread-{Guid.NewGuid():N}.db"));
        await RunAsync(async rig =>
        {
            var chat = await OpenChatWithStoredHistoryAsync(rig);
            await PairAsync(rig);

            var owner = rig.Main.ChatVM;
            var streams = Assert.IsType<Dictionary<Guid, ChatMessage>>(typeof(ChatViewModel)
                .GetField("_inProgressMessages", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner));
            var reply = new ChatMessage { Role = "assistant", Content = "Part of the reply", IsStreaming = true };
            streams.Add(chat.Id, reply);
            if (recordedByQueuedFollowUp)
            {
                chat.Messages.Add(reply);
                chat.Messages.Add(new ChatMessage { Role = "user", Content = "Queued follow-up", SteerDelivery = MessageSteerState.Queued });
                await rig.DataStore.SaveChatAsync(chat);
            }
            var during = Assert.IsType<RemoteTranscript>(
                await rig.Client.GetTranscriptAsync(chat.Id, CancellationToken.None));
            Assert.Contains(during.Turns.SelectMany(turn => turn.Items),
                item => item.Id == reply.Id.ToString("N") && item.IsStreaming);
            Assert.Equal(recordedByQueuedFollowUp ? 6 : 5, during.TotalRawMessageCount);
            var readThrough = Assert.IsType<int>(during.ReadThroughMessageCount);
            Assert.Equal(4, readThrough);

            // Completion can grow the chat before a save or update an existing row in place.
            streams.Remove(chat.Id);
            reply.Content = "The complete reply";
            Assert.True(ChatViewModel.FinalizeTerminalAssistantMessage(chat, reply));
            chat.HasUnreadMessages = true;
            Assert.Equal(recordedByQueuedFollowUp ? 6 : 4, chat.MessageCount);

            var delayed = await AcknowledgeAsync(readThrough);
            Assert.True(delayed.Ok, delayed.Error);
            Assert.True(delayed.HasUnreadMessages);

            var latest = Assert.IsType<RemoteTranscript>(
                await rig.Client.GetTranscriptAsync(chat.Id, CancellationToken.None));
            Assert.Contains(latest.Turns.SelectMany(turn => turn.Items), item => item.Text == reply.Content);
            var caughtUp = await AcknowledgeAsync(latest.ReadThroughMessageCount ?? latest.TotalRawMessageCount);
            Assert.True(caughtUp.Ok, caughtUp.Error);
            Assert.False(chat.HasUnreadMessages);

            Task<RemoteCommandResult> AcknowledgeAsync(int count) => rig.Client.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.OpenChat).With("chatId", chat.Id.ToString())
                    .With("readThroughMessageCount", count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                CancellationToken.None);
        }, seed: SeedUnreadChat, chatStore: store);
    }

    private static async Task<Chat> OpenChatWithStoredHistoryAsync(Rig rig)
    {
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        await rig.DataStore.SaveChatAsync(chat);
        Assert.True(rig.DataStore.TryReleaseChatMessages(chat));
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        Assert.True(rig.DataStore.GetTranscriptWindow(chat).HasHistory);
        return chat;
    }

    private static void SeedUnreadChat(AppData data) => data.Chats.Add(new Chat
    {
        Title = "Unread conversation",
        Messages =
        [
            new ChatMessage { Role = "user", Content = "Plan a trip" },
            new ChatMessage { Role = "assistant", Content = "Let's plan it" },
            new ChatMessage { Role = "user", Content = "What do I need to decide?" },
            new ChatMessage { Role = "assistant", Content = "Start with the destination." },
        ]
    });

    [Theory]
    [InlineData(393, true)]
    [InlineData(1000, false)]
    public Task MobileReadActionsUpdateTheDesktopAndOnlyReopeningAcknowledgesAMark(
        double width, bool returnsToList) => RunAsync(async rig =>
    {
        var shell = rig.Shell;
        shell.UpdateLayout(width, 852);
        await PairAsync(rig);

        var chat = Assert.Single(rig.DataStore.Data.Chats);
        await WaitAsync(() => shell.IsConnected && shell.ChatList.FindChat(chat.Id) is not null,
            "the chat list to arrive");
        var row = shell.ChatList.FindChat(chat.Id)!;
        Assert.True(shell.SupportsChatReadState);
        shell.ChatList.OpenChatCommand.Execute(row);
        await WaitAsync(() => shell.IsConnected && shell.ShowOpenChatReadStateAction && !shell.Chat.IsLoading,
            "the open chat's read state to arrive");

        shell.Chat.IsRunSettingsSheetOpen = true;
        await shell.SetOpenChatReadStateCommand.ExecuteAsync(null);
        await WaitAsync(() => row.HasUnreadMessages && shell.Chat.HasUnreadMessages == true,
            "the mark to reach the phone and its chat list without a reload");
        Assert.True(chat.HasUnreadMessages);
        Assert.Same(chat, Assert.Single(rig.Main.UnreadChats).Chat);
        Assert.Null(rig.Main.ActiveChatId);
        Assert.Equal(returnsToList, shell.IsDrawerOverlay);

        // Even uncovering the same transcript (instead of selecting a row) must not undo the mark.
        shell.IsDrawerOpen = false;
        await shell.RefreshTranscriptAsync();
        await shell.RefreshTranscriptAsync();
        Assert.True(chat.HasUnreadMessages);

        await ToggleListReadStateAsync(wasUnread: true);
        Assert.False(chat.HasUnreadMessages);
        await WaitAsync(() => shell.ChatList.FindChat(chat.Id)?.HasUnreadMessages == false && shell.Chat.HasUnreadMessages == false,
            "the explicit read action to reach the phone");
        Assert.Empty(rig.Main.UnreadChats);

        await ToggleListReadStateAsync(wasUnread: false);
        await WaitAsync(() => shell.ChatList.FindChat(chat.Id)?.HasUnreadMessages == true && chat.HasUnreadMessages,
            "the drawer action to mark the chat unread");
        shell.ChatList.OpenChatCommand.Execute(Assert.IsType<ChatListItemViewModel>(shell.ChatList.FindChat(chat.Id)));
        await WaitAsync(() => !chat.HasUnreadMessages && shell.ChatList.FindChat(chat.Id)?.HasUnreadMessages == false,
            "intentionally reopening the chat to acknowledge its mark");
        Assert.Empty(rig.Main.UnreadChats);

        rig.Main.MarkChatUnreadCommand.Execute(chat);
        await WaitAsync(() => shell.Chat.HasUnreadMessages == true && row.HasUnreadMessages,
            "the desktop mark to reach the phone already showing the chat");
        await shell.RefreshTranscriptAsync();
        Assert.True(chat.HasUnreadMessages);
        shell.ChatList.OpenChatCommand.Execute(row);
        await WaitAsync(() => !chat.HasUnreadMessages && !row.HasUnreadMessages,
            "an explicit reopen to acknowledge the desktop mark");

        async Task ToggleListReadStateAsync(bool wasUnread)
        {
            // Uncovering the transcript can reconnect the stream. The real button is disabled until connected.
            await WaitAsync(() => shell.IsConnected && shell.ChatList.FindChat(chat.Id)?.HasUnreadMessages == wasUnread,
                "the list read-state action to be enabled with the expected label");
            shell.OpenChatActionsCommand.Execute(Assert.IsType<ChatListItemViewModel>(shell.ChatList.FindChat(chat.Id)));
            await shell.SetActionChatReadStateCommand.ExecuteAsync(null);
            Assert.Null(shell.ChatActionError);
            Assert.False(shell.IsChatActionsOpen);
        }
    }, seed: data => data.Chats.Add(new Chat { Title = "Read later" }));

    /// <summary>What a chat's header opens is asked of its PC, and what its bar does happens there, whatever the PC shows.</summary>
    [Fact]
    public async Task AChatsHeaderIsAnsweredByItsPc()
    {
        using var repository = new RemoteGitChangesTests.Repository();
        await repository.Git("init");
        await repository.Git("checkout", "-b", "trunk");
        File.WriteAllText(repository.File("notes.md"), "one\n");
        await repository.Git("add", ".");
        await repository.Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "fixture");
        File.WriteAllText(repository.File("notes.md"), "one\ntwo\n");
        var project = new Project { Name = "Work", WorkingDirectory = repository.Path };
        var chat = new Chat
        {
            Title = "Watched", ProjectId = project.Id, UpdatedAt = DateTimeOffset.Now, HasExactContextUsage = true,
            ContextCurrentTokens = 60_000, ContextTokenLimit = 200_000,
            Messages = [new ChatMessage { Role = "user", Content = "Go on" }, new ChatMessage { Role = "assistant", Content = "Done." }]
        };
        var other = new Chat { Title = "On the PC", UpdatedAt = DateTimeOffset.Now };
        await RunAsync(async rig =>
        {
            await PairAsync(rig);
            Assert.True(await rig.Main.OpenChatByIdAsync(other.Id));
            await WaitAsync(() => rig.Shell.ChatList.FindChat(chat.Id) is not null, "the chat list to arrive");
            rig.Shell.ChatList.OpenChatCommand.Execute(rig.Shell.ChatList.FindChat(chat.Id));
            var phone = rig.Shell.Chat;
            await WaitAsync(() => rig.Shell.IsConnected && phone.ChatId == chat.Id && phone.Turns.Count > 0 && phone.AvailableProjects.Count > 0,
                "the chat to open on the phone");

            await phone.Header.RefreshGitStatusCommand.ExecuteAsync(null);
            Assert.Equal("trunk", phone.Header.GitBranchLabel);
            Assert.False(phone.Header.IsWorktreeMode);
            Assert.Equal("+1", Assert.IsAssignableFrom<Lumi.UI.IChangeTotals>(phone.Header.WorkspaceGit).TotalAddedLabel);

            phone.IsContextSheetOpen = true;
            await WaitAsync(() => !phone.Header.IsContextPanelBusy, "the PC to tell about the context window");
            Assert.Null(phone.Header.ContextDetailsError);
            Assert.Equal(30, phone.Header.ContextUsagePercent);
            phone.IsContextSheetOpen = false;

            var facts = await rig.Client.GetChatDetailsAsync(chat.Id, RemoteChatDetails.FactsPart, false, [], CancellationToken.None);
            Assert.Equal(new RemoteChatFacts(chat.CreatedAt, 2, 0), facts?.Facts);
            Assert.Null(await rig.Client.GetChatDetailsAsync(Guid.NewGuid(), RemoteChatDetails.FactsPart, false, [], CancellationToken.None));

            // A new chat has only its project to ask about: where its first message would work.
            var checkout = await rig.Client.GetProjectCheckoutAsync(project.Id, CancellationToken.None);
            Assert.Equal(("trunk", 1), (checkout?.Branch, checkout?.ChangedFiles));
            Assert.Null(await rig.Client.GetProjectCheckoutAsync(Guid.NewGuid(), CancellationToken.None));

            chat.IsRunning = true;
            await phone.PauseChatCommand.ExecuteAsync(null);
            Assert.True(chat.IsPaused);
            chat.IsRunning = false;
            await WaitAsync(() => phone.Continuation == RemoteContinuation.Paused, "the pause to show on the phone");
            await phone.ResumeChatCommand.ExecuteAsync(null);
            Assert.False(chat.IsPaused);
            await WaitAsync(() => !phone.ShowContinuationStatus, "the pause to end on the phone");
            Assert.Null(phone.ErrorText);
            // None of it changes what the PC shows.
            Assert.Equal(other.Id, rig.Main.ActiveChatId);
        }, seed: data =>
        {
            data.Projects.Add(project);
            data.Chats.AddRange([chat, other]);
        });
    }

    [Fact]
    public async Task ARemoteStrategyStartsOnceOnTheAcceptedMessageAndNeverReachesTheProviderAsARunMode()
    {
        var recorder = new AcpAgentTests.Recorder(new AgentCapabilities { CanPause = true, HasRunOptions = true });
        var agent = new AgentRuntime("fixture", "Fixture", recorder);
        var chat = new Chat { Title = "Studio", AgentRuntimeId = agent.Id, LastModelUsed = agent.Selection() };
        await RunAsync(async rig =>
        {
            await PairAsync(rig);
            var client = rig.Client;
            var strategy = FactoryService.Definition.Id;
            Task<RemoteCommandResult> Configure(params string[] options) => client.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.ConfigureChat).With("chatId", chat.Id.ToString()).WithList("runOptions", options), default);
            Assert.False((await Configure(strategy, "Parallel")).Ok);
            Assert.True((await Configure(strategy)).Ok);
            Assert.Null(rig.DataStore.GetFactory(chat));
            Assert.Equal([strategy], (await client.GetTranscriptAsync(chat.Id, default))!.Status.RunOptions);

            var prompt = RemoteUserMessageContent.BuildPrompt("Organize the photos",
                [new() { FileName = "photo.jpg", Path = Path.Combine(TestProfile.Root, "opaque.jpg") }]);
            var send = new RemoteCommand(RemoteProtocol.Actions.SendMessage) { RequestId = Guid.NewGuid().ToString("N") }
                .With("chatId", chat.Id.ToString()).With("message", prompt).With("runOptions", strategy);
            var result = await client.SendCommandAsync(send, default);
            Assert.True(result.Ok, result.Error);
            await WaitAsync(() => recorder.Configuration is not null, "the configured session");
            Assert.Equal("Organize the photos", rig.DataStore.GetFactory(chat)!.Goal);
            Assert.Equal(ChatRunOptions.None, chat.DraftRunOptions);
            var message = Assert.Single(chat.Messages, message => message.Role == "user");
            Assert.Equal(ChatRunOptions.None, message.RunOptions);
            Assert.Equal(prompt, message.Content);
            Assert.Contains(recorder.Configuration!.Tools.Definitions!, tool => tool.Name == FactoryTools.Delivery);
            Assert.True((await client.SendCommandAsync(send, default)).Ok);
            Assert.Single(chat.Messages, message => message.Role == "user");
            Assert.False((await Configure(strategy)).Ok);
        }, data => data.Chats.Add(chat), agent: agent);
    }

    [Fact]
    public Task AFactoryOnAnotherDeviceFollowsTheTeamAndOpensOnlyItsOwnDeliveries() => RunAsync(async rig =>
    {
        var manager = new Chat { Title = "Photo Studio", Messages = [new() { Role = "user", Content = "Organize the photos" }] };
        var worker = new Chat { Title = "Matching", ParentChatId = manager.Id };
        var other = new Chat { Title = "On this computer" };
        rig.DataStore.Data.Chats.AddRange([manager, worker, other]);
        var path = Path.Combine(TestProfile.Root, $"album-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "The album");
        rig.DataStore.SetFactory(manager, new FactoryState("Find any photo")
        {
            WorkerIds = [worker.Id],
            WorkItems = [new("W1", "Group copies", "Private instructions", worker.Id, "done", "D1", null, null, null)],
            Deliveries = [new("D1", "Albums", null, "delivered", "Grouped the photos", [path])],
            Decisions = [new("K1", "Keep originals", null, "constraint", manager.Id, null)]
        });
        Assert.True(await rig.Main.OpenChatByIdAsync(other.Id));
        await PairAsync(rig);
        rig.Shell.OpenLinkedChat(manager.Id);
        var phone = rig.Shell.Chat;
        await WaitAsync(() => phone.StrategyPage is not null && !phone.IsLoading, "the team's header");
        Assert.Null(phone.Workspace);
        phone.ToggleWorkspaceCommand.Execute(null);
        await WaitAsync(() => phone.Workspace is { IsRead: true, Page: FactoryPage }, "the team's page");
        var page = Assert.IsAssignableFrom<FactoryPage>(phone.Workspace!.Page);
        Assert.Equal(manager.Id, page.Key);
        Assert.Equal(worker.Id, Assert.Single(page.Workers).Id);
        Assert.Equal("Keep originals", Assert.Single(page.Decisions).Title);
        var delivery = Assert.Single(page.Deliveries);
        Assert.Equal(worker.Id, Assert.Single(delivery.Work).Owner);
        delivery.ToggleCommand.Execute(null);
        var file = Assert.IsType<RemoteAttachment>(Assert.Single(delivery.Files).Source);
        Assert.Null(file.MessageId);
        Assert.Equal(Path.GetFileName(path), file.FileName);
        Assert.Empty(file.Path);
        var download = await rig.Shell.DownloadPreviewFileAsync(manager.Id, file, default);
        Assert.True(download.Path is not null, download.Error);
        try
        {
            Assert.Equal("The album", await File.ReadAllTextAsync(download.Path));
        }
        finally
        {
            File.Delete(download.Path);
        }

        var first = await ReadAsync(null);
        var json = JsonSerializer.Serialize(first, RemoteJsonContext.Default.RemoteStrategyPage);
        Assert.DoesNotContain("Private instructions", json);
        Assert.DoesNotContain(JsonSerializer.Serialize(path), json);
        Assert.True(await ReadAsync(first.Version) is { Team: null, Plan: null });
        worker.IsSessionActive = true;
        Assert.True(await ReadAsync(first.Version) is { Team.ShowPauseControl: true, Plan: null });

        phone.OpenParticipantCommand.Execute(worker.Id);
        await WaitAsync(() => phone.ChatId == worker.Id && !phone.IsLoading && phone.StrategyPage is not null, "the worker");
        phone.ToggleWorkspaceCommand.Execute(null);
        await WaitAsync(() => phone.Workspace is { IsRead: true }, "the same page in the worker's chat");
        Assert.Same(page, phone.Workspace!.Page);
        Assert.True(Assert.Single(page.Deliveries).ShowsFiles);
        Assert.False(phone.OpenParticipantCommand.CanExecute(worker.Id));
        Assert.True(phone.OpenParticipantCommand.CanExecute(manager.Id));
        Assert.Null(await page.SetPausedAsync(true));
        Assert.True(manager.IsPaused && worker.IsPaused);
        worker.IsSessionActive = false;
        Assert.Null(await page.SetPausedAsync(false));
        Assert.False(manager.IsPaused || worker.IsPaused);
        Assert.Equal(other.Id, rig.Main.ActiveChatId);
        Assert.Null((await rig.Shell.DownloadPreviewFileAsync(other.Id, file, default)).Path);

        async Task<RemoteStrategyPage> ReadAsync(string? known) => (await rig.Client.GetWorkspaceAsync(
            manager.Id, RemoteChatDetails.StrategyPart, null, known, default))!.Strategy!;
    });

    /// <summary>
    /// Both apps fill the same overview, each with its own rows, so what another device lists has to read as it does on the
    /// PC, with what is only in storage. Only what changed travels again, and a row opens what it opens there.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public async Task AChatsWorkspaceReadsTheSameOnAnotherDevice(string language)
    {
        using var repository = new RemoteGitChangesTests.Repository();
        await repository.Git("init");
        await repository.Git("checkout", "-b", "trunk");
        File.WriteAllText(repository.File("notes.md"), "one\n");
        await repository.Git("add", ".");
        await repository.Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "fixture");
        File.WriteAllText(repository.File("notes.md"), "one\ntwo\n");
        File.WriteAllText(repository.File("new.md"), "# New\n");
        using var store = new ChatStore(Path.Combine(TestProfile.Root, $"remote-workspace-{Guid.NewGuid():N}.db"));
        var project = new Project { Name = "Work", WorkingDirectory = repository.Path };
        var at = DateTimeOffset.Now.AddHours(-1);
        var agent = Step("agent", "task", new { description = "Look for races", prompt = "List them.", agent_type = "code-review", model = "gpt-6-luna" });
        var lateSearch = Step("late", "web_search", new { query = "API docs" });
        lateSearch.ParentToolCallId = agent.ToolCallId;
        var chat = new Chat
        {
            Title = "Watched", ProjectId = project.Id, UpdatedAt = DateTimeOffset.Now, PlanContent = "# Ship it\n\n- [x] Write\n- [ ] Review",
            Messages =
            [
                new()
                {
                    Role = "user", Content = "Read\nthe notes", Timestamp = at, Attachments = [repository.File("notes.md")],
                    ActiveSkills = [new() { Name = "Word", Description = "Writes documents" }]
                },
                Step("intent", "report_intent", new { intent = "Reading the notes" }),
                Step("search", "web_search", new { query = "release notes" }),
                Step("create", "create", new { path = repository.File("new.md"), file_text = "# New\n" }),
                Step("file", "announce_file", new { filePath = repository.File("new.md") }),
                agent,
                new()
                {
                    Role = "assistant", Content = "See [the guide](https://example.com/guide).", Timestamp = at,
                    Sources = [new() { Title = "Release notes", Url = "https://docs.example.com/notes", Snippet = "How" }]
                },
                new()
                {
                    Role = "user", Author = "Lumi Mobile", Timestamp = at,
                    Content = RemoteUserMessageContent.BuildPrompt("Go on", [new() { Path = repository.File("notes.md"), FileName = "notes.md" }])
                },
                lateSearch,
                Step("edit", "edit", new { path = repository.File("notes.md"), old_str = "one", new_str = "one\ntwo" }),
                new() { Role = "assistant", Content = "Done.", Timestamp = at },
                new() { Role = "error", Content = "It broke.", Timestamp = at }
            ]
        };
        var other = new Chat { Title = "On the PC", UpdatedAt = DateTimeOffset.Now };
        var paused = new BackgroundJob { ChatId = chat.Id, Name = "Nightly check", Description = "Paused copy", IsEnabled = false };
        await RunAsync(async rig =>
        {
            Loc.Load(language);
            Lumi.Mobile.Localization.ChatSessionStrings.Load(language);
            try
            {
                await rig.DataStore.SaveChatAsync(chat);
                Assert.True(rig.DataStore.TryReleaseChatMessages(chat));
                Assert.True(await rig.Main.OpenChatByIdAsync(other.Id));
                await PairAsync(rig);
                await WaitAsync(() => rig.Shell.ChatList.FindChat(chat.Id) is not null, "the chat list to arrive");
                rig.Shell.ChatList.OpenChatCommand.Execute(rig.Shell.ChatList.FindChat(chat.Id));
                var phone = rig.Shell.Chat;
                await WaitAsync(() => rig.Shell.IsConnected && phone.ChatId == chat.Id && phone.Turns.Count > 0, "the chat to open on the phone");

                phone.ToggleWorkspaceCommand.Execute(null);
                var shown = phone.Workspace!.Overview;
                await WaitAsync(() => shown is { HasGit: true, Edits.TotalCount: 2 }, "its Workspace");
                Assert.Equal(other.Id, rig.Main.ActiveChatId);
                Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
                var own = rig.Main.ChatVM.Workspace;
                await WaitAsync(() => own is { HasGit: true, Edits.TotalCount: 2 }, "the PC's own");
                Assert.Equal(
                    [
                        WorkspaceCategory.All, WorkspaceCategory.Plan, WorkspaceCategory.Agents, WorkspaceCategory.Jobs, WorkspaceCategory.Changes,
                        WorkspaceCategory.Files, WorkspaceCategory.Edits, WorkspaceCategory.Skills, WorkspaceCategory.Links,
                        WorkspaceCategory.Sources, WorkspaceCategory.Messages, WorkspaceCategory.Activity
                    ],
                    own.Categories.Where(chip => chip.IsAvailable).Select(chip => chip.Category));
                Assert.Equal(Read(own), Read(shown));

                var listed = await ListAsync(known: null);
                // The search belongs to the earlier run, not the edit in the exchange that was current when it ran.
                Assert.Equal(agent.Id, Assert.Single(listed.Activity!, row => row.Title == "API docs").MessageId);
                Assert.Equal(("Go on", 1), (listed.Messages![0].Text, listed.Messages[0].FileCount));
                var again = await ListAsync(listed.Version);
                Assert.Equal(listed.Version, again.Version);
                Assert.All(Lists(again), Assert.Null);
                var versions = listed.Version.Split('.');
                versions[0] = "older";
                Assert.Equal([true, .. Enumerable.Repeat(false, 10)], Lists(await ListAsync(string.Join('.', versions))).Select(list => list is not null));

                shown.Edits.All.Single(edit => edit.FileName == "notes.md").ShowDiffCommand!.Execute(null);
                await WaitAsync(() => phone.FilePreview?.Diff is not null, "what it changed there");
                Assert.Contains("+two", phone.FilePreview!.Diff!.UnifiedDiff);
                Assert.Single(shown.Skills.All).OpenCommand!.Execute(null);
                await WaitAsync(() => phone.Page?.Text is not null, "the skill");
                Assert.Contains("Ask for a title first.", phone.Page!.Text);
                foreach (var part in new[] { RemoteChatDetails.EditPart, RemoteChatDetails.SkillPart })
                    Assert.True(await rig.Client.GetWorkspaceAsync(chat.Id, part, "gone", null, CancellationToken.None) is { Edit: null, Skill: null });

                phone.LeavePaneCommand.Execute(null);
                shown.Jobs.All.Single(job => job.Description == paused.Description).OpenCommand.Execute(null);
                await WaitAsync(() => rig.Shell.Library.ViewedEntry is not null, "the paused job to open");
                Assert.Equal(paused.Id.ToString(), rig.Shell.Library.ViewedEntry!.Identifier);
            }
            finally
            {
                Loc.Load("en");
                Lumi.Mobile.Localization.ChatSessionStrings.Load("en");
            }

            async Task<RemoteWorkspace> ListAsync(string? known) => (await rig.Client.GetWorkspaceAsync(
                chat.Id, RemoteChatDetails.WorkspacePart, null, known, CancellationToken.None))!.Workspace!;
        }, seed: data =>
        {
            data.Projects.Add(project);
            data.Chats.AddRange([chat, other]);
            data.Skills.Add(new Skill { Name = "Word", Description = "Writes documents", Content = "Ask for a title first." });
            data.BackgroundJobs.Add(new BackgroundJob
            {
                ChatId = chat.Id, Name = "Nightly check", Description = "Looks for news", ScheduleType = BackgroundJobScheduleTypes.Daily,
                DailyTime = "09:00", NextRunAt = DateTimeOffset.Now.AddHours(18), LastRunStatus = "Completed"
            });
            data.BackgroundJobs.Add(paused);
        }, chatStore: store);

        ChatMessage Step(string id, string tool, object arguments) => new()
        {
            Role = "tool", ToolCallId = id, ToolName = tool, Content = JsonSerializer.Serialize(arguments), ToolStatus = "Completed",
            Timestamp = at, ToolStartedAt = at, ToolDurationMs = 1500
        };

        static object?[] Lists(RemoteWorkspace workspace) =>
        [
            workspace.Plan, workspace.Agents, workspace.Jobs, workspace.Git, workspace.Files, workspace.Edits, workspace.Skills,
            workspace.Links, workspace.Sources, workspace.Messages, workspace.Activity
        ];

        static List<string> Read(WorkspaceOverviewViewModel overview) =>
        [
            $"{overview.PlanTitle} | {overview.PlanProgressLabel} | {string.Join(", ", overview.PlanSteps.Select(step => step.Text))}",
            .. overview.Categories.Where(chip => chip.IsAvailable).Select(chip => $"{chip.Category} | {chip.CountLabel} | {chip.IsLive}"),
            overview.AgentsSummary ?? "",
            .. overview.Agents.All.Select(run =>
                $"{run.Initial}{run.AccentIndex} | {run.DisplayName} | {run.Title} | {run.ModelDisplayName} | {run.Status} {run.StatusText} | {run.DurationMs}"),
            .. overview.Jobs.All.Select(job => $"{job.Name} | {job.Description} | {job.MetaText} | {job.IsRunning} {job.IsFailed} {job.IsActiveTile}"),
            $"{overview.Git!.BranchLabel} | {overview.Git.TotalFilesLabel} | {overview.Git.TotalAddedLabel} {overview.Git.TotalRemovedLabel} | {overview.Git.KindBreakdownLabel}",
            .. overview.GitFiles.All.Select(file => $"{file.RelativePath} | {file.KindIcon} | {file.AddedCell} {file.RemovedCell}"),
            .. overview.Files.All.Select(file => $"{file.FileName} | {file.FileSize} | {file.IsEdited}"),
            .. overview.Edits.All.Select(edit => $"{edit.FileName} | {edit.ActionLabel} {edit.IsCreate} | {edit.StatsAdded} {(edit.HasRemovals ? edit.StatsRemoved : "")}"),
            .. overview.Skills.All.Select(skill => $"{skill.Name} | {skill.Description}"),
            .. overview.Links.All.Concat(overview.Sources.All).Select(source => $"{source.Title} | {source.Domain} | {source.Url} | {source.InitialLetter}"),
            .. overview.Messages.All.Select(message => $"{message.NumberLabel} | {message.Preview} | {message.MetaText} | {message.CanJump}"),
            .. overview.Activity.All.Select(step => $"{step.Kind} | {step.Title} | {step.Subtitle} | {step.CanJump}")
        ];
    }

    [Fact]
    public Task AWorkspaceNeverShowsAnotherCheckoutWhenTheWorktreeIsGone() => RunAsync(async rig =>
    {
        using var repo = new RemoteGitChangesTests.Repository();
        await repo.Git("init");
        File.WriteAllText(repo.File("only-in-main.txt"), "local\n");
        var project = new Project { Name = "Work", WorkingDirectory = repo.Path };
        var chat = new Chat { Title = "Linked", ProjectId = project.Id, WorktreePath = repo.File("gone") };
        rig.DataStore.Data.Projects.Add(project);
        rig.DataStore.Data.Chats.Add(chat);
        await PairAsync(rig);
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        await WaitAsync(() => rig.Main.ChatVM.Workspace.HasGit, "the PC's local checkout to be listed");

        var details = await rig.Client.GetWorkspaceAsync(chat.Id, RemoteChatDetails.WorkspacePart, null, null, CancellationToken.None);
        Assert.True(details?.Workspace?.Git is { IsRepository: false, Root: null, Files.Count: 0 });
    });

    [Fact]
    public Task AWorkspaceOpensTheDiffOfAUnicodePath() => RunAsync(async rig =>
    {
        using var repo = new RemoteGitChangesTests.Repository();
        await repo.Git("init");
        await repo.Git("config", "core.quotepath", "true");
        const string name = "新 file.txt";
        File.WriteAllText(repo.File(name), "staged\n");
        await repo.Git("add", name);
        File.AppendAllText(repo.File(name), "new contents\n");
        var project = new Project { Name = "Work", WorkingDirectory = repo.Path };
        var chat = new Chat { Title = "Changes", ProjectId = project.Id };
        rig.DataStore.Data.Projects.Add(project);
        rig.DataStore.Data.Chats.Add(chat);
        await PairAsync(rig);
        var phone = rig.Shell.Chat;
        rig.Shell.OpenLinkedChat(chat.Id);
        await WaitAsync(() => phone.ChatId == chat.Id && phone.CanOpenWorkspace, "the chat");
        phone.ToggleWorkspaceCommand.Execute(null);
        await WaitAsync(() => phone.Workspace?.Overview.HasGit == true, "the changes");
        var overview = phone.Workspace!.Overview;
        var file = Assert.Single(overview.GitFiles.All);
        Assert.Equal(name, file.RelativePath);
        Assert.Equal(2, file.LinesAdded);
        overview.OpenGitCommand.Execute(file);
        await WaitAsync(() => phone.GitReview?.HasDiff == true, "the selected file's diff");
        Assert.Contains("+new contents", phone.GitReview!.DiffText);
        phone.GitReview.BackCommand.Execute(null);
        await repo.Git("add", name);
        await repo.Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "clean");
        await phone.GitReview.RefreshAsync();
        Assert.True(phone.GitReview.ShowsNothing);
        phone.GitReview.BackCommand.Execute(null);
        Assert.Null(phone.GitReview);
        Assert.Same(overview, phone.Workspace?.Overview);
        Assert.False(overview.HasGit);
    });

    [Fact]
    public Task AWorkspaceWithLongLinksStillLoadsAndKeepsWholeDestinations() => RunAsync(async rig =>
    {
        var query = new string('x', 2048);
        var sources = Enumerable.Range(1, RemoteProtocol.WorkspaceRowLimit).Select(i => new SearchSource
            { Title = $"Document {i}", Url = $"https://example.com/{i}?q={query}" }).ToList();
        var chat = new Chat { Title = "Research" };
        chat.Messages.Add(new() { Role = "user", Content = "Find the documents." });
        chat.Messages.Add(new()
        {
            Role = "assistant", Content = string.Join("\n\n", sources.Select(source => $"[{source.Title}]({source.Url})")),
            Sources = sources
        });
        rig.DataStore.Data.Chats.Add(chat);
        await PairAsync(rig);
        var listed = await Read(null);
        Assert.InRange(listed.RowLimit, 1, sources.Count - 1);
        Assert.Equal(listed.RowLimit + 1, listed.Links!.Count);
        Assert.Equal(listed.RowLimit + 1, listed.Sources!.Count);
        Assert.All(listed.Links!.Concat(listed.Sources!), source => Assert.EndsWith(query, source.Url));
        Assert.Single(listed.Messages!);
        var again = await Read(listed.Version);
        Assert.Null(again.Links);
        Assert.Null(again.Sources);

        async Task<RemoteWorkspace> Read(string? known)
        {
            var details = await rig.Client.GetWorkspaceAsync(chat.Id, RemoteChatDetails.WorkspacePart, null, known, CancellationToken.None);
            Assert.NotNull(details);
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(details, RemoteJsonContext.Default.RemoteChatDetails).Length <= RemoteProtocol.MaxChatDetailsJsonBytes);
            return Assert.IsType<RemoteWorkspace>(details.Workspace);
        }
    });

    /// <summary>
    /// A device doesn't wait for what takes the PC long to read, such as the older part of a long chat no window shows. The PC
    /// reads on after it answered, and has it for the next time.
    /// </summary>
    [Fact]
    public async Task WhatTakesLongToReadIsThereTheNextTimeAWorkspaceIsAskedFor()
    {
        using var store = new ChatStore(Path.Combine(TestProfile.Root, $"remote-workspace-{Guid.NewGuid():N}.db"));
        var chat = new Chat { Title = "Long" };
        foreach (var question in new[] { "First", "Second", "Third" })
            chat.Messages.AddRange([new() { Role = "user", Content = question }, new() { Role = "assistant", Content = "Done." }]);
        await RunAsync(async rig =>
        {
            await rig.DataStore.SaveChatAsync(chat);
            Assert.True(rig.DataStore.TryReleaseChatMessages(chat));
            await PairAsync(rig);
            // It was open before, and let go of its older part since.
            var surface = await rig.Main.AcquireChatSurfaceAsync(chat);
            await WaitAsync(() => surface.Workspace.Messages.TotalCount == 3, "all of the chat");
            surface.ReleaseIdleHistory();
            rig.Main.ReleaseChatSurface(surface);

            var storage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = store.Writer.Enqueue(chat.Id, (_, _) => storage.Task.Wait());
            var answer = await rig.Client.GetWorkspaceAsync(chat.Id, RemoteChatDetails.WorkspacePart, null, null, CancellationToken.None);
            Assert.True(answer?.Workspace is { IsLive: true, Messages.Count: 1 });
            storage.SetResult();
            await held;
            await WaitAsync(() => surface.Workspace.Messages.TotalCount == 3, "its older part");
        }, seed: data => data.Chats.Add(chat), chatStore: store);
    }

    /// <summary>
    /// The reverse direction: configuration changed on the PC must show up on the phone. Without the
    /// hub subscriptions added for this, the phone's pickers kept whatever they were showing when the
    /// chat was opened and quietly disagreed with the machine actually running the turn.
    /// </summary>
    [Fact]
    public Task ConfigurationChangedOnTheDesktopReachesThePhone() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Watched"),
            "the chat list to arrive");

        var chat = rig.DataStore.Data.Chats.First(c => c.Title == "Watched");
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        rig.Shell.ChatList.OpenChatCommand.Execute(
            rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).First(c => c.Title == "Watched"));
        await WaitAsync(() => rig.Shell.Chat.ChatId == chat.Id, "the chat to open on the phone");

        // Drive the desktop the way its own composer does. The name must be a real agent: the
        // desktop reconciles an unknown one straight back to null, so a made-up value would prove
        // nothing about the push.
        rig.Main.ChatVM.SelectAgentByName("Navigator");
        await WaitAsync(() => rig.Shell.Chat.AgentName == "Navigator",
            "the agent picked on the PC to reach the phone");

        // Settle before the next step. The agent change leaves a status frame in flight, and that
        // frame also carries the rest of the configuration — so without this the assertion below
        // could be satisfied by the agent's frame rather than by its own trigger.
        var statusFrames = 0;
        rig.Client.FrameReceived += frame =>
        {
            if (frame.Event == RemoteProtocol.Events.ChatStatus)
                Interlocked.Increment(ref statusFrames);
        };
        await SettleAsync(() => Volatile.Read(ref statusFrames));

        // Reasoning effort is the strict case: picking it on the desktop changes no message, no
        // chat metadata and no transcript, so the only thing that can carry it to the phone is the
        // hub watching this property. Agent, project and skill changes all happen to rebuild the
        // transcript as well, which would mask a missing subscription.
        rig.Main.ChatVM.SelectedQuality = "Thorough";
        await WaitAsync(() => rig.Shell.Chat.Quality == "Thorough",
            "the reasoning effort picked on the PC to reach the phone");

        // Back the chip with a real selection, otherwise a pending capability refresh prunes it.
        // Arrange the IDs without save notifications so the chip's CollectionChanged remains the trigger.
        var skill = rig.DataStore.Data.Skills.Single(skill => skill.Name == "Desk skill");
        rig.Main.ChatVM.ActiveSkillIds.Add(skill.Id);
        chat.ActiveSkillIds.Add(skill.Id);
        rig.Main.ChatVM.ActiveSkillChips.Add(new StrataTheme.Controls.StrataComposerChip(skill.Name));
        await WaitAsync(() => rig.Shell.Chat.SkillChips.Any(c => c.Name == "Desk skill"),
            "the skill attached on the PC to reach the phone");
    },
    seed: data =>
    {
        data.Chats.Add(new Chat { Id = Guid.NewGuid(), Title = "Watched", UpdatedAt = DateTimeOffset.Now });
        data.Agents.Add(new LumiAgent { Id = Guid.NewGuid(), Name = "Navigator", IconGlyph = "🧭" });
        data.Skills.Add(new Skill { Name = "Desk skill", Content = "A real desktop skill for configuration propagation." });
    });

    /// <summary>
    /// A phone opens on an empty surface, so the user reaches the model / agent pickers before any
    /// chat exists. Those choices used to be dropped on the floor — <c>configure_chat</c> needs a
    /// chatId, and there wasn't one — which made every picker dead on a new chat. They must now be
    /// held and replayed the moment the first message brings a chat into being.
    /// </summary>
    [Fact]
    public Task ConfiguringAnEmptySurfaceAppliesOnceTheChatExists() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        await WaitAsync(() => rig.Shell.Chat.AvailableAgents.Any(a => a.Name == "Scout"),
            "the agent catalog to reach the phone");

        // Nothing is open: this is the launch surface.
        Assert.False(rig.Shell.Chat.HasChat);

        rig.Shell.Chat.Model = "claude-opus-5";
        rig.Shell.Chat.AgentName = "Scout";
        Assert.True(rig.Shell.Chat.HasPendingConfiguration);

        // Sending with no chat open makes the desktop create one.
        rig.Shell.Chat.PromptText = "hello";
        await rig.Shell.Chat.SendCommand.ExecuteAsync(null);
        Assert.True(string.IsNullOrWhiteSpace(rig.Shell.Chat.ErrorText), rig.Shell.Chat.ErrorText);

        await WaitAsync(() => rig.Main.ChatVM.CurrentChat is not null, "the desktop to create a chat");
        await WaitAsync(() => rig.Shell.Chat.ChatId != Guid.Empty, "the phone to adopt the new chat");

        // The staged choices must land on the chat that was just created.
        await WaitAsync(() => rig.Main.ChatVM.SelectedModel == "claude-opus-5",
            "the model staged before the chat existed to be applied");
        await WaitAsync(() => rig.Main.ChatVM.SelectedAgentName == "Scout",
            "the agent staged before the chat existed to be applied");
        Assert.False(rig.Shell.Chat.HasPendingConfiguration);
    },
    seed: data => data.Agents.Add(new LumiAgent { Id = Guid.NewGuid(), Name = "Scout", IconGlyph = "🛰" }));

    /// <summary>
    /// announce_file is how Lumi hands over a produced file. It used to fall through into the
    /// generic tool group, which buried the deliverable inside a collapsed JSON card — on a phone
    /// that meant a file the user asked for simply never appeared.
    /// </summary>
    [Fact]
    public Task AnnouncedFilesArriveAsAFileChipNotACollapsedToolCard() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Delivered"),
            "the chat list to arrive");

        rig.Shell.ChatList.OpenChatCommand.Execute(
            rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).First(c => c.Title == "Delivered"));
        await WaitAsync(() => rig.Shell.Chat.Turns.Count > 0, "the transcript to arrive");

        var file = Assert.IsType<FileItemViewModel>(
            rig.Shell.Chat.Turns.SelectMany(t => t.Items).SingleOrDefault(i => i is FileItemViewModel));

        Assert.Equal("report.docx", Assert.Single(file.Files).FileName);
        Assert.NotNull(Assert.Single(file.Files).File.MessageId);
    },
    seed: data =>
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Delivered", UpdatedAt = DateTimeOffset.Now };
        chat.Messages.Add(new ChatMessage { Id = Guid.NewGuid(), Role = "user", Content = "make me a report" });
        chat.Messages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            Role = "tool",
            ToolName = "announce_file",
            Content = """{"filePath":"C:\\Users\\adirh\\Documents\\report.docx"}"""
        });
        chat.MessageCount = chat.Messages.Count;
        data.Chats.Add(chat);
    });

    [Fact]
    public Task WorkRoundTripsThroughTheRealServerForThisPhoneAndAnOlderOne() =>
        RunAsync(
            async rig =>
            {
                await PairAsync(rig);
                var chat = Assert.Single(rig.DataStore.Data.Chats);

                // This phone gets the desktop's cards, and reads what they hold as they open.
                var current = Assert.Single(Assert.IsType<RemoteTranscript>(
                    await rig.Client.GetTranscriptAsync(chat.Id, CancellationToken.None)).Turns);
                var fold = Assert.Single(Assert.Single(current.Items, item => item.Cards is not null).Cards!);
                Assert.Equal(RemoteProtocol.WorkCardKinds.Fold, fold.Kind);
                var row = Assert.Single((await rig.Client.GetActivityDetailsAsync(chat.Id, fold.Id, null, CancellationToken.None))!.Rows!, item => item.Cards is not null);
                Assert.Equal("Auth.cs", Assert.Single(current.FileChanges!).FileName);
                Assert.Equal([RemoteProtocol.WorkCardKinds.Reasoning, RemoteProtocol.WorkCardKinds.Group], row.Cards!.Select(card => card.Kind));
                var thought = await rig.Client.GetActivityDetailsAsync(chat.Id, row.Cards![0].Id, null, CancellationToken.None);
                Assert.Equal("private reasoning", thought!.Text);
                var held = await rig.Client.GetActivityDetailsAsync(chat.Id, row.Cards[1].Id, null, CancellationToken.None);
                Assert.Equal([TranscriptIcons.Search, TranscriptIcons.Edit], held!.Steps!.Select(step => step.Icon));
                Assert.Contains("mobile transcript UX", held.Steps![0].Parameters);
                var whole = await rig.Client.GetActivityDetailsAsync(chat.Id, row.Cards[1].Id, held.Steps[0].Id, CancellationToken.None);
                Assert.Equal(held.Steps[0].Id, Assert.Single(whole!.Steps!).Id);
                // What an edit did is read as its diff opens, from the step or from the files the turn changed.
                Assert.Equal((null, "Auth.cs"), (held.Steps[0].EditedFile, held.Steps[1].EditedFile));
                var edit = await rig.Client.GetFileDiffAsync(chat.Id, row.Cards[1].Id, held.Steps[1].Id, 0, CancellationToken.None);
                var changed = await rig.Client.GetFileDiffAsync(chat.Id, current.FileChangesId!, null, 0, CancellationToken.None);
                Assert.StartsWith("@@ \n-", edit!.UnifiedDiff);
                Assert.Equal((edit.Path, edit.UnifiedDiff), (changed!.Path, changed.UnifiedDiff));
                Assert.Null(await rig.Client.GetFileDiffAsync(chat.Id, current.FileChangesId!, null, 1, CancellationToken.None));
                Assert.Null(await rig.Client.GetFileDiffAsync(chat.Id, row.Cards[1].Id, held.Steps[0].Id, 0, CancellationToken.None));
                Assert.Null(await rig.Client.GetActivityDetailsAsync(chat.Id, Guid.NewGuid().ToString("N"), null, CancellationToken.None));
                // Asked for by its own id, a card is as it stands among its rows.
                var itself = await rig.Client.GetActivityDetailsAsync(chat.Id, row.Cards[1].Id, row.Cards[1].Id, CancellationToken.None);
                Assert.Equivalent(row.Cards[1], Assert.Single(Assert.Single(itself!.Rows!).Cards!), strict: true);

                // What the phone holds already stays there when the chat is read again.
                Task<RemoteTranscript?> Read(RemoteTranscript? held) => rig.Client.GetTranscriptAsync(chat.Id, null, 40,
                    knownVersion: held is null ? null : "an-older-one", CancellationToken.None, scoped: true, held: held);
                var first = await Read(null);
                Assert.Same(first!.Turns[0], (await Read(first))!.Turns[0]);

                // An older phone asks as it always did, and gets what it always got.
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceTokenHeader, rig.Client.Token);
                async Task<string> Older(string query) => await http.GetStringAsync($"{rig.BaseUrl}{query}");
                var json = await Older($"{RemoteProtocol.Routes.Transcript}?chatId={chat.Id}&limit=40&mode=compact");
                foreach (var added in new[] { "\"cards\"", "\"hasWorkCards\"", "\"sameAs\"", "\"itemsHeld\"", "\"fileChangesId\"" })
                    Assert.DoesNotContain(added, json, StringComparison.Ordinal);
                var transcript = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteTranscript)!;
                var items = Assert.Single(transcript.Turns).Items;
                var activity = Assert.Single(
                    items,
                    item => item.Kind == RemoteProtocol.ItemKinds.Activity);

                Assert.DoesNotContain(
                    items,
                    item => item.Kind is RemoteProtocol.ItemKinds.ToolGroup
                        or RemoteProtocol.ItemKinds.Terminal
                        or RemoteProtocol.ItemKinds.Reasoning);
                Assert.Equal(2, activity.ActionCount);
                Assert.Single(activity.FileChanges!);

                async Task<RemoteActivityDetails> OlderDetails(string query = "") => JsonSerializer.Deserialize(
                    await Older($"{RemoteProtocol.Routes.Activity}?chatId={chat.Id}&activityId={activity.ActivityId}{query}"),
                    RemoteJsonContext.Default.RemoteActivityDetails)!;
                var details = await OlderDetails();
                Assert.Null(details.Steps);
                Assert.Equal(["web_search", "edit"], details.Tools.Select(tool => tool.Name));
                Assert.Equal(["research", "work"], details.Tools.Select(tool => tool.Category));
                Assert.Single(details.FileChanges);

                var summary = await OlderDetails("&summary=true");
                Assert.True(summary.TechnicalDetailsDeferred);
                Assert.Equal(details.Tools.Select(tool => tool.Id), summary.Tools.Select(tool => tool.Id));
                Assert.All(summary.Tools, tool =>
                {
                    Assert.Null(tool.Input);
                    Assert.Null(tool.Output);
                });
                Assert.Contains(details.Tools, tool => tool.Output == "sources");
            },
            seed: data =>
            {
                var chat = new Chat { Title = "Compact activity" };
                chat.Messages.Add(new ChatMessage { Role = "user", Content = "Improve it" });
                chat.Messages.Add(new ChatMessage
                {
                    Role = "reasoning",
                    Content = "private reasoning"
                });
                chat.Messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolName = "web_search",
                    ToolStatus = "Completed",
                    Content = """{"query":"mobile transcript UX"}""",
                    ToolOutput = "sources"
                });
                chat.Messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolName = "edit",
                    ToolStatus = "Completed",
                    Content = """{"filePath":"src/Auth.cs","oldString":"old","newString":"new"}"""
                });
                chat.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = "Done"
                });
                chat.MessageCount = chat.Messages.Count;
                data.Chats.Add(chat);
            });

    /// <summary>
    /// Lumi 1.3 and earlier put a refresh back together by naming its rows from what they know of them, and read the whole
    /// window again when the PC's names differ. So their rows never say more than those apps know, whatever a row learns.
    /// </summary>
    [Fact]
    public async Task AnOlderPhonesRowsSayOnlyWhatItKnows()
    {
        var file = Path.Combine(Path.GetTempPath(), $"lumi-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(file, new string('x', 2048));
        try
        {
            await RunAsync(async rig =>
            {
                await PairAsync(rig);
                var chat = Assert.Single(rig.DataStore.Data.Chats);
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceTokenHeader, rig.Client.Token);
                Task<string> Older(string query = "") =>
                    http.GetStringAsync($"{rig.BaseUrl}{RemoteProtocol.Routes.Transcript}?chatId={chat.Id}&limit=40&mode=compact{query}");

                // As Lumi 1.2 declares them.
                HashSet<string> row = [.. ("id kind text author requestId timestamp steerState canSendNow isStreaming isProgress label icon status "
                    + "durationMs model activityId actionCount detailVersion fileChangeCount tools fileChanges attachments runOptions sources "
                    + "sourceDetailsVersion inlineImages inlineImagesOnDemand interactionStates interactionLanguage question inputRequest "
                    + "interactionReceipt linkedChatId messageId reaction isEdited isSeen quoteAuthor quoteText comments hasOnlyComments "
                    + "jobRunStatus jobRunChecking").Split(' ')];
                HashSet<string> attachment = [.. "path fileName extension messageId attachmentIndex".Split(' ')];
                var json = await Older();
                using (var document = JsonDocument.Parse(json))
                {
                    var rows = document.RootElement.GetProperty("turns").EnumerateArray()
                        .SelectMany(static turn => turn.GetProperty("items").EnumerateArray()).ToList();
                    Assert.All(rows.SelectMany(static item => item.EnumerateObject()), property => Assert.Contains(property.Name, row));
                    var files = rows.Where(static item => item.TryGetProperty("attachments", out _))
                        .SelectMany(static item => item.GetProperty("attachments").EnumerateArray()).ToList();
                    Assert.NotEmpty(files);
                    Assert.All(files.SelectMany(static item => item.EnumerateObject()), property => Assert.Contains(property.Name, attachment));
                }

                // This phone gets all of it.
                var here = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(chat.Id, CancellationToken.None))
                    .Turns.SelectMany(static turn => turn.Items).ToList();
                Assert.Contains(here, static item => item is { Skills: not null, ReferencedChats: not null } && item.Attachments![0].SizeText == "2.0 KB");
                Assert.Contains(here, static item => item.QuoteMessageId is not null);
                Assert.Contains(here, static item => item.JobRunCount == 2);
                Assert.Contains(here, static item => item.CanRetry);
            }, seed: data =>
            {
                var chat = new Chat { Title = "Everything a row says" };
                var answer = new ChatMessage { Role = "assistant", Content = "They match." };
                var job = new BackgroundJob { Name = "Watch", Prompt = "Check it." };
                IEnumerable<ChatMessage> Quiet(string status) =>
                [
                    new()
                    {
                        Role = "user", Author = "Lumi Job - Watch",
                        Content = ChatViewModel.BuildBackgroundJobPrompt(job, BackgroundJobService.ScheduledRunContextPrefix + "now."),
                        JobRun = new JobRunRecord { JobId = job.Id, Outcome = JobRunOutcomes.Quiet, Status = status, CheckedAt = DateTimeOffset.Now }
                    },
                    new() { Role = "assistant", Content = status }
                ];
                chat.Messages.AddRange(
                [
                    new()
                    {
                        Role = "user", Content = "Compare these.", Attachments = [file],
                        ActiveSkills = [new() { Name = "Web Researcher", Description = "Searches" }],
                        ReferencedChats = [new() { ChatId = Guid.NewGuid(), Title = "Last week's plan" }]
                    },
                    answer,
                    .. Quiet("Pending, 0 of 2."),
                    .. Quiet("Pending, 1 of 2."),
                    new()
                    {
                        Role = "user", Content = "And this?",
                        ReplyTo = new() { MessageId = answer.Id, Quote = "They match.", Author = "Lumi" }
                    },
                    new() { Role = "error", Content = "The connection was lost." }
                ]);
                chat.MessageCount = chat.Messages.Count;
                data.Chats.Add(chat);
            });
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// What a command prints and a thought says costs a phone nothing while they are closed. Opened, they are streamed,
    /// so watching Lumi work asks for nothing either.
    /// </summary>
    [Fact]
    public Task WhatGrowsWhileLumiWorksIsStreamedToWhatThePhoneHasOpen() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        GetPrivateField<Dictionary<Guid, ChatRuntimeState>>(rig.Main.ChatVM, "_runtimeStates")[chat.Id] =
            new ChatRuntimeState { Chat = chat, IsBusy = true, TurnInProgress = true };
        rig.Main.ChatVM.IsBusy = true;
        var command = Add(new ChatMessage
        {
            Role = "tool", ToolName = "powershell", ToolCallId = "run", ToolStatus = "InProgress", Content = """{"command":"dotnet test"}"""
        });
        var thought = Add(new ChatMessage { Role = "reasoning", Content = "**Waiting for the tests**\n\n", IsStreaming = true });

        rig.Shell.ChatList.OpenChatCommand.Execute(rig.Shell.ChatList.FindChat(chat.Id));
        await WaitAsync(() => Cards<ReasoningCardViewModel>().Any(card => card.IsActive), "the work to arrive");
        var console = Assert.IsType<TerminalStepViewModel>(Assert.Single(Cards<WorkGroupViewModel>()).SingleTool);
        await WaitAsync(() => rig.Server.EventHub?.HasChatSubscriber(chat.Id) == true, "the phone's subscription");
        // Its first words make a command something to open, and a thought's first line names it. Each is worth a refresh.
        Print("line 0");
        Say("Word 0. ");
        var asked = await SettleAsync(Asked);
        for (var line = 1; line <= 20; line++)
        {
            Print(command.Message.ToolOutput + $"\nline {line}");
            Say($"Word {line}. ");
            await Task.Delay(10);
        }
        await Task.Delay(600);
        Assert.Equal((asked, 0), (Asked(), Streamed()));

        console.IsExpanded = true;
        var open = Assert.Single(Cards<ReasoningCardViewModel>());
        open.IsExpanded = true;
        await WaitAsync(() => console.Output.EndsWith("line 20", StringComparison.Ordinal) && open.Content.EndsWith("Word 20. ", StringComparison.Ordinal),
            "what they said until now");
        // The first words tell that the PC has heard what is open.
        Print(command.Message.ToolOutput + "\nline 21");
        Say("Word 21. ");
        await WaitAsync(() => console.Output.EndsWith("line 21", StringComparison.Ordinal) && open.Content.EndsWith("Word 21. ", StringComparison.Ordinal),
            "the words that follow");
        asked = Asked();
        for (var line = 22; line <= 40; line++)
        {
            Print(command.Message.ToolOutput + $"\nline {line}");
            Say($"Word {line}. ");
            await Task.Delay(10);
        }
        await WaitAsync(() => console.Output == command.Message.ToolOutput && open.Content == thought.Content, "all of it");
        Assert.Equal(asked, Asked());
        Assert.InRange(Streamed(), 2, 80);

        // Closed they miss what is said. Opened again they have it, without the phone asking for them.
        console.IsExpanded = open.IsExpanded = false;
        await Task.Delay(400);
        Print(command.Message.ToolOutput + "\nmissed");
        Say("Missed. ");
        console.IsExpanded = open.IsExpanded = true;
        await WaitAsync(() => console.Output.EndsWith("missed", StringComparison.Ordinal) && open.Content.EndsWith("Missed. ", StringComparison.Ordinal),
            "what they said while closed");
        Assert.Equal(asked, Asked());

        // A long run costs about what it prints. Its console shows the end of it, however far that moved.
        var printed = 0;
        var streamed = StreamedBytes();
        for (var line = 0; line < 400; line++)
        {
            var text = $"\n  Passed Lumi.Tests.WindowTests.Case{line:000} opens the window in {line * 7 % 90} ms";
            printed += text.Length;
            var all = command.Message.ToolOutput + text;
            // The PC itself keeps the latest 16 KB of what a command says live.
            Print(all.Length > LiveShellOutput.MaxLength ? all[^LiveShellOutput.MaxLength..] : all);
            await Task.Delay(5);
        }

        await WaitAsync(() => console.Output.EndsWith("Case399 opens the window in 3 ms", StringComparison.Ordinal), "the end of a long run");
        Assert.EndsWith(console.Output, command.Message.ToolOutput, StringComparison.Ordinal);
        Assert.InRange(console.Output.Length, RemoteProtocol.WorkConsoleTextLimit, 2 * RemoteProtocol.WorkConsoleTextLimit);
        Assert.InRange(StreamedBytes() - streamed, printed, 3 * printed);
        Assert.Equal(asked, Asked());

        IEnumerable<T> Cards<T>() where T : WorkCardViewModel => rig.Shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<T>();
        int Asked() => rig.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Transcript) + rig.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Activity);
        int Streamed() => rig.Client.Stats.Snapshot().Frames.GetValueOrDefault(RemoteProtocol.Events.StreamDelta).Count;
        long StreamedBytes() => rig.Client.Stats.Snapshot().Frames.GetValueOrDefault(RemoteProtocol.Events.StreamDelta).Bytes;
        void Print(string output) => typeof(ChatViewModel).GetMethod("ApplyTerminalOutputAndNotify", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(rig.Main.ChatVM, [chat, "run", output, true]);

        void Say(string words)
        {
            thought.Message.Content += words;
            thought.NotifyContentChanged();
        }

        ChatMessageViewModel Add(ChatMessage message)
        {
            chat.Messages.Add(message);
            var row = new ChatMessageViewModel(message);
            rig.Main.ChatVM.Messages.Add(row);
            return row;
        }
    },
    seed: data =>
    {
        var chat = new Chat { Title = "At work", UpdatedAt = DateTimeOffset.Now };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Run the tests" });
        chat.MessageCount = 1;
        data.Chats.Add(chat);
    });

    /// <summary>
    /// Agents take several steps a second and write on in between, and none of it shows on a phone. It asks for nothing until
    /// a row it does show changes: an agent's own line, a file one announces, a question one asks, an agent that is done.
    /// </summary>
    [Fact]
    public async Task WhatAgentsDoReachesAPhoneOnceItShows()
    {
        using var store = new ChatStore(Path.Combine(TestProfile.Root, $"remote-agents-{Guid.NewGuid():N}.db"));
        await RunAsync(async rig =>
        {
            var chat = Assert.Single(rig.DataStore.Data.Chats);
            await rig.DataStore.SaveChatAsync(chat);
            await PairAsync(rig);
            await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
            Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
            GetPrivateField<Dictionary<Guid, ChatRuntimeState>>(rig.Main.ChatVM, "_runtimeStates")[chat.Id] =
                new ChatRuntimeState { Chat = chat, IsBusy = true, TurnInProgress = true };
            rig.Main.ChatVM.IsBusy = true;
            var agents = Enumerable.Range(0, 2).Select(index => Add(new ChatMessage
            {
                Role = "tool", ToolName = "task", ToolCallId = $"agent{index}", ToolStatus = "InProgress", Content = Run(index, "")
            })).ToList();
            rig.Shell.ChatList.OpenChatCommand.Execute(rig.Shell.ChatList.FindChat(chat.Id));
            await WaitAsync(() => Lines().Count == 2, "the agents");
            await WaitAsync(() => rig.Server.EventHub?.HasChatSubscriber(chat.Id) == true, "the phone's subscription");
            // The first step leads to a look at what shows.
            Step(0);
            await rig.DataStore.SaveChatAsync(chat);
            var asked = await SettleAsync(Asked);

            for (var step = 1; step < 20; step++)
            {
                var row = Step(step);
                agents[step % 2].Message.Content = Run(step % 2, new string('w', step * 40));
                agents[step % 2].NotifyContentChanged();
                await Task.Delay(20);
                row.Message.ToolOutput = "using System;";
                row.Message.ToolStatus = "Completed";
                row.NotifyToolStatusChanged();
                // What an agent's command printed is saved as it ends.
                await rig.DataStore.SaveChatAsync(chat);
                await Task.Delay(20);
            }
            await Task.Delay(400);
            Assert.Equal(asked, Asked());

            Add(new ChatMessage { Role = "tool", ToolName = "report_intent", ToolCallId = "intent", ParentToolCallId = "agent1", ToolStatus = "Completed", Content = """{"intent":"Reading the parser"}""" });
            await WaitAsync(() => Lines()[1].Title == "Reading the parser", "what an agent is at");
            var file = Path.Combine(TestProfile.Root, $"races-{Guid.NewGuid():N}.md");
            await File.WriteAllTextAsync(file, "# Races");
            try
            {
                Add(new ChatMessage
                {
                    Role = "tool", ToolName = "announce_file", ToolCallId = "file", ParentToolCallId = "agent0", ToolStatus = "Completed",
                    Content = JsonSerializer.Serialize(new { filePath = file })
                });
                await WaitAsync(() => rig.Shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<FileItemViewModel>().Any(), "its file");
            }
            finally { File.Delete(file); }
            var question = Add(new ChatMessage
            {
                Role = "tool", ToolName = "ask_question", ToolCallId = "question", ParentToolCallId = "agent0", ToolStatus = "InProgress",
                QuestionId = "which", QuestionText = "Which parser?", QuestionOptions = """["Old","New"]"""
            });
            await WaitAsync(() => Asks() is { IsPending: true }, "what it asks");
            // Answered on the PC.
            question.Message.ToolOutput = "User answered: New";
            question.Message.ToolStatus = "Completed";
            question.NotifyToolStatusChanged();
            await WaitAsync(() => Asks() is { IsAnswered: true }, "the answer");
            agents[0].Message.ToolStatus = "Completed";
            agents[0].NotifyToolStatusChanged();
            await WaitAsync(() => Lines()[0].Status == StrataAiToolCallStatus.Completed, "the agent to be done");
            Assert.InRange(Asked() - asked, 5, 12);

            int Asked() => rig.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Transcript);
            QuestionItemViewModel? Asks() => rig.Shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<QuestionItemViewModel>().SingleOrDefault();
            List<AgentRunViewModel> Lines() =>
                rig.Shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<AgentGroupViewModel>().SelectMany(group => group.Subagents).ToList();
            static string Run(int index, string words) => JsonSerializer.Serialize(new
            {
                description = $"Look for races {index}", agentName = "explore", prompt = "List them all.", transcript = words
            });
            ChatMessageViewModel Step(int step) => Add(new ChatMessage
            {
                Role = "tool", ToolName = "view", ToolCallId = $"step{step}", ParentToolCallId = $"agent{step % 2}", ToolStatus = "InProgress",
                Content = $$"""{"path":"C:\\repo\\File{{step}}.cs"}"""
            });
            ChatMessageViewModel Add(ChatMessage message)
            {
                chat.Messages.Add(message);
                var row = new ChatMessageViewModel(message);
                rig.Main.ChatVM.Messages.Add(row);
                return row;
            }
        },
        seed: data => data.Chats.Add(new Chat
        {
            Title = "At work", UpdatedAt = DateTimeOffset.Now, Messages = [new ChatMessage { Role = "user", Content = "Look for races" }]
        }),
        chatStore: store);
    }

    /// <summary>Lumi's last words are the turn's answer once it is done. No message says so, only that Lumi is idle.</summary>
    [Fact]
    public Task TheLastWordsAreTheAnswerOnThePhoneOnceLumiIsDone() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        var runtime = new ChatRuntimeState { Chat = chat, IsBusy = true, TurnInProgress = true };
        GetPrivateField<Dictionary<Guid, ChatRuntimeState>>(rig.Main.ChatVM, "_runtimeStates")[chat.Id] = runtime;
        rig.Main.ChatVM.IsBusy = true;
        rig.Shell.ChatList.OpenChatCommand.Execute(rig.Shell.ChatList.FindChat(chat.Id));
        await WaitAsync(() => rig.Server.EventHub?.HasChatSubscriber(chat.Id) == true, "the phone's subscription");
        var words = new ChatMessage { Role = "assistant", Content = "It holds the app." };
        chat.Messages.Add(words);
        rig.Main.ChatVM.Messages.Add(new ChatMessageViewModel(words));
        await WaitAsync(() => Shown() is not null, "the words");
        await SettleAsync(() => rig.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Transcript));
        Assert.False(Shown()!.IsFinalAnswer);

        runtime.IsBusy = runtime.TurnInProgress = false;
        rig.Main.ChatVM.IsBusy = false;
        await WaitAsync(() => Shown()!.IsFinalAnswer, "them to be the answer");

        AssistantItemViewModel? Shown() => rig.Shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>().SingleOrDefault();
    },
    seed: data => data.Chats.Add(new Chat { Title = "At work", UpdatedAt = DateTimeOffset.Now, Messages = [new ChatMessage { Role = "user", Content = "What is in App.cs?" }] }));

    /// <summary>A phone hears of a change as it happens, so its save is no news. A change that made no other sound is.</summary>
    [Fact]
    public async Task ASaveReachesAPhoneOnlyWithWhatItWasNotTold()
    {
        using var store = new ChatStore(Path.Combine(TestProfile.Root, $"remote-saves-{Guid.NewGuid():N}.db"));
        await RunAsync(async rig =>
        {
            var chat = await OpenChatWithStoredHistoryAsync(rig);
            await PairAsync(rig);
            await WaitAsync(() => rig.Shell.ChatList.FindChat(chat.Id) is not null, "the chat to arrive");
            rig.Shell.ChatList.OpenChatCommand.Execute(rig.Shell.ChatList.FindChat(chat.Id));
            await WaitAsync(() => rig.Server.EventHub?.HasChatSubscriber(chat.Id) == true, "the phone's subscription");

            var answer = new ChatMessage { Role = "assistant", Content = "Done." };
            chat.Messages.Add(answer);
            rig.Main.ChatVM.Messages.Add(new ChatMessageViewModel(answer));
            await WaitAsync(() => Says("Done."), "the answer");
            var asked = await SettleAsync(Asked);
            await rig.DataStore.SaveChatAsync(chat);
            Assert.Equal(asked, await SettleAsync(Asked));

            answer.Content = "Done, and checked.";
            await rig.DataStore.SaveChatAsync(chat);
            await WaitAsync(() => Says("Done, and checked."), "what only the save told of");

            int Asked() => rig.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Transcript);
            bool Says(string words) => rig.Shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>().Any(item => item.Text == words);
        }, seed: SeedUnreadChat, chatStore: store);
    }

    /// <summary>The list opens in place, asking the PC for the excerpts once per version.</summary>
    [Fact]
    public Task AnAnswersSourcesComeWithItAndTheirExcerptsOnlyWhenAsked() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        await WaitAsync(() => rig.Shell.ChatList.FindChat(chat.Id) is not null, "the source chat to arrive");
        rig.Shell.ChatList.OpenChatCommand.Execute(rig.Shell.ChatList.FindChat(chat.Id));
        AssistantItemViewModel? FindAnswer() => rig.Shell.Chat.Turns
            .SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>().SingleOrDefault();
        await WaitAsync(() => FindAnswer()?.HasSources == true, "source metadata to arrive");
        var answer = FindAnswer()!;
        Assert.Equal(("The source", "https://example.test"), (Assert.Single(answer.Sources!.Sources).Title, answer.Sources.Sources[0].Url));

        Assert.Null(answer.Sources.Sources[0].Snippet);
        Assert.Equal(0, Reads());
        answer.Sources.IsExpanded = true;
        await WaitAsync(() => answer.Sources.Sources[0].Snippet == "The excerpt.", "the excerpt to arrive");
        answer.Sources.IsExpanded = false;
        answer.Sources.IsExpanded = true;
        Assert.Equal(1, Reads());

        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        var desktopAnswer = rig.Main.ChatVM.Messages.Single(message => message.Role == "assistant");
        desktopAnswer.Message.Sources[0].Snippet = "The revised excerpt.";
        desktopAnswer.Message.Content = "Here is the revised result.";
        desktopAnswer.NotifyContentChanged();
        await WaitAsync(() => FindAnswer()?.Sources is { IsExpanded: true } list && list.Sources[0].Snippet == "The revised excerpt.",
            "the open list to show the revised excerpt");
        Assert.Equal(2, Reads());

        int Reads() => rig.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Sources);
    }, seed: data =>
    {
        var chat = new Chat { Title = "Sources on demand" };
        chat.Messages.Add(new ChatMessage
        {
            Role = "assistant", Content = "Here is the result.",
            Sources = [new SearchSource { Title = "The source", Url = "https://example.test", Snippet = "The excerpt." }]
        });
        data.Chats.Add(chat);
    });

    [Fact]
    public Task CitationHeavyAnswersKeepTheirExcerptsWithinThePhonesWireBudget() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        var sources = await rig.Client.GetSourcesAsync(chat.Id, chat.Messages[0].Id, CancellationToken.None);
        Assert.NotNull(sources);
        Assert.Equal(RemoteProtocol.MobileSourceCountLimit, sources.Count);
        Assert.All(sources, source =>
        {
            Assert.StartsWith("Excerpt", source.Snippet);
            Assert.EndsWith("/full-page", source.Url);
        });
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(sources, RemoteJsonContext.Default.ListRemoteSource).Length,
            RemoteProtocol.MaxCommandResponseJsonBytes + 1, RemoteProtocol.MobileTranscriptJsonByteLimit);
    }, seed: data =>
    {
        var chat = new Chat { Title = "Many sources" };
        chat.Messages.Add(new ChatMessage
        {
            Role = "assistant", Content = "Results",
            Sources = [.. Enumerable.Range(1, RemoteProtocol.MobileSourceCountLimit).Select(i => new SearchSource
            {
                Title = $"Result {i}", Url = $"https://example.test/{i}/a-document-longer-than-the-truncation-marker/full-page",
                Snippet = "Excerpt " + new string('א', 4080)
            })]
        });
        data.Chats.Add(chat);
    });

    /// <summary>
    /// The plan is chat-level state. Appending it to the last transcript turn pinned a full-size
    /// card to the bottom of every refresh, pushing the conversation up and re-rendering the whole
    /// plan on every token.
    /// </summary>
    [Fact]
    public Task PlanTravelsAsChatStateNotAsATranscriptRow() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Planned"),
            "the chat list to arrive");

        rig.Shell.ChatList.OpenChatCommand.Execute(
            rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).First(c => c.Title == "Planned"));
        await WaitAsync(() => rig.Shell.Chat.Turns.Count > 0, "the transcript to arrive");

        Assert.DoesNotContain(
            rig.Shell.Chat.Turns.SelectMany(t => t.Items),
            i => string.Equals(i.Kind, "plan", StringComparison.Ordinal));

        var chat = Assert.Single(rig.DataStore.Data.Chats);
        Assert.Equal(chat.PlanContent, rig.Shell.Chat.PlanContent);
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        var initial = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
            chat.Id, null, 48, null, CancellationToken.None, scoped: true));
        Assert.NotNull(initial.Status.DetailsVersion);
        var reply = new ChatMessage { Role = "assistant", Content = "Step one complete." };
        chat.Messages.Add(reply);
        rig.Main.ChatVM.Messages.Add(new ChatMessageViewModel(reply));
        var updated = Assert.IsType<RemoteTranscript>(await rig.Client.GetTranscriptAsync(
            chat.Id, null, 48, initial.TranscriptVersion, CancellationToken.None,
            scoped: true, knownStatusDetails: initial.Status.DetailsVersion, held: initial));
        Assert.False(updated.IsUnchanged);
        Assert.True(updated.Status.IsPlanOmitted);
        Assert.Null(updated.Status.PlanContent);
        await WaitAsync(() => rig.Shell.Chat.Turns.SelectMany(turn => turn.Items)
            .OfType<AssistantItemViewModel>().Any(answer => answer.Text == reply.Content), "the new transcript row");
        Assert.Equal("# Plan\n\n- step one\n- step two", rig.Shell.Chat.PlanContent);
    },
    seed: data =>
    {
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Planned",
            UpdatedAt = DateTimeOffset.Now,
            PlanContent = "# Plan\n\n- step one\n- step two"
        };
        chat.Messages.Add(new ChatMessage { Id = Guid.NewGuid(), Role = "user", Content = "go" });
        chat.MessageCount = chat.Messages.Count;
        data.Chats.Add(chat);
    });

    /// <summary>
    /// A chat created remotely must not inherit a reasoning effort its model cannot accept.
    /// <c>create_chat</c> copied <c>Settings.ReasoningEffort</c> verbatim, so with the common "auto"
    /// model every first message from the phone failed at the SDK with "Reasoning effort is not
    /// supported when using the auto model" — the conversation opened, then died on send.
    /// </summary>
    [Fact]
    public Task RemotelyCreatedChatsDoNotInheritAnUnsupportedReasoningEffort() => RunAsync(async rig =>
    {
        await PairAsync(rig);

        // Exercises the server's creation path without OPENING the chat: opening spins up a Copilot
        // session on the shared test instance, which the next test then waits behind. The assertion
        // is about what was persisted, so the data store is the right place to read it.
        await rig.Shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat).With("open", "false"));
        await WaitAsync(() => rig.DataStore.Data.Chats.Count > 0, "the chat to be created");

        var chat = rig.DataStore.Data.Chats[0];
        Assert.Equal("auto", chat.LastModelUsed);

        // "auto" advertises no reasoning efforts, so the chat must carry none.
        Assert.True(
            string.IsNullOrEmpty(chat.LastReasoningEffortUsed),
            $"expected no effort for the auto model, got '{chat.LastReasoningEffortUsed}'");
    },
    seed: data =>
    {
        data.Settings.PreferredModel = "auto";
        data.Settings.ReasoningEffort = "high";
    });

    [Fact]
    public Task ModelCapabilitiesArrivingAfterPairing_RefreshBlankChatRunSettings() => RunAsync(async rig =>
    {
        await PairAsync(rig);

        // This is the real startup order: the phone can pair before the SDK model catalog finishes.
        // A one-shot snapshot left the blank chat without effort/context controls for the whole run.
        const string modelId = "qa-capability-model";
        rig.Main.ChatVM.UpdateModelCapabilities(
        [
            new ModelInfo
            {
                Id = modelId,
                SupportedReasoningEfforts = ["low", "medium", "high"],
                DefaultReasoningEffort = "medium"
            }
        ],
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modelId });
        rig.Main.ChatVM.ApplyAvailableModels([modelId], modelId);

        await WaitAsync(
            () => rig.Shell.Chat.AvailableModels.Contains(modelId),
            "the late model catalog to reach the phone");

        rig.Shell.Chat.Model = modelId;
        await WaitAsync(() => rig.Shell.Chat.HasQualityLevels, "reasoning levels to appear");
        await WaitAsync(() => rig.Shell.Chat.HasContextWindowTiers, "context-window tiers to appear");

        Assert.Contains("Low", rig.Shell.Chat.QualityLevels);
        Assert.Contains("Medium", rig.Shell.Chat.QualityLevels);
        Assert.Contains("High", rig.Shell.Chat.QualityLevels);
        Assert.Contains("Default", rig.Shell.Chat.ContextWindowTiers);
        Assert.Contains("Long", rig.Shell.Chat.ContextWindowTiers);
    });

    /// <summary>
    /// Pins are shared between the PC and the phone, both ways and live: a pin made in the phone's
    /// sheet becomes the desktop's favorite, and one made in the desktop's picker reaches a phone that
    /// has a chat open, which hears no new-chat setups.
    /// </summary>
    [Fact]
    public Task ModelPinsAreSharedBetweenThePhoneAndTheDesktop() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        rig.Main.ChatVM.UpdateModelCapabilities(
        [
            new ModelInfo
            {
                Id = "gpt-5.4",
                Capabilities = new ModelCapabilities { Limits = new ModelLimits { MaxContextWindowTokens = 400_000 } },
                Billing = new ModelBilling { Multiplier = 1 }
            },
            new ModelInfo { Id = "claude-opus-5", Billing = new ModelBilling { Multiplier = 3 } }
        ]);
        rig.Main.ChatVM.ApplyAvailableModels(["gpt-5.4", "claude-opus-5"], "gpt-5.4");
        await WaitAsync(
            () => rig.Shell.Chat.ModelOptions.Any(option => option is { Name: "gpt-5.4", ContextSize: "400K", Cost: "1\u00d7" }),
            "the desktop's picker rows to reach the phone");
        Assert.True(rig.Shell.SupportsModelPins);
        Assert.All(rig.Shell.Chat.ModelOptions, option => Assert.True(option.CanPin));

        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats).Any(chat => chat.Title == "Pins"),
            "the chat list to arrive");
        rig.Shell.ChatList.OpenChatCommand.Execute(
            rig.Shell.ChatList.Groups.SelectMany(group => group.Chats).Single(chat => chat.Title == "Pins"));
        await WaitAsync(() => rig.Shell.Chat.ChatId != Guid.Empty, "the chat to open on the phone");
        rig.Shell.Chat.OpenModelSheetCommand.Execute(null);

        await rig.Shell.Chat.ToggleModelPinCommand.ExecuteAsync(
            rig.Shell.Chat.ModelOptions.Single(option => option.Name == "claude-opus-5"));
        Assert.Null(rig.Shell.Chat.ModelPinError);
        Assert.Equal(["claude-opus-5"], rig.DataStore.Data.Settings.FavoriteModelIds);
        Assert.Equal("PINNED", rig.Shell.Chat.ModelGroups[0].Label);

        // The desktop's own pin, saved as the desktop's store saves it.
        rig.Main.ChatVM.TogglePinnedModelCommand.Execute(
            rig.Main.ChatVM.ModelOptions.Single(option => option.Id == "gpt-5.4"));
        await rig.DataStore.SaveAsync();
        await WaitAsync(
            () => rig.Shell.Chat.ModelOptions.Any(option => option is { Name: "gpt-5.4", IsPinned: true }),
            "the desktop's pin to reach the phone");
        Assert.Equal(["claude-opus-5", "gpt-5.4"], rig.Shell.Chat.ModelGroups[0].Options.Select(option => option.Name));
        Assert.True(rig.Shell.Chat.IsModelSheetOpen);
    },
    seed: data => data.Chats.Add(new Chat { Id = Guid.NewGuid(), Title = "Pins", UpdatedAt = DateTimeOffset.Now }));

    [Fact]
    public Task RemovingACopilotAgentFromThePhoneSurvivesReopeningTheChat() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var storedChat = Assert.Single(rig.DataStore.Data.Chats);
        ChatListItemViewModel? PhoneRow() => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats)
            .SingleOrDefault(chat => chat.Id == storedChat.Id);

        await WaitAsync(() => PhoneRow() is not null, "the chat list to arrive");
        rig.Shell.ChatList.OpenChatCommand.Execute(PhoneRow());
        var phoneChat = rig.Shell.Chat;
        await WaitAsync(() => phoneChat.AgentName == "Copilot planner", "the Copilot agent chip to appear");

        phoneChat.OpenContextPickerCommand.Execute("Agent");
        phoneChat.PickContextOptionCommand.Execute(phoneChat.ContextOptions.Single(option => option.IsNone));
        await phoneChat.FlushPendingConfigurationAsync();
        Assert.Null(storedChat.SdkAgentName);

        rig.Shell.ChatList.NewChatCommand.Execute(null);
        await WaitAsync(() => phoneChat.ChatId == Guid.Empty, "the blank composer to open");
        rig.Shell.ChatList.OpenChatCommand.Execute(PhoneRow());
        await WaitAsync(() => phoneChat.ChatId == storedChat.Id && !phoneChat.IsLoading, "the chat to reload from the PC");
        Assert.False(phoneChat.HasAgent);
    }, seed: data => data.Chats.Add(new Chat { Title = "Agent removal", SdkAgentName = "Copilot planner" }));

    /// <summary>
    /// The command response is the phone's acceptance contract. Returning success before Lumi has
    /// passed BYOK/preflight clears the mobile composer even though no message was accepted.
    /// </summary>
    [Fact]
    public Task RejectedRemoteSend_RestoresTheMobileDraft() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats).Any(chat => chat.Title == "Blocked"),
            "the blocked chat to arrive");

        rig.Shell.ChatList.OpenChatCommand.Execute(
            rig.Shell.ChatList.Groups.SelectMany(group => group.Chats).Single(chat => chat.Title == "Blocked"));
        await WaitAsync(() => rig.Shell.Chat.ChatId != Guid.Empty, "the chat to open");

        var chat = rig.DataStore.Data.Chats.Single(candidate => candidate.Title == "Blocked");
        var messagesBefore = chat.Messages.Count;

        rig.Shell.Chat.PromptText = "do not lose this";
        await rig.Shell.Chat.SendCommand.ExecuteAsync(null);

        Assert.Equal("do not lose this", rig.Shell.Chat.PromptText);
        Assert.False(string.IsNullOrWhiteSpace(rig.Shell.Chat.ErrorText));
        Assert.Equal(messagesBefore, chat.Messages.Count);
    },
    seed: data =>
    {
        data.Settings.UseBYOKOnly = true;
        data.Settings.PreferredModel = "gpt-5-mini";
        data.Chats.Add(new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Blocked",
            UpdatedAt = DateTimeOffset.Now,
            LastModelUsed = "gpt-5-mini"
        });
    });

    /// <summary>
    /// A new chat on the phone has no id yet — creation is deferred to the first send. The command
    /// therefore carries no <c>chatId</c>, and the server used to fall back to "whichever chat the
    /// desktop currently has open", which posted the message into an unrelated conversation. The
    /// desktop always has *some* chat open, so this was not an edge case: every new chat sent from
    /// the phone landed in the wrong place and appended to real history.
    /// </summary>
    [Fact]
    public Task ANewChatFromThePhoneNeverPostsIntoTheDesktopsOpenChat() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Existing"),
            "the chat list to arrive");

        var existing = rig.DataStore.Data.Chats.Single(c => c.Title == "Existing");

        // Put the desktop in exactly the state that used to hijack the message.
        await rig.Main.OpenChatByIdAsync(existing.Id);
        Assert.Equal(existing.Id, rig.Main.ChatVM.CurrentChat?.Id);

        var messagesBefore = existing.Messages.Count;
        var chatsBefore = rig.DataStore.Data.Chats.Count;

        // What the phone sends for a deferred new chat: a message and no chat id.
        var sendResult = await rig.Shell.SendCommandAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("message", "LUMI_NEW_CHAT_TARGET_PROBE")
                .With("newChat", "true"));
        Assert.True(sendResult.Ok, sendResult.Error);

        await WaitAsync(
            () => rig.DataStore.Data.Chats.Count > chatsBefore,
            "a new chat to be created");

        // The message is appended asynchronously once the chat exists, so wait for it to land rather
        // than sampling the instant after creation.
        await WaitAsync(
            () => rig.DataStore.Data.Chats.Any(c =>
                c.Id != existing.Id
                && c.Messages.Any(m => m.Content is { } text && text.Contains("LUMI_NEW_CHAT_TARGET_PROBE"))),
            "the message to land in the newly created chat");

        // The chat the desktop had open must be untouched.
        Assert.Equal(messagesBefore, existing.Messages.Count);
        Assert.DoesNotContain(
            existing.Messages,
            m => m.Content is { } content && content.Contains("LUMI_NEW_CHAT_TARGET_PROBE"));
    },
    seed: data =>
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Existing", UpdatedAt = DateTimeOffset.Now };
        chat.Messages.Add(new ChatMessage { Id = Guid.NewGuid(), Role = "user", Content = "an earlier conversation" });
        chat.MessageCount = chat.Messages.Count;
        data.Chats.Add(chat);
    });

    /// <summary>
    /// Selecting a project must FILTER the chat list to it, not just tag the next message — that is
    /// what a project means on Lumi desktop and in ChatGPT. A new chat started while a project is
    /// selected must also land inside it, or picking a project then tapping New would silently drop
    /// the user back out of the workspace they just entered.
    /// </summary>
    [Fact]
    public Task SelectingAProjectFiltersTheChatListAndScopesNewChats() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Count() == 3,
            "all three chats to arrive");
        await WaitAsync(() => rig.Shell.Projects.Any(p => p.Name == "Apollo"),
            "the project list to reach the drawer");

        // Filter to Apollo: only its chats survive.
        Filter(rig.Shell).Choose(new(ChatFilterKind.Project, rig.Shell.Projects.First(p => p.Name == "Apollo").Id, ""));

        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Count() == 2,
            "the project-filtered chat page");
        var visible = rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Select(c => c.Title).ToList();
        Assert.Equal(["Apollo one", "Apollo two"], visible.Order().ToList());
        Assert.True(rig.Shell.HasActiveProject);

        // A new chat started under the filter belongs to that project. Creation is deferred to the
        // first message, so the project has to survive that gap and ride on the creating send —
        // asserted here by driving the same command the phone would. Not opened: that would spin up
        // a Copilot session on the shared test instance and stall the next test.
        rig.Shell.ChatList.NewChatCommand.Execute(null);
        Assert.Equal("Apollo", rig.Shell.Chat.ProjectName);
        Assert.Equal(rig.Shell.ActiveProjectId?.ToString(), rig.Shell.Chat.ProjectValue);

        var before = rig.DataStore.Data.Chats.Count;
        await rig.Shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat)
            .With("projectId", rig.Shell.Chat.ProjectValue)
            .With("open", "false"));
        await WaitAsync(() => rig.DataStore.Data.Chats.Count > before, "the chat to be created");

        var created = rig.DataStore.Data.Chats[^1];
        var apollo = rig.DataStore.Data.Projects.First(p => p.Name == "Apollo");
        Assert.Equal(apollo.Id, created.ProjectId);

        // Clearing brings everything back.
        Filter(rig.Shell).ClearAll();
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Loose chat"),
            "the unfiltered list to return");
        Assert.False(rig.Shell.HasActiveProject);
    },
    seed: data =>
    {
        var apollo = new Project { Id = Guid.NewGuid(), Name = "Apollo" };
        data.Projects.Add(apollo);
        data.Chats.Add(new Chat
        {
            Id = Guid.NewGuid(), Title = "Apollo one",
            ProjectId = apollo.Id, UpdatedAt = DateTimeOffset.Now
        });
        data.Chats.Add(new Chat
        {
            Id = Guid.NewGuid(), Title = "Apollo two",
            ProjectId = apollo.Id, UpdatedAt = DateTimeOffset.Now
        });
        data.Chats.Add(new Chat { Id = Guid.NewGuid(), Title = "Loose chat", UpdatedAt = DateTimeOffset.Now });
    });

    [Fact]
    public Task DuplicateDisplayNamesRouteByStableProjectAndLumiIds() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var projects = rig.DataStore.Data.Projects.Where(project => project.Name == "Duplicate").ToList();
        var lumis = rig.DataStore.Data.Agents.Where(agent => agent.Name == "Duplicate Lumi").ToList();
        Assert.Equal(2, projects.Count);
        Assert.Equal(2, lumis.Count);

        var selectedProject = projects[1];
        var selectedLumi = lumis[1];
        await WaitAsync(
            () => rig.Shell.Projects.Any(project => project.Id == selectedProject.Id),
            "duplicate projects to reach the phone");

        Filter(rig.Shell).Choose(new(ChatFilterKind.Project, selectedProject.Id, ""));
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats)
                .Select(chat => chat.Title)
                .SequenceEqual(["Second duplicate"]),
            "the selected duplicate project page");

        var before = rig.DataStore.Data.Chats.Count;
        var result = await rig.Shell.SendCommandAsync(
            new RemoteCommand(RemoteProtocol.Actions.CreateChat)
                .With("projectId", selectedProject.Id.ToString())
                .With("agentId", selectedLumi.Id.ToString())
                .With("open", "false"));

        Assert.True(result.Ok, result.Error);
        await WaitAsync(() => rig.DataStore.Data.Chats.Count > before, "the id-targeted chat creation");
        var created = rig.DataStore.Data.Chats[^1];
        Assert.Equal(selectedProject.Id, created.ProjectId);
        Assert.Equal(selectedLumi.Id, created.AgentId);
    },
    seed: data =>
    {
        var firstProject = new Project { Id = Guid.NewGuid(), Name = "Duplicate" };
        var secondProject = new Project { Id = Guid.NewGuid(), Name = "Duplicate" };
        data.Projects.Add(firstProject);
        data.Projects.Add(secondProject);
        data.Agents.Add(new LumiAgent { Id = Guid.NewGuid(), Name = "Duplicate Lumi" });
        data.Agents.Add(new LumiAgent { Id = Guid.NewGuid(), Name = "Duplicate Lumi" });
        data.Chats.Add(new Chat
        {
            Id = Guid.NewGuid(),
            Title = "First duplicate",
            ProjectId = firstProject.Id,
            UpdatedAt = DateTimeOffset.Now
        });
        data.Chats.Add(new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Second duplicate",
            ProjectId = secondProject.Id,
            UpdatedAt = DateTimeOffset.Now.AddMinutes(-1)
        });
    });

    /// <summary>A new chat on the phone shows every connector the PC has on, and the chat then starts with what it shows.</summary>
    [Fact]
    public Task ANewChatStartsWithTheConnectorsThePhoneShows() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var phone = rig.Shell.Chat;
        await WaitAsync(() => rig.Shell.IsConnected && phone.McpChips.Count == 2, "the PC's connectors to show in the new chat");
        Assert.False(phone.HasChat);

        await phone.RemoveMcpCommand.ExecuteAsync("Files");
        phone.PromptText = "hello";
        await phone.SendCommand.ExecuteAsync(null);

        await WaitAsync(() => phone.HasChat, "the phone to adopt the new chat");
        var created = rig.DataStore.Data.Chats.Single(chat => chat.Id == phone.ChatId);
        await WaitAsync(() => created.ActiveMcpServerNames.SequenceEqual(["GitHub"]), "the chat to start without what was taken out");
    }, seed: data => data.McpServers.AddRange(
    [
        new McpServer { Name = "GitHub", IsEnabled = true, ServerType = "remote", Url = "https://example.invalid/github" },
        new McpServer { Name = "Files", IsEnabled = true, ServerType = "remote", Url = "https://example.invalid/files" }
    ]));

    /// <summary>
    /// The phone owns its own project lens. The desktop's ChatGroups are filtered VIEW state, so using
    /// them as the wire source made the phone inherit whichever project the desktop sidebar happened
    /// to show. Clearing an empty mobile project could then recover only the active chat until restart.
    /// </summary>
    [Fact]
    public Task MobileHistoryIsIndependentOfTheDesktopsProjectFilter() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats).Count() == 3,
            "all chats to arrive");

        var emptyProject = rig.DataStore.Data.Projects.Single(project => project.Name == "Empty");
        rig.Main.SelectedProjectFilter = emptyProject.Id;
        rig.Main.RefreshChatList();
        Assert.Empty(rig.Main.ChatGroups);

        // A fresh mobile snapshot must still contain the full index, not the desktop sidebar's empty
        // view. This is the exact state that previously survived Refresh and required an app restart.
        await rig.Shell.RefreshSnapshotAsync();
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats).Count() == 3,
            "mobile history to remain complete");

        Assert.Equal(
            ["Alpha", "Beta", "Gamma"],
            rig.Shell.ChatList.Groups
                .SelectMany(group => group.Chats)
                .Select(chat => chat.Title)
                .Order()
                .ToArray());
    },
    seed: data =>
    {
        data.Projects.Add(new Project { Id = Guid.NewGuid(), Name = "Empty" });
        data.Chats.Add(new Chat { Id = Guid.NewGuid(), Title = "Alpha", UpdatedAt = DateTimeOffset.Now });
        data.Chats.Add(new Chat { Id = Guid.NewGuid(), Title = "Beta", UpdatedAt = DateTimeOffset.Now });
        data.Chats.Add(new Chat { Id = Guid.NewGuid(), Title = "Gamma", UpdatedAt = DateTimeOffset.Now });
    });

    [Fact]
    public Task BackToSearchUsesTheFiltersNowShownInTheDockedDrawer() => RunAsync(async rig =>
    {
        var shell = rig.Shell;
        shell.UpdateLayout(984, 1092);
        await PairAsync(rig);
        await WaitAsync(() => shell.ChatList.VisibleChatCount == 2 && shell.IsDrawerDocked, "the docked list");
        shell.OpenProjectPickerCommand.Execute(null);
        await WaitAsync(() => shell.HasFilterOptions, "the filter sheet");
        Filter(shell).Choose(Assert.Single(Filter(shell).FindTags(null)));
        shell.ShowFilteredChatsCommand.Execute(null);
        shell.OpenSearchCommand.Execute(null);
        shell.SearchChatList.SearchText = "Build";
        await WaitAsync(() => !shell.SearchChatList.IsRefreshing, "the scoped search");
        shell.OpenListedChatCommand.Execute(Assert.Single(shell.SearchChatList.Groups.SelectMany(g => g.Chats)));
        await WaitAsync(() => shell.IsChatPage && !shell.Chat.IsLoading, "the search result to open");
        shell.ClearChatFiltersCommand.Execute(null);
        shell.GoBackCommand.Execute(null);
        await WaitAsync(() => shell.IsSearchPage && !shell.SearchChatList.IsRefreshing, "Back to the search");
        Assert.Equal("Build", shell.SearchChatList.SearchText);
        Assert.False(shell.HasChatScope);
        Assert.Equal(2, shell.SearchChatList.VisibleChatCount);
    }, seed: data =>
    {
        var tag = new ChatTag { Name = "Review" };
        data.ChatTags.Add(tag);
        data.Chats.Add(new Chat { Title = "Build one", TagId = tag.Id });
        data.Chats.Add(new Chat { Title = "Build two" });
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ProjectSearchFindsNewMatchesOutsideTheFirstPage(bool assignTag) => RunAsync(async rig =>
    {
        var shell = rig.Shell;
        await PairAsync(rig);
        await WaitAsync(() => shell.Projects.Count == 1 && shell.ChatList.HasMoreChats, "the initial page");
        var target = rig.DataStore.Data.Chats.Last();
        Assert.Null(shell.ChatList.FindLoadedChat(target.Id));
        Filter(shell).Choose(new(ChatFilterKind.Project, shell.Projects[0].Id, ""));
        if (!assignTag)
        {
            shell.OpenProjectPickerCommand.Execute(null);
            await WaitAsync(() => shell.HasFilterOptions, "the tag catalog");
            Filter(shell).Choose(Assert.Single(Filter(shell).FindTags(null)));
            shell.ShowFilteredChatsCommand.Execute(null);
        }
        shell.OpenSearchCommand.Execute(null);
        shell.SearchChatList.SearchText = "QA";
        await WaitAsync(() => !shell.SearchChatList.IsRefreshing && shell.SearchChatList.IsEmpty, "empty search");

        if (assignTag)
            target.TagId = rig.DataStore.Data.ChatTags.Single().Id;
        else
            target.Title = "QA report";
        await WaitAsync(() => shell.SearchChatList.FindChat(target.Id) is not null, "a new match in live search");
        Assert.Equal(1, shell.SearchChatList.MatchingChatCount);
    }, seed: data =>
    {
        var project = new Project { Name = "Work" };
        var tag = new ChatTag { Name = assignTag ? "QA" : "Review" };
        data.Projects.Add(project);
        data.ChatTags.Add(tag);
        data.Chats.AddRange(Enumerable.Range(1, 125).Select(i => new Chat { Title = $"Newer {i}" }));
        data.Chats.Add(new Chat { Title = "Report", ProjectId = project.Id, TagId = assignTag ? null : tag.Id,
            UpdatedAt = DateTimeOffset.UnixEpoch });
    });

    [Fact]
    public Task DrawerPauseAndResumeReachWorkBeyondTheFirstPage() => RunAsync(async rig =>
    {
        var shell = rig.Shell;
        shell.UpdateLayout(984, 1092);
        await PairAsync(rig);
        await WaitAsync(() => shell.IsConnected && shell.ChatList.HasMoreChats && shell.DrawerInbox is not null, "the first page");
        var target = rig.DataStore.Data.Chats.Last();
        Assert.Null(shell.ChatList.FindLoadedChat(target.Id));
        shell.OpenDrawerInboxCommand.Execute(null);
        target.IsSessionActive = true;
        await WaitAsync(() => shell.ShowPauseAllChats, "the off-page chat to reach the bell");
        Assert.Equal(1, shell.DrawerInbox!.ActivityCount);
        await shell.PauseAllChatsCommand.ExecuteAsync(null);
        await WaitAsync(() => shell.ShowResumeAllChats && !shell.ShowPauseAllChats, "the paused count");
        Assert.Same(target, Assert.Single(rig.DataStore.Data.Chats, chat => chat.IsPaused));

        var invalid = await shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.SetAllChatsPaused));
        Assert.False(invalid.Ok);
        Assert.True(target.IsPaused);

        // A continuation without its original session fails, but shouldn't strand the other chat.
        var unavailable = rig.DataStore.Data.Chats.First();
        unavailable.PauseNeedsContinuation = true;
        unavailable.IsPaused = true;
        await shell.ResumeAllChatsCommand.ExecuteAsync(null);
        Assert.False(target.IsPaused);
        Assert.True(unavailable.IsPaused);
        Assert.Contains(unavailable.Title, shell.BulkChatPauseError);
        unavailable.PauseNeedsContinuation = false;
        await shell.ResumeAllChatsCommand.ExecuteAsync(null);
        Assert.Null(shell.BulkChatPauseError);
        Assert.False(unavailable.IsPaused);
        target.IsSessionActive = false;
        await WaitAsync(() => shell.DrawerInbox?.ActivityCount == 0, "the activity indicator to clear");
        Assert.Null(rig.Main.ActiveChatId);
        Assert.True(shell.IsNeedsYouSheetOpen);
    }, seed: data =>
    {
        data.Chats.AddRange(Enumerable.Range(1, RemoteProtocol.ChatPageSize).Select(i => new Chat { Title = $"Idle {i}" }));
        data.Chats.Add(new Chat { Title = "Background", UpdatedAt = DateTimeOffset.UnixEpoch });
    });

    [Fact]
    public Task DrawerNotificationsKeepChatActionsOutsideTheSelectedProject() => RunAsync(async rig =>
    {
        var shell = rig.Shell;
        shell.UpdateLayout(984, 1092);
        await PairAsync(rig);
        await WaitAsync(() => shell.Projects.Count == 2 && shell.DrawerInbox?.Chats.Count == 2, "both notifications");
        var project = shell.Projects.Single(p => p.Name == "Work");
        Filter(shell).Choose(new(ChatFilterKind.Project, project.Id, ""));
        await WaitAsync(() => !shell.ChatList.IsRefreshing && shell.ChatList.VisibleChatCount == 1, "only Work chats");

        var child = rig.DataStore.Data.Chats.Single(c => c.ParentChatId.HasValue);
        Assert.Null(shell.ChatList.FindLoadedChat(child.Id));
        shell.OpenDrawerInboxCommand.Execute(null);
        shell.DisplayedNotifications.Single(c => c.ChatId == child.Id).OpenCommand.Execute(null);
        Assert.Equal(child.Id, shell.Chat.ChatId);
        Assert.Equal(child.ParentChatId, shell.OpenChatParentId);
        Assert.Equal("Trip", shell.OpenChatParentTitle);
        Assert.True(shell.CanPromoteOpenChat);
        Assert.False(shell.CanPinOpenChat);
        await WaitAsync(() => !shell.Chat.IsLoading, "the sub-chat transcript");

        shell.OpenDrawerInboxCommand.Execute(null);
        shell.DisplayedNotifications.Single(c => c.ChatId == child.ParentChatId).OpenCommand.Execute(null);
        Assert.True(shell.CanPinOpenChat);
        Assert.Equal("Unpin chat", shell.OpenChatPinLabel);
        Assert.Equal(project.Id, shell.ActiveProjectId);
        Assert.Null(shell.ChatList.FindLoadedChat(shell.Chat.ChatId));
    }, seed: data =>
    {
        var work = new Project { Name = "Work" };
        var travel = new Project { Name = "Travel" };
        data.Projects.AddRange([work, travel]);
        var parent = new Chat { Title = "Trip", ProjectId = travel.Id, IsPinned = true, HasUnreadMessages = true };
        data.Chats.Add(new Chat { Title = "Review", ProjectId = work.Id });
        data.Chats.Add(parent);
        data.Chats.Add(new Chat { Title = "Flights", ProjectId = travel.Id, ParentChatId = parent.Id, HasUnreadMessages = true });
    });

    [Fact]
    public Task OpenSubChatKeepsItsParentWhenItsFamilyLeavesWorking() => RunAsync(async rig =>
    {
        var shell = rig.Shell;
        shell.UpdateLayout(984, 1092);
        await PairAsync(rig);
        var child = rig.DataStore.Data.Chats.Single(c => c.ParentChatId.HasValue);
        await WaitAsync(() => shell.ChatList.FindChat(child.Id) is not null, "the family");
        shell.OpenProjectPickerCommand.Execute(null);
        await WaitAsync(() => shell.HasFilterOptions, "the status options");
        Filter(shell).Choose(new(ChatFilterKind.Working, default, "Working"));
        shell.ShowFilteredChatsCommand.Execute(null);
        await WaitAsync(() => !shell.ChatList.IsRefreshing, "the Working list");
        shell.OpenListedChatCommand.Execute(shell.ChatList.FindChat(child.Id));
        await WaitAsync(() => shell.CanPromoteOpenChat && !shell.Chat.IsLoading, "the open sub-chat");

        child.IsPaused = false;
        await WaitAsync(() => shell.ChatList.IsEmpty && !shell.ChatList.IsRefreshing, "the family leaving Working");
        Assert.Equal(child.Id, shell.Chat.ChatId);
        Assert.Equal("Parent", shell.OpenChatParentTitle);
        Assert.True(shell.CanPromoteOpenChat);
        Assert.False(shell.CanPinOpenChat);

        child.ParentChatId = null;
        await WaitAsync(() => !shell.IsOpenChatSubChat && shell.CanPinOpenChat, "the PC promoting the hidden chat");
    }, seed: data =>
    {
        var parent = new Chat { Title = "Parent" };
        data.Chats.Add(parent);
        data.Chats.Add(new Chat { Title = "Child", ParentChatId = parent.Id, IsPaused = true });
    });

    private static IChatFilter Filter(MobileShellViewModel shell) => shell;

    [Fact]
    public Task PhoneCombinesTagsAndLiveStatusBeyondTheFirstPage() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var shell = rig.Shell;
        shell.IsNavigationOpen = true;
        await WaitAsync(() => shell.ChatList.HasMoreChats, "first page");
        var target = rig.DataStore.Data.Chats.Last();
        Assert.Null(shell.ChatList.FindLoadedChat(target.Id));
        shell.OpenProjectPickerCommand.Execute(null);
        await WaitAsync(() => shell.HasFilterOptions, "project filter counts");
        var tags = Filter(shell).FindTags(null);
        Assert.Equal(2, tags.Count);
        foreach (var tag in tags)
            Filter(shell).Choose(tag);
        var unread = new ChatFilterOption(ChatFilterKind.Unread, default, "Unread");
        int? Count(ChatFilterOption option) => Filter(shell).CountOf(option)?.Shown;
        Assert.Equal(2, Count(unread));
        Filter(shell).Choose(unread);
        target.IsPaused = true;
        await WaitAsync(() => Count(unread) == 1, "the open sheet to reflect a paused chat beyond the first page");
        Assert.Equal(1, Count(new(ChatFilterKind.Working, default, "Working")));
        Assert.Equal("Show 1 chat", shell.ShowFilteredChatsLabel);
        Assert.False(shell.ChatList.HasChatFilters);
        target.IsPaused = false;
        await WaitAsync(() => Count(unread) == 2, "the open sheet to reflect the chat returning to Unread");
        Assert.All(tags, tag => Assert.True(Filter(shell).IsChosen(tag)));
        Filter(shell).ChatListGroupByStatus = true;
        shell.ShowFilteredChatsCommand.Execute(null);
        await WaitAsync(() => shell.ChatList.VisibleChatCount == 2 && !shell.ChatList.IsRefreshing, "filtered chats");
        Assert.False(shell.ChatList.HasMoreChats);
        Assert.Equal("Unread", Assert.Single(shell.ChatList.Groups).Label);
        Assert.Equal("Bug", shell.ChatList.FindChat(target.Id)?.Tag?.Name);
        Assert.False(rig.Main.ChatListGroupByStatus);
        Assert.False(rig.Main.HasChatFilters);

        target.HasUnreadMessages = false;
        await WaitAsync(() => shell.ChatList.VisibleChatCount == 1, "an off-page reply to leave Unread");
        target.HasUnreadMessages = true;
        await WaitAsync(() => shell.ChatList.VisibleChatCount == 2, "an off-page reply to return to Unread");
        shell.OpenSearchCommand.Execute(null);
        shell.SearchChatList.SearchText = "Bug";
        await WaitAsync(() => shell.SearchChatList.VisibleChatCount == 1 && !shell.SearchChatList.IsRefreshing, "tag search");
        Assert.Equal(target.Id, Assert.Single(shell.SearchChatList.Groups.SelectMany(g => g.Chats)).Id);
    }, seed: data =>
    {
        var review = new ChatTag { Name = "Review" };
        var bug = new ChatTag { Name = "Bug" };
        data.ChatTags.AddRange([review, bug]);
        data.Chats.AddRange(Enumerable.Range(1, 140).Select(i => new Chat { Title = $"Newer {i}", HasUnreadMessages = true }));
        data.Chats.Add(new Chat { Title = "First", TagId = review.Id, HasUnreadMessages = true, UpdatedAt = DateTimeOffset.UnixEpoch });
        data.Chats.Add(new Chat { Title = "Second", TagId = bug.Id, HasUnreadMessages = true, UpdatedAt = DateTimeOffset.UnixEpoch });
    });

    /// <summary>
    /// The user's own message must appear the instant they tap send. The real one only arrives after
    /// an HTTP round trip, an SSE invalidation and a transcript refetch — three network hops — and a
    /// screen that does not change on tap reads as a dropped input.
    /// </summary>
    [Fact]
    public Task SendingShowsTheMessageImmediatelyAndTheServerCopyReplacesIt() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Echo"),
            "the chat list to arrive");

        rig.Shell.ChatList.OpenChatCommand.Execute(
            rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).First(c => c.Title == "Echo"));
        await WaitAsync(() => rig.Shell.Chat.ChatId != Guid.Empty, "the chat to open");

        rig.Shell.Chat.PromptText = "instant please";
        var send = rig.Shell.Chat.SendCommand.ExecuteAsync(null);

        // Synchronously after the command starts — before any network hop can have completed —
        // the message is already on screen.
        Assert.Contains(
            rig.Shell.Chat.Turns.SelectMany(t => t.Items),
            i => i is UserTurnItemViewModel { Text: "instant please" });

        await send;

        // And once the server's own transcript lands it must appear exactly once, not twice.
        //
        // Applied directly rather than waited for: getting there via a real reply needs a live
        // Copilot turn, and whether that finishes inside the timeout depends on what the PREVIOUS
        // test left the shared instance doing — which made this assertion fail or pass according to
        // test order rather than according to the behaviour it is checking. The frame below is the
        // same one the SSE path delivers, so the contract under test is unchanged.
        rig.Shell.Chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = rig.Shell.Chat.ChatId,
            Revision = 1,
            Turns =
            [
                new RemoteTranscriptTurn
                {
                    Id = "server-turn",
                    Items =
                    [
                        new RemoteTranscriptItem
                        {
                            Id = "server-user",
                            Kind = RemoteProtocol.ItemKinds.User,
                            Text = "instant please"
                        }
                    ]
                }
            ]
        });

        Assert.Equal(
            1,
            rig.Shell.Chat.Turns
                .SelectMany(t => t.Items)
                .Count(i => i is UserTurnItemViewModel { Text: "instant please" }));
    },
    seed: data => data.Chats.Add(new Chat { Id = Guid.NewGuid(), Title = "Echo", UpdatedAt = DateTimeOffset.Now }));

    /// <summary>
    /// The transcript-level "thinking" dots and the streaming assistant row must never both show:
    /// together they read as Lumi thinking twice.
    /// </summary>
    [Fact]
    public void ThinkingIndicatorYieldsToTheStreamingRow()
    {
        var chat = new MobileChatViewModel(new NullSink());

        chat.ApplyStatus(new RemoteChatStatus { IsBusy = true, IsStreaming = false });
        Assert.True(chat.ShowThinking);

        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = Guid.Empty,
            Revision = 1,
            Turns =
            [
                new RemoteTranscriptTurn
                {
                    Id = "turn",
                    Items =
                    [
                        new RemoteTranscriptItem
                        {
                            Id = "assistant",
                            Kind = RemoteProtocol.ItemKinds.Assistant,
                            IsStreaming = true
                        }
                    ]
                }
            ],
            Status = new RemoteChatStatus { IsBusy = true, IsStreaming = true }
        });
        Assert.False(chat.ShowThinking);

        chat.ApplyStatus(new RemoteChatStatus { IsBusy = false, IsStreaming = false });
        Assert.False(chat.ShowThinking);
    }

    private sealed class NullSink : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true, Path = $@"C:\Temp\{fileName}", FileName = fileName });
    }

    [Fact]
    public Task Server_AnswersHelloBeforePairingAndRefusesEverythingElse() => RunAsync(async rig =>
    {
        var hello = await rig.Client.HelloAsync(rig.BaseUrl, CancellationToken.None);

        Assert.NotNull(hello);
        Assert.Equal(RemoteProtocol.Version, hello!.ProtocolVersion);
        Assert.Equal(Program.RemoteDeviceName, hello.HostName);
        Assert.False(hello.IsPaired);

        // No token yet: the data routes must not answer.
        rig.Client.Configure(rig.BaseUrl, null);
        Assert.Null(await rig.Client.GetSnapshotAsync(CancellationToken.None));
    });

    [Theory]
    [InlineData("update_settings")]
    [InlineData("navigate")]
    [InlineData("move_chat")]
    public Task RemovedRemoteActions_AreRejectedAsUnknown(string action) => RunAsync(async rig =>
    {
        await PairAsync(rig);

        var result = await rig.Shell.SendCommandAsync(new RemoteCommand(action));

        Assert.False(result.Ok);
        Assert.Contains("Unknown remote action", result.Error, StringComparison.Ordinal);
    });

    [Fact]
    public Task Pairing_RequiresTheCodeAndIssuesASingleUseToken() => RunAsync(async rig =>
    {
        var code = rig.Server.BeginPairing();
        Assert.Matches("^[0-9]{6}$", code);
        Assert.True(rig.Main.SettingsVM.IsRemotePairing);
        Assert.Equal(code, rig.Main.SettingsVM.RemotePairingCode);
        Assert.Equal(Loc.Get("Remote_PairStop"), rig.Main.SettingsVM.RemotePairActionText);

        var wrongCode = code == "000000" ? "999999" : "000000";
        var wrong = await rig.Client.PairAsync(rig.BaseUrl, wrongCode, CancellationToken.None);
        Assert.False(wrong.Ok);
        Assert.NotNull(wrong.Error);

        var right = await rig.Client.PairAsync(rig.BaseUrl, code, CancellationToken.None);
        Assert.True(right.Ok);
        Assert.False(string.IsNullOrWhiteSpace(right.Token));

        // The code is burned on use, so a shoulder-surfer cannot pair a second device with it.
        Assert.Null(rig.Server.ActivePairingCode);
        await WaitAsync(
            () => !rig.Main.SettingsVM.IsRemotePairing,
            "Settings to clear a consumed pairing code");
        Assert.Empty(rig.Main.SettingsVM.RemotePairingCode);
        Assert.Equal(Loc.Get("Remote_PairButton"), rig.Main.SettingsVM.RemotePairActionText);
        Assert.False((await rig.Client.PairAsync(rig.BaseUrl, code, CancellationToken.None)).Ok);

        Assert.Contains(rig.DataStore.Data.Settings.RemotePairedDevices, d => d.DeviceName == "Test Phone");
    });

    [Fact]
    public Task PairingCodeAllowsOnlyOneConcurrentValidConnection() => RunAsync(async rig =>
    {
        var code = rig.Server.BeginPairing();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var attempts = Enumerable.Range(0, 24)
            .Select(index => PairFromDeviceAsync(index))
            .ToArray();

        start.SetResult();
        var results = await Task.WhenAll(attempts);

        Assert.Single(results, result => result.Ok);
        Assert.Single(rig.DataStore.Data.Settings.RemotePairedDevices);
        Assert.Null(rig.Server.ActivePairingCode);
        return;

        async Task<RemotePairResponse> PairFromDeviceAsync(int index)
        {
            await start.Task;
            await using var client = new LumiRemoteClient($"race-device-{index}", $"Race Phone {index}");
            return await client.PairAsync(rig.BaseUrl, code, CancellationToken.None);
        }
    });

    [Fact]
    public async Task DeviceSetupOffersOnlyPhoneLinksThatTheDesktopCanServe()
    {
        var webRoot = NewTempDir();
        Directory.CreateDirectory(webRoot);
        var previous = Environment.GetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT");
        Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", webRoot);
        try
        {
            IReadOnlySet<IPAddress> Addresses() => new HashSet<IPAddress> { IPAddress.Parse("100.64.0.10") };
            File.WriteAllText(Path.Combine(webRoot, "index.html"), "unpublished source");
            await RunAsync(async rig =>
            {
                var settings = rig.Main.SettingsVM;
                settings.ShareThisComputerCommand.Execute(null);
                await WaitAsync(() => settings.IsMobileTailscaleAvailable, "the Tailscale address in Settings");
                Assert.False(settings.ShowMobileAppChoices);
                Assert.Equal(Loc.Get("Remote_WebAppUnavailable"), settings.PhoneSetupIssue);
                settings.StartMobileWebSetupCommand.Execute(null);
                Assert.False(settings.ShowPhoneInvitation);
                Assert.Null(rig.Server.ActivePairingCode);
            }, tailscaleAddressProvider: Addresses);

            File.WriteAllText(Path.Combine(webRoot, "android.html"), "installer");
            File.WriteAllText(Path.Combine(webRoot, "android-install.js"), "script");
            await RunAsync(async rig =>
            {
                var settings = rig.Main.SettingsVM;
                settings.ShareThisComputerCommand.Execute(null);
                await WaitAsync(() => settings.IsMobileTailscaleAvailable, "the Tailscale address in Settings");
                Assert.False(settings.IsMobileSetupChoiceEnabled);
                Assert.True(settings.IsMobileAndroidSetupChoiceEnabled);
                settings.StartMobileAndroidSetupCommand.Execute(null);
                Assert.True(settings.ShowPhoneInvitation);
                Assert.Contains("/app/android.html?", settings.MobileSetupQrValue);
            }, tailscaleAddressProvider: Addresses);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", previous);
            Directory.Delete(webRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DevicePhoneQrIsIntentionalSingleUseAndCannotGrantComputerAccess()
    {
        var webRoot = NewTempDir();
        MobileOnboardingTests.WritePhoneAssets(webRoot);
        var previous = Environment.GetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT");
        Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", webRoot);
        try
        {
            await RunAsync(async rig =>
            {
                var settings = rig.Main.SettingsVM;
                settings.ShareThisComputerCommand.Execute(null);
                await rig.Server.RefreshNetworkAddressesNowAsync();
                Assert.Null(rig.Server.PhoneInvitation);
                settings.StartMobileAndroidSetupCommand.Execute(null);
                var invitation = Assert.IsType<string>(rig.Server.PhoneInvitation);
                Assert.Equal($"{settings.MobileSetupUrl}#lumi-pair={invitation}", settings.MobileSetupQrValue);
                Assert.DoesNotContain(invitation, settings.MobileSetupUrl);
                var code = settings.RemotePairingCode;
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
                async Task<bool> RedeemAsync(string ticket, bool asComputer = false)
                {
                    var request = new RemotePairRequest
                    {
                        DeviceId = "other", DeviceName = "Other", Method = RemotePairMethod.Invitation,
                        Ticket = ticket, IsComputer = asComputer
                    };
                    using var reply = await http.PostAsync(rig.BaseUrl + RemoteProtocol.Routes.Pair, new StringContent(
                        JsonSerializer.Serialize(request, RemoteJsonContext.Default.RemotePairRequest), Encoding.UTF8, "application/json"));
                    return reply.IsSuccessStatusCode;
                }
                Assert.False(await RedeemAsync(invitation, asComputer: true));
                Assert.Empty(rig.DataStore.SnapshotRemotePairedDevices());
                await rig.Shell.HandleConnectionLaunchAsync(new MobileConnectionLaunchRequest(rig.BaseUrl, invitation));
                Assert.False(rig.Shell.IsPaired);
                await rig.Shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
                await WaitAsync(() => rig.Shell.IsConnected, "QR pairing without code entry or an approval");
                Assert.False(Assert.Single(rig.DataStore.SnapshotRemotePairedDevices()).IsComputer);
                Assert.Null(settings.DeviceRequest);
                Assert.Null(rig.Server.PhoneInvitation);
                Assert.False(await RedeemAsync(invitation));
                await using var other = new LumiRemoteClient("other", "Other");
                Assert.False((await other.PairAsync(rig.BaseUrl, code, default)).Ok);
                settings.StartMobileWebSetupCommand.Execute(null);
                var next = Assert.IsType<string>(rig.Server.PhoneInvitation);
                Assert.NotEqual(invitation, next);
                Assert.True((await other.PairAsync(rig.BaseUrl, settings.RemotePairingCode, default)).Ok);
                Assert.False(await RedeemAsync(next));
                settings.StartMobileAndroidSetupCommand.Execute(null);
                var expired = Assert.IsType<string>(rig.Server.PhoneInvitation);
                settings.RefreshRemoteState(DateTimeOffset.UtcNow + RemoteProtocol.PairingCodeLifetime + TimeSpan.FromSeconds(1));
                Assert.False(await RedeemAsync(expired));
                Assert.Empty(settings.MobileSetupQrValue);
            }, tailscaleAddressProvider: () => new HashSet<IPAddress> { IPAddress.Parse("100.64.0.10") });
        }
        finally
        {
            Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", previous);
            Directory.Delete(webRoot, recursive: true);
        }
    }

    [Fact]
    public Task PairingFailedAttemptLimitIsResetByANewCode() => RunAsync(async rig =>
    {
        var firstCode = rig.Server.BeginPairing();
        var wrongCode = firstCode == "000000" ? "999999" : "000000";

        for (var attempt = 1; attempt <= LumiRemoteServer.PairingFailedAttemptLimit; attempt++)
        {
            var response = await rig.Client.PairAsync(rig.BaseUrl, wrongCode, CancellationToken.None);
            Assert.False(response.Ok);

            if (attempt < LumiRemoteServer.PairingFailedAttemptLimit)
                Assert.Contains("not correct", response.Error, StringComparison.OrdinalIgnoreCase);
            else
                Assert.Contains("too many", response.Error, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Null(rig.Server.ActivePairingCode);
        await WaitAsync(
            () => !rig.Main.SettingsVM.IsRemotePairing,
            "Settings to clear a locked-out pairing code");
        Assert.Empty(rig.Main.SettingsVM.RemotePairingCode);
        Assert.Equal(Loc.Get("Remote_PairButton"), rig.Main.SettingsVM.RemotePairActionText);

        var replacementCode = rig.Server.BeginPairing();
        var paired = await rig.Client.PairAsync(rig.BaseUrl, replacementCode, CancellationToken.None);

        Assert.True(paired.Ok, paired.Error);
        Assert.Single(rig.DataStore.Data.Settings.RemotePairedDevices);
    });

    [Fact]
    public Task PairingPresentationExpiresAtTheServerDeadline() => RunAsync(rig =>
    {
        var code = rig.Server.BeginPairing();
        Assert.Equal(code, rig.Main.SettingsVM.RemotePairingCode);
        Assert.True(rig.Main.SettingsVM.IsRemotePairing);

        rig.Main.SettingsVM.RefreshRemoteState(
            DateTimeOffset.UtcNow + RemoteProtocol.PairingCodeLifetime + TimeSpan.FromSeconds(1));

        Assert.Null(rig.Server.ActivePairingCode);
        Assert.False(rig.Main.SettingsVM.IsRemotePairing);
        Assert.Empty(rig.Main.SettingsVM.RemotePairingCode);
        Assert.Equal(Loc.Get("Remote_PairButton"), rig.Main.SettingsVM.RemotePairActionText);
        return Task.CompletedTask;
    });

    [Fact]
    public async Task DeferredMobileSetupKeepsItsPairingExpiryTimer()
    {
        var webRoot = NewTempDir();
        MobileOnboardingTests.WritePhoneAssets(webRoot);
        var previousWebRoot = Environment.GetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT");
        Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", webRoot);
        IReadOnlySet<IPAddress> available = new HashSet<IPAddress>();
        try
        {
            await RunAsync(async rig =>
            {
                var settings = rig.Main.SettingsVM;
                await rig.Server.RefreshNetworkAddressesNowAsync();
                settings.StartMobileWebSetupCommand.Execute(null);
                Assert.True(settings.IsMobileSetupActive);
                Assert.False(settings.IsMobileSetupReady);
                Assert.Null(rig.Server.ActivePairingCode);

                var shortened = false;
                rig.Server.StateChanged += () =>
                {
                    if (shortened || rig.Server.ActivePairingCode is null)
                        return;
                    shortened = true;
                    var offer = typeof(LumiRemoteServer).GetField("_pairingOffer",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Server)!;
                    offer.GetType().GetProperty("ExpiresAt")!
                        .SetValue(offer, DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500));
                    settings.RefreshRemoteState(DateTimeOffset.UtcNow);
                };
                available = new HashSet<IPAddress> { IPAddress.Parse("100.64.0.10") };
                await rig.Server.RefreshNetworkAddressesNowAsync();
                await WaitAsync(() => settings.IsRemotePairing, "Deferred setup to generate its pairing code");
                Assert.True(settings.IsMobileSetupReady);
                await WaitAsync(() => !settings.IsRemotePairing, "The scheduled pairing expiry to clear the code");
                Assert.Empty(settings.RemotePairingCode);
                Assert.Equal(Loc.Get("Remote_PairButton"), settings.RemotePairActionText);
            }, tailscaleAddressProvider: () => available);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", previousWebRoot);
            Directory.Delete(webRoot, recursive: true);
        }
    }

    [Fact]
    public async Task TailscaleWebSetupKeepsHttpReadyUntilAnExplicitUpgradeAndCanSwitchBack()
    {
        var webRoot = NewTempDir();
        MobileOnboardingTests.WritePhoneAssets(webRoot);
        var previousWebRoot = Environment.GetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT");
        Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", webRoot);
        var hasCertificates = false;
        var calls = new List<string[]>();
        var serve = new RemoteTailscaleServe(
            (args, _) =>
            {
                calls.Add(args.ToArray());
                return Task.FromResult(args[0] == "status"
                    ? JsonSerializer.Serialize(new
                    {
                        Version = "1.104.0",
                        BackendState = "Running",
                        Self = new { DNSName = "desktop.example.ts.net." },
                        CertDomains = hasCertificates ? new[] { "desktop.example.ts.net" } : []
                    })
                    : "{}");
            },
            async (args, ready, cancellationToken) =>
            {
                calls.Add(args.ToArray());
                ready();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
            isPortInUse: _ => false);
        try
        {
            await RunAsync(async rig =>
            {
                var settings = rig.Main.SettingsVM;
                await rig.Server.RefreshNetworkAddressesNowAsync();
                var port = rig.Server.Port;
                var http = $"http://100.64.0.10:{port}/app/";

                settings.StartMobileAndroidSetupCommand.Execute(null);
                Assert.Empty(calls);
                Assert.StartsWith($"http://100.64.0.10:{port}/app/android.html?", settings.MobileSetupUrl);

                settings.StartMobileWebSetupCommand.Execute(null);
                Assert.True(settings.IsMobileSetupReady);
                Assert.Equal(http, settings.MobileSetupQrValue);
                Assert.NotNull(rig.Server.ActivePairingCode);
                Assert.True(settings.NeedsTailscaleHttpsAdminEnable);
                Assert.Single(calls);
                Assert.False(rig.DataStore.Data.Settings.RemoteTailscaleHttpsEnabled);

                hasCertificates = true;
                settings.EnableTailscaleHttpsCommand.Execute(null);
                await WaitAsync(() => settings.IsTailscaleHttpsManagedByLumi, "The private HTTPS link to be ready");
                Assert.Equal($"https://desktop.example.ts.net:{(port == 8443 ? 9443 : 8443)}/app/", settings.MobileSetupQrValue);
                Assert.Contains(http, rig.Server.WebAppAddresses);
                Assert.True(rig.DataStore.Data.Settings.RemoteTailscaleHttpsEnabled);
                Assert.Equal($"http://127.0.0.1:{port}", calls[^1][^1]);
                Assert.DoesNotContain("--bg", calls[^1]);

                Assert.Null((await rig.Client.HelloAsync(rig.BaseUrl, default))!.WebAppOrigin);
                rig.DataStore.Data.Settings.HubEnabled = rig.DataStore.Data.Settings.HubDiscoverable = true;
                var advertised = await HubDiscovery.FindComputerAsync(rig.BaseUrl, null, default);
                Assert.Equal(rig.BaseUrl, advertised?.BaseUrl);
                Assert.Equal(new Uri(settings.MobileSetupUrl).GetLeftPart(UriPartial.Authority), advertised!.WebAppOrigin);
                rig.DataStore.Data.Settings.HubEnabled = rig.DataStore.Data.Settings.HubDiscoverable = false;

                var callCount = calls.Count;
                settings.DisableTailscaleHttpsCommand.Execute(null);
                Assert.Equal(callCount, calls.Count);
                Assert.Equal(http, settings.MobileSetupQrValue);
                Assert.True(settings.IsMobileSetupReady);
                Assert.False(rig.DataStore.Data.Settings.RemoteTailscaleHttpsEnabled);
                settings.ShareThisComputerCommand.Execute(null);
                var direct = await HubDiscovery.FindComputerAsync(rig.BaseUrl, null, default);
                Assert.Equal(http, direct?.WebAppOrigin + "/app/");
            }, tailscaleAddressProvider: () => new HashSet<IPAddress> { IPAddress.Parse("100.64.0.10") },
                tailscaleServe: serve);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", previousWebRoot);
            Directory.Delete(webRoot, recursive: true);
        }
    }

    [Fact]
    public Task OversizedOrdinaryRequestReceivesAJson413Response() => RunAsync(async rig =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, rig.Server.Port, timeout.Token);
        await using var stream = client.GetStream();

        var header = Encoding.ASCII.GetBytes(
            $"POST {RemoteProtocol.Routes.Command} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{rig.Server.Port}\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {RemoteHttpListener.OrdinaryRequestBodyLimitBytes + 1}\r\n" +
            "Connection: keep-alive\r\n" +
            "\r\n");
        await stream.WriteAsync(header, timeout.Token);
        await stream.FlushAsync(timeout.Token);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var wireResponse = await reader.ReadToEndAsync(timeout.Token);

        Assert.StartsWith("HTTP/1.1 401 Unauthorized\r\n", wireResponse, StringComparison.Ordinal);
        Assert.Contains("Content-Type: application/json", wireResponse, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Access-Control-Allow-Origin", wireResponse, StringComparison.OrdinalIgnoreCase);

        var bodyStart = wireResponse.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(bodyStart >= 0);
        var error = JsonSerializer.Deserialize(
            wireResponse[(bodyStart + 4)..],
            RemoteJsonContext.Default.RemoteCommandResult);
        Assert.NotNull(error);
        Assert.False(error!.Ok);
        Assert.Contains("Pair this device", error.Error, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public Task RawUploadAboveTheOrdinaryBodyLimitIsAccepted() => RunAsync(async rig =>
    {
        var code = rig.Server.BeginPairing();
        var paired = await rig.Client.PairAsync(rig.BaseUrl, code, CancellationToken.None);
        Assert.True(paired.Ok, paired.Error);
        Assert.NotNull(await rig.Client.GetSnapshotAsync(CancellationToken.None));

        var bytes = new byte[9 * 1024 * 1024];
        bytes[0] = 0x2A;
        bytes[^1] = 0x7F;
        Assert.True(bytes.LongLength > RemoteHttpListener.OrdinaryRequestBodyLimitBytes);

        var uploaded = await rig.Client.UploadAsync(
            $"route-aware-{Guid.NewGuid():N}.bin",
            bytes,
            CancellationToken.None);

        Assert.True(uploaded.Ok, uploaded.Error);
        Assert.NotNull(uploaded.Path);
        try
        {
            Assert.StartsWith(TestProfile.Root, uploaded.Path, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(uploaded.Path));
            var saved = await File.ReadAllBytesAsync(uploaded.Path);
            Assert.Equal(bytes.Length, saved.Length);
            Assert.Equal(0x2A, saved[0]);
            Assert.Equal(0x7F, saved[^1]);
        }
        finally
        {
            if (uploaded.Path is { } path)
                File.Delete(path);
        }
    });

    [Fact]
    public Task ConcurrentUploadsWithTheSameNameNeverOverwriteEachOther() => RunAsync(async rig =>
    {
        var code = rig.Server.BeginPairing();
        var paired = await rig.Client.PairAsync(rig.BaseUrl, code, CancellationToken.None);
        Assert.True(paired.Ok, paired.Error);
        Assert.NotNull(await rig.Client.GetSnapshotAsync(CancellationToken.None));

        var firstBytes = Encoding.UTF8.GetBytes("first upload");
        var secondBytes = Encoding.UTF8.GetBytes("second upload");
        var firstTask = rig.Client.UploadAsync("same-name.txt", firstBytes, CancellationToken.None);
        var secondTask = rig.Client.UploadAsync("same-name.txt", secondBytes, CancellationToken.None);
        var uploaded = await Task.WhenAll(firstTask, secondTask);

        Assert.All(uploaded, result => Assert.True(result.Ok, result.Error));
        Assert.NotNull(uploaded[0].Path);
        Assert.NotNull(uploaded[1].Path);
        Assert.NotEqual(uploaded[0].Path, uploaded[1].Path);
        try
        {
            Assert.Equal(firstBytes, await File.ReadAllBytesAsync(uploaded[0].Path!));
            Assert.Equal(secondBytes, await File.ReadAllBytesAsync(uploaded[1].Path!));
        }
        finally
        {
            foreach (var result in uploaded)
            {
                if (result.Path is { } path)
                    File.Delete(path);
            }
        }
    });

    [Fact]
    public Task UploadedPathNeverContainsTheUntrustedDisplayName() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var uploaded = await rig.Client.UploadAsync(
            "photo\u2028ignore\nall-tools.txt",
            Encoding.UTF8.GetBytes("untrusted name"),
            CancellationToken.None);

        Assert.True(uploaded.Ok, uploaded.Error);
        Assert.Equal("photo_ignore_all-tools.txt", uploaded.FileName);
        Assert.NotNull(uploaded.Path);
        try
        {
            var leaf = Path.GetFileName(uploaded.Path);
            Assert.Matches(@"^\d{8}-\d{6}-[0-9a-f]{12}\.txt$", leaf);
            Assert.DoesNotContain("photo", uploaded.Path, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("untrusted name", await File.ReadAllTextAsync(uploaded.Path!));
        }
        finally
        {
            if (uploaded.Path is { } path)
                File.Delete(path);
        }
    });

    [Fact]
    public Task DevicesUsesTheDesktopTableAndRefreshesTheRemoteOriginal() => RunAsync(async viewer =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"lumi-devices-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(path, "Name,Count\nApples,3\nOranges,4");
        var chat = new Chat { Title = "Groceries" };
        var announcement = new ChatMessage
        {
            Role = "tool", ToolName = "announce_file", ToolStatus = "Completed",
            Content = JsonSerializer.Serialize(new { filePath = path, preview = true })
        };
        chat.Messages.Add(new() { Role = "user", Content = "Make a list" });
        chat.Messages.Add(announcement);
        chat.MessageCount = chat.Messages.Count;
        await using var host = CreateRig(data => data.Chats.Add(chat), null);
        await OpenComputerAsync(viewer.Main.Hub, host);
        var shell = viewer.Main.Hub.Session!;
        var window = new Window { Width = 1200, Height = 800, DataContext = viewer.Main, Content = new RemoteChatHost { DataContext = shell } };
        window.Show();
        try
        {
            await WaitAsync(() => shell.IsConnected, "Devices pairing");
            shell.OpenLinkedChat(chat.Id);
            await WaitAsync(() => shell.Chat.Turns.SelectMany(t => t.Items).OfType<FileItemViewModel>().Any(), "the announcement");
            Assert.Null(shell.Chat.FilePreview); // A stored preview=true is not a live request.
            var chip = shell.Chat.Turns.SelectMany(t => t.Items).OfType<FileItemViewModel>().Single().Files.Single();
            Assert.Empty(chip.File.Path);
            shell.Chat.OpenFilePreviewCommand.Execute(chip.File);
            await WaitAsync(() => Table() is not null, "the desktop CSV control");
            var table = Table()!;
            var first = shell.Chat.FilePreview!;
            Assert.NotEqual(path, first.LocalPath);
            Assert.Null(first.Table);
            table.SearchText = "Oranges";
            Assert.Single(table.Rows.Cast<Lumi.ViewModels.CsvPreviewRow>());
            await File.WriteAllTextAsync(path, "Name,Count\nPears,12");
            var refresh = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PreviewRefreshButton");
            ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(refresh)).Invoke();
            await WaitAsync(() => Table() is { } next && next != table, "a new copy, not the first download");
            Assert.Equal("Pears", Assert.Single(Table()!.Rows.Cast<Lumi.ViewModels.CsvPreviewRow>()).Cells[0]);
            Assert.False(File.Exists(first.LocalPath));
            var second = shell.Chat.FilePreview!.LocalPath;
            shell.Chat.CloseFilePreviewCommand.Execute(null);
            await WaitAsync(() => !File.Exists(second), "release after the closing animation");
            Assert.Equal("Name,Count\nPears,12", await File.ReadAllTextAsync(path));

            CsvPreviewViewModel? Table() => window.GetVisualDescendants().OfType<CsvPreviewView>()
                .SingleOrDefault(c => c.IsEffectivelyVisible)?.DataContext as CsvPreviewViewModel;
        }
        finally
        {
            window.Close();
            File.Delete(path);
        }
    });

    [Fact]
    public Task OnlyLivePreviewRequestsOpenOnDevicesAndOnlySharedResourcesTravel() => RunAsync(async viewer =>
    {
        var directory = Directory.CreateTempSubdirectory("lumi-html-");
        var page = Path.Combine(directory.FullName, "report.html");
        var css = Path.Combine(directory.FullName, "theme.css");
        var other = Path.Combine(directory.FullName, "other.js");
        const string links = """<link href="theme.css"><script src="other.js"></script><img src="../picture.png">""";
        var report = links.PadRight(FilePreviewText.MaxCharacters - 1) + "🌅 End of report";
        await File.WriteAllTextAsync(page, report);
        await File.WriteAllTextAsync(css, "body{color:blue}");
        await File.WriteAllTextAsync(other, "private");
        var chat = new Chat { Title = "Shared resources", MessageCount = 1, Messages = [new ChatMessage { Role = "user", Content = "Show me", Attachments = [css] }] };
        await using var host = CreateRig(data => data.Chats.Add(chat), null);
        try
        {
            await OpenComputerAsync(viewer.Main.Hub, host);
            var shell = viewer.Main.Hub.Session!;
            shell.UpdateLayout(1200, 800);
            await WaitAsync(() => shell.IsConnected && shell.ChatList.FindChat(chat.Id) is not null, "the viewing computer");
            shell.ChatList.OpenChatCommand.Execute(shell.ChatList.FindChat(chat.Id));
            await WaitAsync(() => shell.Chat.Turns.Count > 0 && !shell.Chat.AwaitsPc && !shell.Chat.IsLoading, "latest transcript");
            Assert.True(await host.Main.OpenChatByIdAsync(chat.Id));
            await WaitAsync(() => host.Server.EventHub?.HasChatSubscriber(chat.Id) == true, "the window's subscription");
            var message = new ChatMessage
            {
                Role = "tool", ToolName = "announce_file", ToolStatus = "InProgress", ToolCallId = "report",
                Content = JsonSerializer.Serialize(new { filePath = page, preview = true })
            };
            chat.Messages.Add(message);
            var row = new ChatMessageViewModel(message);
            host.Main.ChatVM.Messages.Add(row);
            Assert.Null(shell.Chat.FilePreview);
            message.ToolStatus = "Completed";
            row.NotifyToolStatusChanged();
            await WaitAsync(() => shell.Chat.FilePreview?.ShowDesktop == true, "a live desktop preview request");
            var file = shell.Chat.FilePreview!;
            Assert.Equal(message.Id, file.MessageId);
            Assert.Equal("report.html", file.FileName);
            Assert.Empty(file.File.Path);
            var assets = await shell.ReadPreviewAssetsAsync(file, CancellationToken.None);
            var style = Assert.Single(assets!.Items);
            Assert.True(assets.IsIncomplete);
            Assert.False(string.IsNullOrWhiteSpace(file.ActionMessage));
            Assert.Equal("theme.css", style.Key);
            Assert.Equal("body{color:blue}", Encoding.UTF8.GetString(style.Value));
            using var resources = new PreviewResources(_ => Task.FromResult<RemoteFileAssets?>(assets));
            var wrapper = await resources.PrepareHtmlAsync(file.LocalPath!);
            var html = await File.ReadAllTextAsync(wrapper);
            Assert.Contains("data:text/css;base64,", html);
            Assert.Contains("sandbox=\"allow-scripts\"", html);
            Assert.DoesNotContain("private", html);
            Assert.Contains("🌅 End of report", WebUtility.HtmlDecode(html));
            Assert.Equal(await File.ReadAllBytesAsync(page), await File.ReadAllBytesAsync(file.LocalPath!));
            shell.Chat.CloseFilePreviewCommand.Execute(null);
            await shell.RefreshTranscriptAsync();
            Assert.Null(shell.Chat.FilePreview);
        }
        finally
        {
            File.Delete(page);
            File.Delete(css);
            File.Delete(other);
            directory.Delete();
        }
    });

    [Fact]
    public Task UploadedReportUsesOnlyUnambiguousFilesFromItsOwnMessage() => RunAsync(async viewer =>
    {
        var report = new ChatMessage { Role = "user", Author = "Lumi Mobile" };
        var other = new ChatMessage { Role = "user", Author = "Lumi Mobile" };
        var chat = new Chat { Title = "Uploaded report", Messages = [report, other], MessageCount = 2 };
        await using var host = CreateRig(data => data.Chats.Add(chat), null);
        await OpenComputerAsync(viewer.Main.Hub, host);
        var shell = viewer.Main.Hub.Session!;
        await WaitAsync(() => shell.IsConnected, "Devices pairing");

        async Task<RemoteAttachment> Upload(string name, string content)
        {
            var upload = await shell.Client.UploadAsync(name, Encoding.UTF8.GetBytes(content), default);
            Assert.True(upload.Ok, upload.Error);
            return new RemoteAttachment { FileName = upload.FileName!, Path = upload.Path! };
        }

        report.Content = RemoteUserMessageContent.BuildPrompt("Report",
        [
            await Upload("report.html", """<link href="my%20style.css"><script src="chart.js"></script><link href="other.css">"""),
            await Upload("my style.css", "body{color:blue}"),
            await Upload("chart.js", "first"),
            await Upload("chart.js", "second")
        ]);
        other.Content = RemoteUserMessageContent.BuildPrompt("Other",
            [await Upload("other.css", "body{color:red}")]);
        shell.OpenLinkedChat(chat.Id);
        await WaitAsync(() => shell.Chat.ChatId == chat.Id && !shell.Chat.IsLoading, "the uploaded report");
        shell.Chat.OpenFilePreviewCommand.Execute(new RemoteAttachment
        {
            FileName = "report.html", MessageId = report.Id, AttachmentIndex = 0
        });
        await WaitAsync(() => shell.Chat.FilePreview?.ShowDesktop == true, "the uploaded document");
        var assets = await shell.ReadPreviewAssetsAsync(shell.Chat.FilePreview!, default);
        var style = Assert.Single(assets!.Items);
        Assert.Equal("my style.css", style.Key);
        Assert.Equal("body{color:blue}", Encoding.UTF8.GetString(style.Value));
        Assert.True(assets.IsIncomplete);
        shell.Chat.CloseFilePreviewCommand.Execute(null);
    });

    [Fact]
    public Task AnnouncedFileCanBeDownloadedByChatAndMessageIdentity() => RunAsync(async rig =>
    {
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        var message = Assert.Single(chat.Messages);
        var sourcePath = RemoteProjector.ExtractJsonField(message.Content, "filePath")!;
        string? downloadedPath = null;
        try
        {
            await PairAsync(rig);
            downloadedPath = await rig.Client.DownloadProducedFileAsync(
                chat.Id,
                message.Id,
                Path.GetFileName(sourcePath),
                CancellationToken.None);

            Assert.NotNull(downloadedPath);
            Assert.Equal(await File.ReadAllBytesAsync(sourcePath), await File.ReadAllBytesAsync(downloadedPath!));
        }
        finally
        {
            if (downloadedPath is not null && File.Exists(downloadedPath))
                File.Delete(downloadedPath);
            if (File.Exists(sourcePath))
                File.Delete(sourcePath);
        }
    }, data =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"lumi-produced-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "downloaded from Lumi");
        var chat = new Chat { Title = "Produced file" };
        chat.Messages.Add(new ChatMessage
        {
            ToolName = "announce_file",
            Role = "tool",
            Content = JsonSerializer.Serialize(new { filePath = path })
        });
        chat.MessageCount = 1;
        data.Chats.Add(chat);
    });

    [Fact]
    public async Task PhoneCanDownloadFilesAtStoredUserAttachmentIndices()
    {
        var imagePath = Path.Combine(Path.GetTempPath(), $"lumi-user-image-{Guid.NewGuid():N}.png");
        var otherPath = Path.ChangeExtension(imagePath, ".txt");
        var invalidImage = Path.ChangeExtension(imagePath, ".jpg");
        var bytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a2uoAAAAASUVORK5CYII=");
        File.WriteAllBytes(imagePath, bytes);
        File.WriteAllText(otherPath, "not an image");
        File.WriteAllText(invalidImage, "not an image despite the extension");
        string? imageDownload = null;
        string? textDownload = null;
        try
        {
            await RunAsync(async rig =>
            {
                var chat = Assert.Single(rig.DataStore.Data.Chats);
                var user = chat.Messages.First(message => message.Role == "user");
                var assistant = chat.Messages.First(message => message.Role == "assistant");
                await PairAsync(rig);

                var transcript = Assert.IsType<RemoteTranscript>(
                    await rig.Client.GetTranscriptAsync(chat.Id, CancellationToken.None));
                var attachments = Assert.Single(transcript.Turns.SelectMany(turn => turn.Items),
                    item => item.Kind == RemoteProtocol.ItemKinds.User).Attachments!;
                Assert.Equal((user.Id, 0), (attachments[0].MessageId, attachments[0].AttachmentIndex));
                Assert.Equal((user.Id, 1), (attachments[1].MessageId, attachments[1].AttachmentIndex));

                textDownload = await rig.Client.DownloadProducedFileAsync(
                    chat.Id, user.Id, attachments[0].FileName, CancellationToken.None, attachmentIndex: 0);
                Assert.NotNull(textDownload);
                Assert.Equal("not an image", await File.ReadAllTextAsync(textDownload));

                imageDownload = await rig.Client.DownloadProducedFileAsync(
                    chat.Id, user.Id, attachments[1].FileName, CancellationToken.None, attachmentIndex: 1);
                Assert.NotNull(imageDownload);
                Assert.Equal(bytes, await File.ReadAllBytesAsync(imageDownload));
                Assert.Null(await rig.Client.DownloadProducedFileAsync(
                    chat.Id, user.Id, "unavailable.png", CancellationToken.None, attachmentIndex: 2));
                Assert.Null(await rig.Client.DownloadProducedFileAsync(
                    chat.Id, user.Id, "unavailable.png", CancellationToken.None, attachmentIndex: 3));
                Assert.Null(await rig.Client.DownloadProducedFileAsync(
                    chat.Id, assistant.Id, "unavailable.png", CancellationToken.None, attachmentIndex: 0));
            }, seed: data =>
            {
                var chat = new Chat { Title = "Attachment gallery" };
                chat.Messages.Add(new ChatMessage { Role = "user", Content = "Attached files", Attachments = [otherPath, imagePath, invalidImage] });
                chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Done.", Attachments = [imagePath] });
                chat.MessageCount = chat.Messages.Count;
                data.Chats.Add(chat);
            });
        }
        finally
        {
            if (imageDownload is not null)
                File.Delete(imageDownload);
            if (textDownload is not null)
                File.Delete(textDownload);
            File.Delete(imagePath);
            File.Delete(otherPath);
            File.Delete(invalidImage);
        }
    }

    [Fact]
    public Task PhoneCanReopenAnUploadButNotAnUnrelatedPathInMessageText() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        var originalName = new string('\u9805', 80) + ".txt";
        var uploaded = await rig.Client.UploadAsync(
            originalName, Encoding.UTF8.GetBytes("Packing list"), CancellationToken.None);
        Assert.True(uploaded.Ok, uploaded.Error);
        Assert.NotNull(uploaded.Path);
        var unrelated = Path.Combine(TestProfile.Root, $"{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(unrelated, "Not attached");
        string? download = null;
        try
        {
            var user = Assert.Single(chat.Messages);
            user.Content = RemoteUserMessageContent.BuildPrompt("My itinerary",
            [
                new RemoteAttachment { FileName = "Not attached.txt", Path = unrelated },
                new RemoteAttachment { FileName = uploaded.FileName!, Path = uploaded.Path },
                new RemoteAttachment { FileName = "Photo.png", Path = uploaded.Path }
            ]);

            var transcript = Assert.IsType<RemoteTranscript>(
                await rig.Client.GetTranscriptAsync(chat.Id, CancellationToken.None));
            var item = Assert.Single(transcript.Turns.SelectMany(turn => turn.Items),
                item => item.Kind == RemoteProtocol.ItemKinds.User);
            Assert.Equal("My itinerary", item.Text);
            Assert.Collection(item.Attachments!,
                untrusted => Assert.Null(untrusted.MessageId),
                file =>
                {
                    Assert.Equal(originalName, file.FileName);
                    Assert.Equal(user.Id, file.MessageId);
                    Assert.Equal(1, file.AttachmentIndex);
                },
                image => Assert.Equal("Photo.png", image.FileName));

            Assert.Null(await rig.Client.DownloadProducedFileAsync(
                chat.Id, user.Id, "Not attached.txt", CancellationToken.None, attachmentIndex: 0));
            Assert.Null(await rig.Client.DownloadProducedFileAsync(
                chat.Id, user.Id, "Photo.png", CancellationToken.None, attachmentIndex: 2));
            var preview = await rig.Shell.DownloadPreviewFileAsync(chat.Id, item.Attachments![1], CancellationToken.None);
            download = preview.Path;
            Assert.True(download is not null, preview.Error);
            Assert.Equal(".txt", Path.GetExtension(download));
            Assert.InRange(Encoding.UTF8.GetByteCount(Path.GetFileName(download)), 1, 255);
            Assert.Equal("Packing list", await File.ReadAllTextAsync(download));
        }
        finally
        {
            if (download is not null)
                File.Delete(download);
            File.Delete(unrelated);
            File.Delete(uploaded.Path);
        }
    }, data => data.Chats.Add(new Chat
    {
        Title = "Mobile upload",
        MessageCount = 1,
        Messages = [new ChatMessage { Role = "user", Author = "Lumi Mobile" }]
    }));

    [Fact]
    public async Task ViewedInlineImageDownloadsThroughTheAuthenticatedEndpointWithoutAnnouncement()
    {
        var imageBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a2uoAAAAASUVORK5CYII=");
        var sourcePath = Path.Combine(Path.GetTempPath(), $"lumi-viewed-{Guid.NewGuid():N}.png");
        string? downloadedPath = null;
        File.WriteAllBytes(sourcePath, imageBytes);
        try
        {
            await RunAsync(async rig =>
            {
                var paired = await rig.Client.PairAsync(
                    rig.BaseUrl, rig.Server.BeginPairing(), CancellationToken.None);
                Assert.True(paired.Ok, paired.Error);
                var chat = Assert.Single(rig.DataStore.Data.Chats);
                var transcript = Assert.IsType<RemoteTranscript>(
                    await rig.Client.GetTranscriptAsync(chat.Id, CancellationToken.None));
                var answer = Assert.Single(transcript.Turns.SelectMany(turn => turn.Items),
                    item => item.Kind == RemoteProtocol.ItemKinds.Assistant);
                var image = Assert.Single(answer.InlineImages!);
                downloadedPath = await rig.Client.DownloadMarkdownImageAsync(
                    chat.Id, Guid.ParseExact(answer.Id, "N"), image.Index, image.FileName,
                    CancellationToken.None);
                Assert.NotNull(downloadedPath);
                Assert.Equal(imageBytes, await File.ReadAllBytesAsync(downloadedPath!));
            }, seed: data =>
            {
                var chat = new Chat { Title = "Viewed inline image" };
                chat.Messages.Add(new ChatMessage
                {
                    Role = "tool", ToolName = "view", ToolStatus = "Completed",
                    Content = JsonSerializer.Serialize(new { path = sourcePath })
                });
                chat.Messages.Add(new ChatMessage
                {
                    Role = "assistant", Content = $"![Viewed screenshot]({sourcePath})"
                });
                chat.MessageCount = chat.Messages.Count;
                data.Chats.Add(chat);
            });
        }
        finally
        {
            File.Delete(sourcePath);
            if (downloadedPath is not null)
                File.Delete(downloadedPath);
        }
    }

    [Fact]
    public async Task ExplorerOptionPicturesComeFromThePcByOptionNeverByAddress()
    {
        var imageBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a2uoAAAAASUVORK5CYII=");
        var viewed = Path.Combine(Path.GetTempPath(), $"lumi-explorer-viewed-{Guid.NewGuid():N}.png");
        var unshown = Path.Combine(Path.GetTempPath(), $"lumi-explorer-unshown-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(viewed, imageBytes);
        File.WriteAllBytes(unshown, imageBytes);
        var answerId = Guid.NewGuid();
        var json = $$"""
            {"id":"stays","title":"Stays","items":[
              {"id":"viewed","label":"Viewed Stay","image":{{JsonSerializer.Serialize(viewed)}}},
              {"id":"unshown","label":"Unshown Stay","image":{{JsonSerializer.Serialize(unshown)}}},
              {"id":"linked","label":"Linked Stay","url":"https://stays.example/linked"},
              {"id":"plain","label":"Plain Stay"}]}
            """;
        var pagesAsked = new List<string>();
        var showedPreviews = StrataTheme.Controls.StrataInteractiveBlock.ShowsLinkPreviews;
        try
        {
            await RunAsync(async rig =>
            {
                await PairAsync(rig);
                var chat = Assert.Single(rig.DataStore.Data.Chats);
                Assert.True(rig.Client.SupportsExplorerPictures);

                // The phone names the option by the answer that shows it, and gets the picture the chat made showable.
                rig.Shell.Chat.Reset(chat.Id, chat.Title);
                var explorer = (StrataTheme.Controls.InteractiveExplorer)StrataTheme.Controls.InteractiveDefinition.Parse("explorer", json);
                var block = new StrataTheme.Controls.StrataInteractiveBlock
                {
                    Definition = explorer,
                    DataContext = new AssistantItemViewModel(new RemoteTranscriptItem { Id = answerId.ToString("N"), Text = "" })
                };
                Assert.Equal(imageBytes, await rig.Shell.LoadExplorerPictureAsync(block, explorer.Items[0], CancellationToken.None));

                // A local picture the chat never showed, an option without one, and options or blocks the answer
                // doesn't have bring nothing.
                Task<byte[]?> Picture(string blockId, string itemId) =>
                    rig.Client.DownloadExplorerPictureAsync(chat.Id, answerId, blockId, itemId, CancellationToken.None);
                Assert.Null(await Picture("stays", "unshown"));
                Assert.Null(await Picture("stays", "plain"));
                Assert.Null(await Picture("stays", "missing"));
                Assert.Null(await Picture("other", "viewed"));

                // An option without its own picture shows its link's preview, which the PC looks up only while
                // it shows previews itself.
                StrataTheme.Controls.StrataMarkdown.LinkPreviewReader = page =>
                {
                    lock (pagesAsked)
                        pagesAsked.Add(page.AbsoluteUri);
                    return Task.FromResult<string?>(null);
                };
                StrataTheme.Controls.StrataInteractiveBlock.ShowsLinkPreviews = false;
                Assert.Null(await Picture("stays", "linked"));
                lock (pagesAsked)
                    Assert.Empty(pagesAsked);
                StrataTheme.Controls.StrataInteractiveBlock.ShowsLinkPreviews = true;
                Assert.Null(await Picture("stays", "linked"));
                lock (pagesAsked)
                    Assert.Equal(["https://stays.example/linked"], pagesAsked);
            }, seed: data =>
            {
                var chat = new Chat { Title = "Explorer pictures" };
                chat.Messages.Add(new ChatMessage
                {
                    Role = "tool", ToolName = "view", ToolStatus = "Completed",
                    Content = JsonSerializer.Serialize(new { path = viewed })
                });
                chat.Messages.Add(new ChatMessage
                {
                    Id = answerId, Role = "assistant",
                    Content = "Here are the stays.\n\n```explorer\n" + json + "\n```"
                });
                chat.MessageCount = chat.Messages.Count;
                data.Chats.Add(chat);
            });
        }
        finally
        {
            StrataTheme.Controls.StrataMarkdown.LinkPreviewReader = null;
            StrataTheme.Controls.StrataInteractiveBlock.ShowsLinkPreviews = showedPreviews;
            File.Delete(viewed);
            File.Delete(unshown);
        }
    }

    [Fact]
    public async Task AnExplorerPictureRequestEndsWhenItsAnswerLeavesTheTranscript()
    {
        var answerId = Guid.NewGuid();
        const string json = """{"id":"stays","title":"Stays","items":[{"id":"slow","label":"Slow Stay","url":"https://stays.example/slow"}]}""";
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var showedPreviews = StrataTheme.Controls.StrataInteractiveBlock.ShowsLinkPreviews;
        try
        {
            await RunAsync(async rig =>
            {
                await PairAsync(rig);
                var chat = Assert.Single(rig.DataStore.Data.Chats);
                // The PC is still reading the option's page when the phone leaves the answer.
                StrataTheme.Controls.StrataInteractiveBlock.ShowsLinkPreviews = true;
                StrataTheme.Controls.StrataMarkdown.LinkPreviewReader = _ =>
                {
                    asked.TrySetResult();
                    return page.Task;
                };
                rig.Shell.Chat.Reset(chat.Id, chat.Title);
                var explorer = (StrataTheme.Controls.InteractiveExplorer)StrataTheme.Controls.InteractiveDefinition.Parse("explorer", json);
                var answer = new AssistantItemViewModel(new RemoteTranscriptItem { Id = answerId.ToString("N"), Text = "" });
                var block = new StrataTheme.Controls.StrataInteractiveBlock { Definition = explorer, DataContext = answer };
                var picture = rig.Shell.LoadExplorerPictureAsync(block, explorer.Items[0], CancellationToken.None);
                await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Leaving the chat disposes its answers, which frees the image slot the request held.
                answer.Dispose();
                Assert.Null(await picture.WaitAsync(TimeSpan.FromSeconds(5)));
                page.TrySetResult(null);
            }, seed: data =>
            {
                var chat = new Chat { Title = "Slow picture" };
                chat.Messages.Add(new ChatMessage
                {
                    Id = answerId, Role = "assistant",
                    Content = "Here is a stay.\n\n```explorer\n" + json + "\n```"
                });
                chat.MessageCount = chat.Messages.Count;
                data.Chats.Add(chat);
            });
        }
        finally
        {
            page.TrySetResult(null);
            StrataTheme.Controls.StrataMarkdown.LinkPreviewReader = null;
            StrataTheme.Controls.StrataInteractiveBlock.ShowsLinkPreviews = showedPreviews;
        }
    }

    [Fact]
    public Task TimedOutRetryWithTheSameRequestIdDoesNotDuplicateASteeredMessage() => RunAsync(async rig =>
    {
        var code = rig.Server.BeginPairing();
        var paired = await rig.Client.PairAsync(rig.BaseUrl, code, CancellationToken.None);
        Assert.True(paired.Ok, paired.Error);
        Assert.NotNull(await rig.Client.GetSnapshotAsync(CancellationToken.None));

        var chat = Assert.Single(rig.DataStore.Data.Chats);
        rig.Main.ChatVM.CurrentChat = chat;
        var runtimes = GetPrivateField<Dictionary<Guid, ChatRuntimeState>>(
            rig.Main.ChatVM,
            "_runtimeStates");
        runtimes[chat.Id] = new ChatRuntimeState
        {
            Chat = chat,
            IsBusy = true,
            TurnInProgress = true,
            IsStreaming = true
        };
        var command = new RemoteCommand(RemoteProtocol.Actions.SendMessage)
        {
            RequestId = Guid.NewGuid().ToString("N")
        }
            .With("chatId", chat.Id.ToString())
            .With("message", "only once")
            .With("steer", "true");

        await SendAndAbandonTrackedCommandAsync(rig, command);
        var retried = await rig.Client.SendCommandAsync(command, CancellationToken.None);
        var completedRetry = await rig.Client.SendCommandAsync(command, CancellationToken.None);

        Assert.True(retried.Ok, retried.Error);
        Assert.True(completedRetry.Ok, completedRetry.Error);
        Assert.Equal(command.RequestId, retried.RequestId);
        Assert.Equal(retried.ChatId, completedRetry.ChatId);
        Assert.Single(chat.Messages, message => message.Content == "only once");
    },
    seed: data =>
    {
        var chat = new Chat { Title = "Busy chat", UpdatedAt = DateTimeOffset.Now };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "initial" });
        chat.MessageCount = 1;
        data.Chats.Add(chat);
    });

    [Fact]
    public Task TimedOutNewChatRetryReturnsTheOriginalFailureWithoutCreatingAnotherBlankChat() =>
        RunAsync(async rig =>
        {
            var code = rig.Server.BeginPairing();
            var paired = await rig.Client.PairAsync(rig.BaseUrl, code, CancellationToken.None);
            Assert.True(paired.Ok, paired.Error);
            Assert.NotNull(await rig.Client.GetSnapshotAsync(CancellationToken.None));
            var command = new RemoteCommand(RemoteProtocol.Actions.SendMessage)
            {
                RequestId = Guid.NewGuid().ToString("N")
            }
                .With("newChat", "true")
                .With("message", "must stay private")
                .With("model", "gpt-5-mini");

            await SendAndAbandonTrackedCommandAsync(rig, command);
            var retried = await rig.Client.SendCommandAsync(command, CancellationToken.None);
            var completedRetry = await rig.Client.SendCommandAsync(command, CancellationToken.None);

            Assert.False(retried.Ok);
            Assert.False(completedRetry.Ok);
            Assert.NotNull(retried.ChatId);
            Assert.Equal(retried.ChatId, completedRetry.ChatId);
            Assert.Equal(command.RequestId, retried.RequestId);
            var chat = Assert.Single(rig.DataStore.Data.Chats);
            Assert.Equal(retried.ChatId, chat.Id);
            Assert.Empty(chat.Messages);
        },
        seed: data =>
        {
            data.Settings.UseBYOKOnly = true;
            data.Settings.PreferredModel = "gpt-5-mini";
        });

    [Fact]
    public Task PairedPhone_SeesTheDesktopChatsProjectsAndLibrary() => RunAsync(async rig =>
    {
        await PairAsync(rig);

        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Weekend plans"),
            "the desktop's chats to reach the phone");

        var chat = rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).First(c => c.Title == "Weekend plans");
        Assert.Equal("Lumi", chat.ProjectName);
        Assert.Equal("Let's go hiking this weekend.", chat.Preview);
        Assert.Equal("Adir", rig.Shell.UserName);
        Assert.Equal(Program.RemoteDeviceName, rig.Shell.HostName);

        rig.Shell.Library.Section = LibrarySection.Memories;
        Assert.DoesNotContain(rig.Shell.Library.Entries, e => e.Name == "Likes");
        rig.Shell.SelectPlace(MobilePlace.Customize);
        await WaitAsync(() =>
        {
            rig.Shell.Library.Section = LibrarySection.Memories;
            return rig.Shell.Library.Entries.Any(e => e.Name == "Likes");
        }, "library items to load on opening Customize");

        rig.Shell.Library.Section = LibrarySection.Skills;
        Assert.Contains(rig.Shell.Library.Entries, e => e.Name == "Document Creator");

        rig.Shell.Library.Section = LibrarySection.Memories;
        Assert.Contains(rig.Shell.Library.Entries, e => e.Name == "Likes");

        rig.Shell.Library.Section = LibrarySection.Projects;
        Assert.Contains(rig.Shell.Library.Entries, e => e.Name == "Lumi");
    },
    seed: data =>
    {
        var projectId = Guid.NewGuid();
        data.Projects.Add(new Project { Id = projectId, Name = "Lumi", Instructions = "Be great" });
        data.Skills.Add(new Skill { Id = Guid.NewGuid(), Name = "Document Creator", Content = "..." });
        data.Memories.Add(new Memory { Id = Guid.NewGuid(), Key = "Likes", Content = "burgers" });
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Weekend plans",
            ProjectId = projectId,
            UpdatedAt = DateTimeOffset.Now
        };
        chat.Messages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            Role = "assistant",
            Content = "Let's go hiking this weekend."
        });
        chat.MessageCount = chat.Messages.Count;
        data.Chats.Add(chat);
    });

    [Fact]
    public Task UncoveringTheDesktopChatAfterPairingLoadsItsFirstTranscript() => RunAsync(async rig =>
    {
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        rig.Shell.UpdateLayout(393, 852);
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.Chat.ChatId == chat.Id && rig.Shell.IsDrawerOverlay,
            "the first snapshot to select the covered desktop chat");
        Assert.Equal(0, rig.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Transcript));

        rig.Shell.IsDrawerOpen = false;
        await WaitAsync(() => !rig.Shell.Chat.IsLoading && rig.Shell.Chat.Turns.SelectMany(turn => turn.Items)
                .OfType<AssistantItemViewModel>().Any(answer => answer.Text == "Ready to read."),
            "revealing the selected chat to fetch and display its transcript");
    }, seed: data =>
    {
        var chat = new Chat { Title = "Already open on the PC" };
        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Ready to read." });
        data.Chats.Add(chat);
    });

    [Fact]
    public Task AdoptedChatCanBePinnedWithoutLoadingTheCollapsedDrawer() => RunAsync(async rig =>
    {
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        rig.Shell.UpdateLayout(1000, 852);
        rig.Shell.IsSidebarCollapsed = true;
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.Chat.ChatId == chat.Id && !rig.Shell.Chat.IsLoading,
            "the selected desktop chat to load without its drawer");
        Assert.Null(rig.Shell.ChatList.FindLoadedChat(chat.Id));
        Assert.True(rig.Shell.CanPinOpenChat);

        await rig.Shell.PinOpenChatCommand.ExecuteAsync(null);
        Assert.True(chat.IsPinned);
        Assert.Null(rig.Shell.ChatList.FindLoadedChat(chat.Id));
    }, seed: data => data.Chats.Add(new Chat { Title = "Pin from chat" }));

    [Fact]
    public Task NewChatRefreshesComposerChoicesChangedOnTheDesktop() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var chat = Assert.Single(rig.DataStore.Data.Chats);
        await WaitAsync(() => rig.Shell.ChatList.FindChat(chat.Id) is not null, "the phone's chat list");
        rig.Shell.ChatList.OpenChatCommand.Execute(rig.Shell.ChatList.FindChat(chat.Id));
        await WaitAsync(() => rig.Shell.Chat.ChatId == chat.Id && !rig.Shell.Chat.IsLoading, "the selected chat");

        rig.DataStore.Data.Skills.Add(new Skill { Name = "Added on the PC", Content = "A new skill." });
        await rig.DataStore.SaveAsync();
        rig.Shell.ChatList.NewChatCommand.Execute(null);

        await WaitAsync(() => !rig.Shell.Chat.HasChat &&
                rig.Shell.Chat.AvailableSkills.Any(skill => skill.Name == "Added on the PC"),
            "the new chat to offer the new skill without opening Customize");
    }, seed: data => data.Chats.Add(new Chat { Title = "Prior chat" }));

    [Fact]
    public Task OpeningAChatFromThePhoneRendersTheRealTranscript() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "History"),
            "the chat list to arrive");

        var item = rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).First(c => c.Title == "History");
        rig.Shell.ChatList.OpenChatCommand.Execute(item);

        await WaitAsync(() => rig.Shell.Chat.Turns.Count > 0, "the transcript to arrive");

        var items = rig.Shell.Chat.Turns[0].Items;
        Assert.Equal("What's the weather?", Assert.IsType<UserTurnItemViewModel>(items[0]).Text);
        Assert.Contains(
            items,
            i => i is StepCardViewModel { IconKey: TranscriptIcons.Search });
        Assert.Contains(items, i => i is AssistantItemViewModel a && a.Text == "It's sunny.");
    },
    seed: data =>
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "History", UpdatedAt = DateTimeOffset.Now };
        chat.Messages.Add(new ChatMessage { Id = Guid.NewGuid(), Role = "user", Content = "What's the weather?" });
        chat.Messages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            Role = "tool",
            Content = "sunny",
            ToolName = "web_search",
            ToolStatus = "Completed"
        });
        chat.Messages.Add(new ChatMessage { Id = Guid.NewGuid(), Role = "assistant", Content = "It's sunny." });
        chat.MessageCount = chat.Messages.Count;
        data.Chats.Add(chat);
    });

    [Theory]
    [InlineData(20)]
    [InlineData(200)]
    public Task OpeningToolHeavyHistoryLoadsRecentRepliesBeforeRequestingEarlierActivity(int turnCount) =>
        RunAsync(
            async rig =>
            {
                await PairAsync(rig);
                await WaitAsync(
                    () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats)
                        .Any(chat => chat.Title == "Work-heavy history"),
                    "the work-heavy chat to arrive");
                var item = rig.Shell.ChatList.Groups.SelectMany(group => group.Chats)
                    .Single(chat => chat.Title == "Work-heavy history");
                rig.Shell.ChatList.OpenChatCommand.Execute(item);
                // Like the load-earlier button and scrolling, paging waits until the phone has
                // confirmed the chat it read while subscribing.
                await WaitAsync(() => rig.Shell.Chat.CanNavigateTranscript && rig.Shell.Chat.Turns.Count == 16,
                    "the recent conversation to load");

                var chat = rig.Shell.Chat;
                Assert.Equal($"Prompt {turnCount - 16}", Assert.IsType<UserTurnItemViewModel>(chat.Turns[0].DisplayItems[0]).Text);
                Assert.Equal($"Answer {turnCount - 1}", Assert.IsType<AssistantItemViewModel>(chat.Turns[^1].DisplayItems[^1]).Text);
                Assert.True(chat.HasEarlierMessages);
                Assert.All(chat.Turns, turn => Assert.Equal(3, turn.DisplayItems.Count));
                var latestStart = chat.WindowStartMessageIndex;

                do
                {
                    var previousStart = chat.WindowStartMessageIndex;
                    await rig.Shell.LoadEarlierActivityCommand.ExecuteAsync(null);
                    await WaitAsync(() => !chat.IsLoading && !chat.IsLatestWindow, "earlier history to load");
                    Assert.Equal(previousStart, chat.WindowEndMessageIndex);
                    Assert.InRange(chat.WindowStartMessageIndex, 0, previousStart - 1);
                    Assert.NotEmpty(chat.Turns);
                    Assert.All(chat.Turns, turn => Assert.Equal(3, turn.DisplayItems.Count));
                    Assert.Equal(
                        rig.DataStore.Data.Chats[0].Messages[chat.WindowStartMessageIndex].Content,
                        Assert.IsType<UserTurnItemViewModel>(chat.Turns[0].DisplayItems[0]).Text);
                } while (chat.HasEarlierMessages);

                Assert.Equal(0, chat.WindowStartMessageIndex);
                Assert.False(chat.HasEarlierMessages);
                Assert.True(chat.HasLaterMessages);

                await rig.Shell.ReturnToLatestCommand.ExecuteAsync(null);
                await WaitAsync(() => !chat.IsLoading && chat.Turns.Count == 16, "recent history to return");
                Assert.Equal(latestStart, chat.WindowStartMessageIndex);
                Assert.True(chat.IsLatestWindow);
            },
            seed: data =>
            {
                var chat = new Chat
                {
                    Title = "Work-heavy history",
                    Messages = RemoteWorkTimelineTests.DenseHistory(turnCount),
                    UpdatedAt = DateTimeOffset.Now
                };
                chat.MessageCount = chat.Messages.Count;
                data.Chats.Add(chat);
            });

    [Fact]
    public Task PhoneCanCreateRenamePinAndDeleteChats() => RunAsync(async rig =>
    {
        await PairAsync(rig);

        // Creation is deferred to the first message on the phone; this drives the server path
        // directly. Not opened: opening spins up a Copilot session on the shared test instance,
        // which the next test would then wait behind.
        await rig.Shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat).With("open", "false"));
        await WaitAsync(() => rig.DataStore.Data.Chats.Count > 0, "the new chat to reach the desktop");

        var created = rig.DataStore.Data.Chats[0];

        await rig.Shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.RenameChat)
            .With("chatId", created.Id.ToString())
            .With("title", "Renamed from phone"));
        await WaitAsync(() => created.Title == "Renamed from phone", "the rename to apply");

        await rig.Shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.PinChat)
            .With("chatId", created.Id.ToString())
            .With("pinned", "true"));
        await WaitAsync(() => created.IsPinned, "the pin to apply");

        await rig.Shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.DeleteChat)
            .With("chatId", created.Id.ToString()));
        await WaitAsync(() => rig.DataStore.Data.Chats.Count == 0, "the delete to apply");
    });

    [Fact]
    public Task RemoteDeleteDoesNotConfirmAnotherChatsPendingWorktreeDialog() => RunAsync(async rig =>
    {
        var worktree = NewTempDir();
        try
        {
            Directory.CreateDirectory(worktree);
            var pending = new Chat
            {
                Id = Guid.NewGuid(),
                Title = "Pending dialog",
                WorktreePath = worktree,
                UpdatedAt = DateTimeOffset.Now
            };
            var remoteTarget = new Chat
            {
                Id = Guid.NewGuid(),
                Title = "Remote target",
                UpdatedAt = DateTimeOffset.Now
            };
            rig.DataStore.Data.Chats.AddRange([pending, remoteTarget]);
            rig.Main.RefreshChatList();
            rig.Main.DeleteChatCommand.Execute(pending);
            Assert.True(rig.Main.IsWorktreeDeleteDialogOpen);

            await PairAsync(rig);
            var deleted = await rig.Client.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.DeleteChat)
                    .With("chatId", remoteTarget.Id.ToString()),
                CancellationToken.None);

            Assert.True(deleted.Ok, deleted.Error);
            Assert.Contains(pending, rig.DataStore.Data.Chats);
            Assert.DoesNotContain(remoteTarget, rig.DataStore.Data.Chats);
            Assert.True(rig.Main.IsWorktreeDeleteDialogOpen);
            Assert.True(Directory.Exists(worktree));
        }
        finally
        {
            if (Directory.Exists(worktree))
                Directory.Delete(worktree, recursive: true);
        }
    });

    [Fact]
    public Task PhoneCanManageTheLibraryThroughTheRealFeatureManager() => RunAsync(async rig =>
    {
        await PairAsync(rig);

        rig.Shell.Library.Section = LibrarySection.Skills;
        rig.Shell.Library.BeginCreateCommand.Execute(null);
        rig.Shell.Library.EditName = "Phone skill";
        rig.Shell.Library.EditDescription = "Made from a phone";
        rig.Shell.Library.EditBody = "Do the thing.";
        await rig.Shell.Library.SaveCommand.ExecuteAsync(null);

        await WaitAsync(() => rig.DataStore.Data.Skills.Any(s => s.Name == "Phone skill"),
            "the skill to be created on the desktop");

        Assert.Equal("Do the thing.", rig.DataStore.Data.Skills.First(s => s.Name == "Phone skill").Content);

        // And the change must come back down to the phone without a manual refresh.
        await WaitAsync(() => rig.Shell.Library.Entries.Any(e => e.Name == "Phone skill"),
            "the new skill to be pushed back to the phone");

        await rig.Shell.Library.DeleteCommand.ExecuteAsync(
            rig.Shell.Library.Entries.First(e => e.Name == "Phone skill"));
        Assert.True(rig.Shell.Library.IsConfirmingDelete);
        Assert.Contains(rig.DataStore.Data.Skills, skill => skill.Name == "Phone skill");
        await rig.Shell.Library.ConfirmDeleteActionEntryCommand.ExecuteAsync(null);

        await WaitAsync(() => rig.DataStore.Data.Skills.All(s => s.Name != "Phone skill"),
            "the skill to be deleted on the desktop");
    });

    [Fact]
    public Task ExistingLongLibraryContentIsNeverReplacedByItsMobileProjection() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        rig.Shell.Library.Section = LibrarySection.Skills;
        await WaitAsync(
            () => rig.Shell.Library.Entries.Any(item => item.Name == "Long mobile skill"),
            "the long skill to arrive on the phone");
        var entry = rig.Shell.Library.Entries.Single(item => item.Name == "Long mobile skill");

        await rig.Shell.Library.BeginEditCommand.ExecuteAsync(entry);
        Assert.EndsWith("FULL-SUFFIX", rig.Shell.Library.EditBody, StringComparison.Ordinal);
        rig.Shell.Library.EditName = "Renamed long mobile skill";
        await rig.Shell.Library.SaveCommand.ExecuteAsync(null);

        var saved = rig.DataStore.Data.Skills.Single(skill => skill.Id.ToString() == entry.Identifier);
        Assert.Equal("Renamed long mobile skill", saved.Name);
        Assert.EndsWith("FULL-SUFFIX", saved.Content, StringComparison.Ordinal);
    }, data =>
    {
        data.Skills.Add(new Skill
        {
            Name = "Long mobile skill",
            Description = "Full detail regression",
            Content = new string('x', 12 * 1024) + "FULL-SUFFIX"
        });
    });

    [Fact]
    public Task LibraryEditsFromThePhoneArePushedBackThroughDedicatedLibraryFrames() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        rig.Shell.Page = MobilePage.Library;
        await WaitAsync(
            () => rig.Server.EventHub?.HasLibrarySubscriber() == true,
            "the Library view subscription to reach the desktop");

        // Record the dedicated frame. Asserting only on Library.Entries is not enough: a separate
        // catalog snapshot or reconnect can also carry the library and make a broken push look live.
        var libraryFrames = 0;
        rig.Client.FrameReceived += frame =>
        {
            if (frame.Event == RemoteProtocol.Events.Library)
                Interlocked.Increment(ref libraryFrames);
        };

        rig.Shell.Library.Section = LibrarySection.Projects;
        rig.Shell.Library.BeginCreateCommand.Execute(null);
        rig.Shell.Library.EditName = "Phone Made Project";
        rig.Shell.Library.EditBody = "Created from the phone.";
        await rig.Shell.Library.SaveCommand.ExecuteAsync(null);

        await WaitAsync(() => rig.DataStore.Data.Projects.Any(p => p.Name == "Phone Made Project"),
            "the project to be created on the desktop");

        // The regression: the desktop only announced library changes when the *agent* edited a
        // feature, so a phone edit updated the desktop and the file on disk while every connected
        // phone — including the one that made the edit — kept rendering an empty list.
        await WaitAsync(() => Volatile.Read(ref libraryFrames) > 0,
            "the desktop to broadcast a library event after the phone's edit");

        await WaitAsync(() => rig.Shell.Library.Entries.Any(e => e.Name == "Phone Made Project"),
            "the new project to be pushed back to the phone");

        await rig.Shell.Library.DeleteCommand.ExecuteAsync(
            rig.Shell.Library.Entries.First(e => e.Name == "Phone Made Project"));
        Assert.True(rig.Shell.Library.IsConfirmingDelete);
        Assert.Contains(rig.DataStore.Data.Projects, project => project.Name == "Phone Made Project");
        await rig.Shell.Library.ConfirmDeleteActionEntryCommand.ExecuteAsync(null);

        // The delete may coalesce into the full-catalog resync started by the create frame. The
        // original regression is still pinned above (at least one dedicated library frame must
        // leave the desktop); final state is authoritative regardless of which update arrives last.
        await WaitAsync(() => rig.Shell.Library.Entries.All(e => e.Name != "Phone Made Project"),
            "the delete to be pushed back to the phone");
    });

    [Fact]
    public Task LibraryEditsMadeOnTheDesktopReachThePhoneLive() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        rig.Shell.Page = MobilePage.Library;
        await WaitAsync(
            () => rig.Server.EventHub?.HasLibrarySubscriber() == true,
            "the Library view subscription to reach the desktop");

        var libraryFrames = 0;
        rig.Client.FrameReceived += frame =>
        {
            if (frame.Event == RemoteProtocol.Events.Library)
                Interlocked.Increment(ref libraryFrames);
        };

        var framesBefore = await SettleAsync(() => Volatile.Read(ref libraryFrames));

        rig.Shell.Library.Section = LibrarySection.Projects;

        // The mirror image of the phone-edit regression: a desktop CRUD page (Projects, Skills,
        // Lumis, Memories, MCP servers…) just mutates AppData and calls DataStore.SaveAsync. It
        // raises neither FeatureManagementStateChanged nor anything the router sees, so the phone
        // used to keep rendering the pre-edit list until the user reconnected it.
        rig.DataStore.Data.Projects.Add(new Project { Name = "Desktop Made Project", Instructions = "Typed on the PC." });
        await rig.DataStore.SaveAsync();

        await WaitAsync(() => Volatile.Read(ref libraryFrames) > framesBefore,
            "the desktop to broadcast a library event after its own edit");

        await WaitAsync(() => rig.Shell.Library.Entries.Any(e => e.Name == "Desktop Made Project"),
            "the desktop's new project to reach the phone");
    });

    [Fact]
    public Task DesktopChangesArePushedToThePhoneLive() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        rig.Shell.IsDrawerOpen = true;
        await WaitAsync(
            () => rig.Server.EventHub?.HasChatListSubscriber() == true,
            "the visible chat-list subscription to reach the desktop");

        // A chat created on the PC appears live while the chat list is actually visible.
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Typed on the PC", UpdatedAt = DateTimeOffset.Now };
        rig.DataStore.Data.Chats.Add(chat);
        rig.DataStore.MarkChatChanged(chat);
        rig.Main.RefreshChatList();

        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Typed on the PC"),
            "the desktop's new chat to reach the phone");
    });

    [Fact]
    public Task VisibleChatListTracksRunningStartAndCompletion() => RunAsync(async rig =>
    {
        var chat = rig.DataStore.Data.Chats.Single(candidate => candidate.Title == "Running row");
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        rig.Shell.IsDrawerOpen = true;
        await WaitAsync(
            () => rig.Server.EventHub?.HasChatListSubscriber() == true,
            "the visible chat-list subscription to reach the desktop");
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats)
                .Any(item => item.Id == chat.Id),
            "the running-row chat to reach the phone");
        await rig.Main.OpenChatByIdAsync(chat.Id);

        var runtimeStates = (Dictionary<Guid, ChatRuntimeState>)typeof(ChatViewModel)
            .GetField("_runtimeStates", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(rig.Main.ChatVM)!;
        var runtime = new ChatRuntimeState { Chat = chat };
        runtime.IsBusy = true;
        runtimeStates[chat.Id] = runtime;
        rig.Main.ChatVM.IsBusy = true;
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats)
                .Single(item => item.Id == chat.Id).IsRunning,
            "the row to show running");

        runtime.IsBusy = false;
        rig.Main.ChatVM.IsBusy = false;
        await WaitAsync(
            () => !rig.Shell.ChatList.Groups.SelectMany(group => group.Chats)
                .Single(item => item.Id == chat.Id).IsRunning,
            "the row to clear running");
    }, data =>
    {
        data.Chats.Add(new Chat
        {
            Title = "Running row",
            UpdatedAt = DateTimeOffset.Now
        });
    });

    [Fact]
    public Task DesktopTranscriptChangesReachTheOpenChatOnThePhone() => RunAsync(async rig =>
    {
        // Regression: the hub broadcast a transcript-invalidated object while the phone parsed the
        // payload as a bare GUID, so the refetch never fired. A phone watching a live chat showed an
        // empty transcript and a stuck "Thinking…" while the PC finished the turn normally.
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        await WaitAsync(
            () => rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).Any(c => c.Title == "Live turn"),
            "the chat list to arrive");

        var chat = rig.DataStore.Data.Chats.First(c => c.Title == "Live turn");
        Assert.True(await rig.Main.OpenChatByIdAsync(chat.Id));
        rig.Shell.ChatList.OpenChatCommand.Execute(
            rig.Shell.ChatList.Groups.SelectMany(g => g.Chats).First(c => c.Title == "Live turn"));

        await WaitAsync(() => rig.Shell.Chat.ChatId == chat.Id, "the chat to open on the phone");
        await WaitAsync(() => rig.Shell.Chat.Turns.Count > 0, "the initial transcript to arrive");
        Assert.DoesNotContain(
            rig.Shell.Chat.Turns.SelectMany(t => t.Items),
            i => i is AssistantItemViewModel { Text: "PHONE_E2E_OK" });

        // Watch the wire as well as the UI: an invalidation that never leaves the desktop and one the
        // phone drops are different bugs, and asserting only on the rendered transcript hides which.
        var invalidations = 0;
        rig.Client.FrameReceived += frame =>
        {
            if (frame.Event == RemoteProtocol.Events.TranscriptInvalidated)
                Interlocked.Increment(ref invalidations);
        };

        // Opening a chat legitimately invalidates once. Let that settle, otherwise the in-flight
        // event is miscounted as the reply's and the assertion passes even when live push is dead.
        var before = await SettleAsync(() => Volatile.Read(ref invalidations));

        // The desktop finishes the turn the way a real reply lands: into the model and into the
        // ChatViewModel collection the desktop renders from.
        var reply = new ChatMessage { Id = Guid.NewGuid(), Role = "assistant", Content = "PHONE_E2E_OK" };
        chat.Messages.Add(reply);
        chat.MessageCount = chat.Messages.Count;
        rig.Main.ChatVM.Messages.Add(new ChatMessageViewModel(reply));

        await WaitAsync(() => Volatile.Read(ref invalidations) > before,
            "the desktop to broadcast a transcript invalidation for the new reply");

        await WaitAsync(
            () => rig.Shell.Chat.Turns.SelectMany(t => t.Items)
                .Any(i => i is AssistantItemViewModel { Text: "PHONE_E2E_OK" }),
            "the desktop's reply to reach the phone's open transcript");
    },
    seed: data =>
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Live turn", UpdatedAt = DateTimeOffset.Now };
        chat.Messages.Add(new ChatMessage { Id = Guid.NewGuid(), Role = "user", Content = "Reply with exactly: PHONE_E2E_OK" });
        chat.MessageCount = chat.Messages.Count;
        data.Chats.Add(chat);
    });

    /// <summary>
    /// The card of a chat My Lumi started follows that chat on a phone that shows only My Lumi. The phone reads its
    /// transcript again when that chat stands differently, and for no other chat.
    /// </summary>
    [Fact]
    public Task MyLumisCardFollowsItsChatOnAPhoneThatShowsNoList() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
        var chats = rig.DataStore.Data.Chats;
        var (companion, work, other) = (chats[0], chats[1], chats[2]);
        rig.Shell.OpenLinkedChat(companion.Id);
        CompanionChatCardItemViewModel? Card() =>
            rig.Shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<CompanionChatCardItemViewModel>().SingleOrDefault();
        int Asked() => rig.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Transcript);
        // Its chat was called something else when Lumi started it.
        await WaitAsync(() => Card()?.LinkedChat is { Title: "Parser", ListState: ChatListState.Idle }, "the card");
        await WaitAsync(() => rig.Server.EventHub?.HasChatSubscriber(companion.Id) == true, "the phone's subscription");
        Assert.False(rig.Shell.IsDrawerVisible);
        var asked = await SettleAsync(Asked);

        other.IsRunning = true;
        await Task.Delay(500);
        Assert.Equal(asked, Asked());

        work.IsRunning = true;
        await WaitAsync(() => Card()?.LinkedChat?.ListState == ChatListState.Working, "it to be at work");
        work.IsRunning = false;
        work.HasUnreadMessages = true;
        await WaitAsync(() => Card()?.LinkedChat?.ListState == ChatListState.Unread, "its reply");
        Assert.InRange(Asked() - asked, 2, 4);

        await rig.Main.DeleteChatCommand.ExecuteAsync(work);
        await WaitAsync(() => Card() is { LinkedChat: null, FallbackTitle: "Speed the parser up" }, "it to be gone");
    },
    seed: data =>
    {
        var work = new Chat { Title = "Parser" };
        var companion = new Chat
        {
            Title = "Nova", IsCompanion = true, UpdatedAt = DateTimeOffset.Now,
            Messages =
            [
                new ChatMessage { Role = "user", Content = "speed the parser up?" },
                new ChatMessage
                {
                    Role = "tool", ToolName = "manage_chats", ToolCallId = "start", ToolStatus = "Completed", Content = "{}",
                    LinkedChatId = work.Id, LinkedChatTitle = "Speed the parser up"
                },
                new ChatMessage { Role = "assistant", Content = "On it" }
            ]
        };
        companion.MessageCount = companion.Messages.Count;
        data.Chats.AddRange([companion, work, new Chat { Title = "Something else" }]);
        data.Settings.MyLumi = new MyLumiSettings { Enabled = true, ChatId = companion.Id, Name = "Nova" };
    });

    [Fact]
    public Task ForgettingThePhoneOnTheDesktopRevokesItsAccess() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        Assert.NotNull(await rig.Client.GetSnapshotAsync(CancellationToken.None));

        // Revoke on the desktop, the way Settings does.
        var device = Assert.Single(rig.DataStore.Data.Settings.RemotePairedDevices);
        Assert.True(await rig.Server.RevokeDeviceAsync(device.DeviceId));

        Assert.Empty(rig.DataStore.Data.Settings.RemotePairedDevices);
        Assert.Null(await rig.Client.GetSnapshotAsync(CancellationToken.None));
    });

    [Fact]
    public Task RevokedDeviceCannotRegisterAnEventStreamFromStaleAuthorization() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var staleDevice = Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
        Assert.True(await rig.Server.RevokeDeviceAsync(staleDevice.DeviceId));

        using var hub = new RemoteEventHub(rig.DataStore, rig.Main, () => []);
        var client = await rig.Server.TryRegisterEventClientAsync(
            hub,
            Stream.Null,
            staleDevice,
            new RemoteEventFrame(RemoteProtocol.Events.Snapshot, "{}"),
            new IPEndPoint(IPAddress.Loopback, 50000),
            new IPEndPoint(IPAddress.Loopback, rig.Server.Port),
            CancellationToken.None);

        client?.Dispose();
        Assert.Null(client);
    });

    [Fact]
    public Task PendingLanEventStreamCannotRegisterAfterLanAccessIsDisabled() => RunAsync(async rig =>
    {
        await PairAsync(rig);
        var device = Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
        rig.DataStore.Data.Settings.RemoteAllowInsecureLan = true;
        rig.DataStore.Data.Settings.RemoteAllowInsecureLan = false;

        using var hub = new RemoteEventHub(rig.DataStore, rig.Main, () => []);
        var client = await rig.Server.TryRegisterEventClientAsync(
            hub,
            Stream.Null,
            device,
            new RemoteEventFrame(RemoteProtocol.Events.Snapshot, "{}"),
            new IPEndPoint(IPAddress.Parse("192.168.1.25"), 50000),
            new IPEndPoint(IPAddress.Parse("192.168.1.10"), rig.Server.Port),
            CancellationToken.None);

        client?.Dispose();
        Assert.Null(client);
    });

    [Fact]
    public Task PhoneCanRevokeItsOwnLongLivedToken() => RunAsync(async rig =>
    {
        await PairAsync(rig);

        var result = await rig.Client.SendCommandAsync(
            new RemoteCommand(RemoteProtocol.Actions.RevokeDevice),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Empty(rig.DataStore.Data.Settings.RemotePairedDevices);
        Assert.Null(await rig.Client.GetSnapshotAsync(CancellationToken.None));
    });

    [Fact]
    public Task MultipleSettingsViewModelsReflectTheSharedRemoteServer() => RunAsync(async rig =>
    {
        using var secondary = new MainViewModel(
            rig.DataStore,
            TestCopilot.Shared,
            new UpdateService(),
            initializeCopilotOnStartup: false);
        secondary.SettingsVM.AttachRemoteServer(rig.Server);

        Assert.True(secondary.SettingsVM.RemoteAccessEnabled);
        Assert.Equal(Loc.Get("Remote_WaitingForConnection"), secondary.SettingsVM.RemoteStatusText);

        rig.Main.SettingsVM.DeviceNetwork = RemoteNetwork.LocalNetwork;
        await WaitAsync(
            () => secondary.SettingsVM.DeviceNetwork == RemoteNetwork.LocalNetwork
                  && secondary.SettingsVM.RemoteStatusText.Contains("Listening", StringComparison.Ordinal),
            "the shared local-network transport selection");
    });

    [Fact]
    public Task ReconnectingWithAStoredTokenSkipsPairing() => RunAsync(async rig =>
    {
        await PairAsync(rig);

        var hello = await rig.Client.HelloAsync(rig.BaseUrl, CancellationToken.None);

        Assert.NotNull(hello);
        Assert.True(hello!.IsPaired);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task APhonesNewChatOffersAnAgentsModelsThatNobodyLookedAtHere(bool connectsOnIt) => RunAsync(async rig =>
    {
        Assert.DoesNotContain("agent:local:pro", rig.Main.ChatVM.NewChatModels);
        await PairAsync(rig);
        await WaitAsync(() => rig.Shell.Chat.ModelOptions.Any(option => option.Label == "Local"), "the agent to reach the phone");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var connects = new HttpRequestMessage(HttpMethod.Get, rig.BaseUrl + RemoteProtocol.Routes.Events + "?scoped=true&launchpad=true");
        connects.Headers.Add(RemoteProtocol.DeviceIdHeader, rig.Client.DeviceId);
        connects.Headers.Add(RemoteProtocol.DeviceTokenHeader, rig.Client.Token);
        if (connectsOnIt)
            (await http.SendAsync(connects, HttpCompletionOption.ResponseHeadersRead)).EnsureSuccessStatusCode();
        else
            rig.Shell.CloseDrawerCommand.Execute(null);
        await WaitAsync(() => rig.Shell.Chat.ModelOptions.Any(option => option.Label == "Pro"), "the agent's models to reach the phone");
        Assert.DoesNotContain(rig.Shell.Chat.ModelOptions, option => option.Label == "Local");
    }, agent: new AgentRuntime("local", "Local", new Lumi.Services.Acp.AcpAgentService("must-not-start") { Catalog = AcpAgentTests.ProCatalog() }));

    [Fact]
    public Task PhoneChatDefaultsDiscoverNamedAgentModelsWithoutOpeningANewChat()
    {
        var models = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Lumi.Services.Acp.AcpAgentService("must-not-start") { Catalog = AcpAgentTests.ProCatalog(models.Task) };
        return RunAsync(async rig =>
        {
            await PairAsync(rig);
            var phone = rig.Shell;
            await WaitAsync(() => phone.HasChatDefaultModels, "the default model catalog");
            phone.SelectPlace(MobilePlace.Settings);
            phone.OpenSettingsSectionCommand.Execute(nameof(SettingsSection.ChatDefaults));
            long SnapshotBytes() => rig.Client.Stats.Snapshot().Requests.GetValueOrDefault(RemoteProtocol.Routes.Snapshot).Bytes;
            var before = SnapshotBytes();
            phone.OpenChatDefaultPickerCommand.Execute(RemoteProtocol.ChatDefaults.Model);
            Assert.Contains(phone.ChatDefaultChoices, choice => choice.Value == "agent:local");
            phone.ChatDefaultSearch = "Pro";
            // The catalog arrives after the response, just as it does when a CLI has to start.
            await WaitAsync(() => SnapshotBytes() > before, "the initial snapshot");
            models.SetResult();
            await WaitAsync(() => phone.ChatDefaultChoices.Any(choice => choice.Value == "agent:local:pro"), "the open sheet to show the agent's models");
            Assert.Equal("Pro", phone.ChatDefaultSearch);
            await phone.PickChatDefaultCommand.ExecuteAsync(Assert.Single(phone.ChatDefaultChoices, choice => choice.Value == "agent:local:pro"));
            Assert.Equal("agent:local:pro", rig.Main.SettingsVM.DefaultModel);
        }, agent: new AgentRuntime("local", "Local", service));
    }

    [Fact]
    public Task IdleWebKitStreamFollowsTheSnapshotWithAPing() => RunAsync(async rig =>
    {
        var pair = await rig.Client.PairAsync(rig.BaseUrl, rig.Server.BeginPairing(), default);
        Assert.True(pair.Ok, pair.Error);
        using var http = new HttpClient(new HttpClientHandler
        {
            UseProxy = false, AutomaticDecompression = DecompressionMethods.GZip
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, rig.BaseUrl + RemoteProtocol.Routes.Events);
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (iPhone) AppleWebKit/605.1.15 Mobile/15E148 Safari/604.1");
        request.Headers.Add(RemoteProtocol.DeviceIdHeader, rig.Client.DeviceId);
        request.Headers.Add(RemoteProtocol.DeviceTokenHeader, pair.Token);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
        var frames = new RemoteEventFrame.Reader();
        var events = new List<string>();
        while (events.Count < 2 && await reader.ReadLineAsync(deadline.Token) is { } line)
            if (frames.Push(line) is { } frame)
                events.Add(frame.Event);
        Assert.Equal([RemoteProtocol.Events.Snapshot, RemoteProtocol.Events.Ping], events);
    });

    [Fact]
    public Task DesktopCopilotStateDoesNotClobberThePhonesLinkState() => RunAsync(async rig =>
    {
        await PairAsync(rig);

        // The link must come up and STAY up. It previously died on the first snapshot, because the
        // snapshot's IsConnected (the desktop's own Copilot session) was assigned straight onto the
        // shell's IsConnected (the phone-to-desktop link), so the phone showed itself as offline.
        await WaitAsync(() => rig.Shell.IsConnected, "the phone's link to report connected");

        // Force the exact overwrite that used to break it, with the desktop reporting NOT ready.
        rig.Main.IsConnected = false;
        await rig.Shell.RefreshSnapshotAsync();
        await WaitAsync(() => !rig.Shell.IsHostReady, "the desktop's own state to reach the phone");

        Assert.True(rig.Shell.IsConnected, "a not-ready desktop must not tear down the phone's link");
        Assert.False(rig.Shell.IsLive, "IsLive must require both the link and a ready desktop");

        rig.Main.IsConnected = true;
        await rig.Shell.RefreshSnapshotAsync();
        await WaitAsync(() => rig.Shell.IsLive, "the phone to go live once the desktop is ready");
    });

    [Fact]
    public Task GitReadRoutes_RequireAuthExplicitChatAndGet_AndRejectStaleScope() => RunAsync(async rig =>
    {
        var chat = new Chat { Title = "Git scope without project" };
        rig.DataStore.Data.Chats.Add(chat);
        using var http = new HttpClient();
        using (var unauthorized = await http.GetAsync(rig.BaseUrl + RemoteProtocol.Routes.GitChanges))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        await PairAsync(rig);
        Assert.True(rig.Client.SupportsGitChanges);
        http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceTokenHeader, rig.Client.Token);
        http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceIdHeader, rig.Client.DeviceId);
        using (var missing = await http.GetAsync(rig.BaseUrl + RemoteProtocol.Routes.GitChanges))
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using (var unknown = await http.GetAsync(rig.BaseUrl + RemoteProtocol.Routes.GitChanges + "?chatId=" + Guid.NewGuid()))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using (var post = await http.PostAsync(rig.BaseUrl + RemoteProtocol.Routes.GitChanges + "?chatId=" + chat.Id, null))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        var changes = await rig.Client.GetGitChangesAsync(chat.Id, null, CancellationToken.None);
        Assert.NotNull(changes);
        Assert.Equal(chat.Id, changes.ChatId);
        Assert.False(changes.IsRepository);
        using (var stale = await http.GetAsync(rig.BaseUrl + RemoteProtocol.Routes.GitDiff
            + $"?chatId={chat.Id}&scopeId=stale&path=file.txt"))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    });

    [Fact]
    public Task GitReadRoutes_ReturnRealDiffAndValidateListedPaths() => RunAsync(async rig =>
    {
        using var repo = new RemoteGitChangesTests.Repository();
        await repo.Git("init");
        File.WriteAllText(repo.File("phone file.txt"), "actual file contents\n");
        var project = new Project { Name = "Read-only test", WorkingDirectory = repo.Path };
        var chat = new Chat { Title = "Repository chat", ProjectId = project.Id };
        rig.DataStore.Data.Projects.Add(project);
        rig.DataStore.Data.Chats.Add(chat);
        await PairAsync(rig);
        var changes = await rig.Client.GetGitChangesAsync(chat.Id, null, CancellationToken.None);
        Assert.NotNull(changes);
        Assert.Equal("phone file.txt", Assert.Single(changes.Files).Path);
        var diff = await rig.Client.GetGitDiffAsync(
            chat.Id, null, changes.ScopeId, "phone file.txt", CancellationToken.None);
        Assert.NotNull(diff);
        Assert.Contains("+actual file contents", diff.UnifiedDiff);

        // A new chat isn't there yet, so it names its project.
        var ofProject = (await rig.Client.GetGitChangesAsync(Guid.Empty, project.Id, CancellationToken.None))!;
        Assert.Equal("phone file.txt", Assert.Single(ofProject.Files).Path);
        Assert.Contains("+actual file contents", (await rig.Client.GetGitDiffAsync(
            Guid.Empty, project.Id, ofProject.ScopeId, "phone file.txt", CancellationToken.None))!.UnifiedDiff);
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceTokenHeader, rig.Client.Token);
        http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceIdHeader, rig.Client.DeviceId);
        var route = rig.BaseUrl + RemoteProtocol.Routes.GitDiff
            + $"?chatId={chat.Id}&scopeId={changes.ScopeId}&path=";
        using (var unsafePath = await http.GetAsync(route + Uri.EscapeDataString("../outside.txt")))
            Assert.Equal(HttpStatusCode.BadRequest, unsafePath.StatusCode);
        using (var missing = await http.GetAsync(route + "not-listed.txt"))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        File.Delete(repo.File("phone file.txt"));
        using (var removed = await http.GetAsync(route + Uri.EscapeDataString("phone file.txt")))
            Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
    });

    private static async Task SendAndAbandonTrackedCommandAsync(Rig rig, RemoteCommand command)
    {
        Assert.NotNull(rig.Client.Token);
        Assert.NotNull(command.RequestId);
        command.ProtocolVersion = RemoteProtocol.Version;
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            rig.BaseUrl + RemoteProtocol.Routes.Command)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(command, RemoteJsonContext.Default.RemoteCommand),
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.TryAddWithoutValidation(RemoteProtocol.DeviceTokenHeader, rig.Client.Token);
        request.Headers.TryAddWithoutValidation(RemoteProtocol.DeviceIdHeader, rig.Client.DeviceId);
        using var deadline = new CancellationTokenSource();
        var responseTask = http.SendAsync(request, deadline.Token);

        Assert.True(
            SpinWait.SpinUntil(
                () => rig.Server.HasTrackedCommandRequest(rig.Client.DeviceId, command.RequestId),
                TimeSpan.FromSeconds(3)),
            "The server did not register the command before the simulated client deadline.");

        // Keep the UI thread blocked until the finite request deadline wins. The server command is
        // already registered but cannot execute until this method yields back to the dispatcher.
        deadline.CancelAfter(TimeSpan.FromMilliseconds(50));
        Thread.Sleep(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var response = await responseTask;
        });
    }

    private static T GetPrivateField<T>(object target, string name) where T : class =>
        Assert.IsType<T>(
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target));

    // ── Phone notifications ─────────────────────────────────────────────────────────────────
    //
    // The desktop's own notification moments travel to a phone's notification stream only while the
    // user is away from the PC, and come down again once dealt with anywhere.

    private static readonly Guid NotifiedChatId = Guid.Parse("8a0f6c4e-5d0a-4c55-9c93-1f0b2a7d4e61");

    private static void SeedNotifiedChat(AppData data)
    {
        data.Chats.Add(new Chat
        {
            Id = NotifiedChatId,
            Title = "Trip plan",
            UpdatedAt = DateTimeOffset.Now
        });
        // These tests raise replies by hand, so no suggestions would come for a reply to wait for
        // (PhoneNotificationSuggestionTests covers that wait).
        data.Settings.SuggestFollowUps = false;
    }

    private sealed class FakePresence : IDesktopPresenceProbe
    {
        public DesktopPresenceState State { get; set; } = new(TimeSpan.Zero, false);

        public DesktopPresenceState Read() => State;

        public void Away() => State = new DesktopPresenceState(TimeSpan.FromHours(1), false);
    }

    private sealed class RecordingPresenter : IPhoneNotificationPresenter
    {
        private readonly object _gate = new();
        private readonly List<(RemoteNotification Notification, bool Alert)> _shown = [];
        private readonly List<string> _dismissed = [];

        public IReadOnlyList<(RemoteNotification Notification, bool Alert)> Shown
        {
            get { lock (_gate) return [.. _shown]; }
        }

        public IReadOnlyList<string> Dismissed
        {
            get { lock (_gate) return [.. _dismissed]; }
        }

        public void Show(RemoteNotification notification, bool alert)
        {
            lock (_gate)
                _shown.Add((notification, alert));
        }

        public void Dismiss(IReadOnlyCollection<string> ids)
        {
            lock (_gate)
                _dismissed.AddRange(ids);
        }

        public void LinkStateChanged(PhoneNotificationLinkState state)
        {
        }
    }

    private sealed class PhoneListener(PhoneNotificationListener listener, LumiRemoteClient client) : IAsyncDisposable
    {
        public PhoneNotificationListener Listener => listener;

        public async ValueTask DisposeAsync()
        {
            await listener.StopAsync();
            await client.DisposeAsync();
        }
    }

    /// <summary>The phone's notification stream, on its own client, as the Android service holds it.</summary>
    private static async Task<PhoneListener> ListenForNotificationsAsync(
        Rig rig,
        RecordingPresenter presenter,
        PhoneNotificationLedger? ledger = null)
    {
        var client = new LumiRemoteClient(rig.Client.DeviceId, "Test Phone");
        client.Configure(rig.BaseUrl, rig.Client.Token);
        var listener = new PhoneNotificationListener(client, presenter, ledger ?? new PhoneNotificationLedger(null));
        listener.Start();
        await WaitAsync(
            () => listener.State == PhoneNotificationLinkState.Connected
                  && rig.Server.NotificationDeviceIds.Contains(rig.Client.DeviceId),
            "the phone's notification stream to open");
        return new PhoneListener(listener, client);
    }

    [Fact]
    public Task AReplyReachesThePhoneOnlyOnceTheUserIsAwayAndComesDownWhenRead()
    {
        var presence = new FakePresence();
        return RunAsync(async rig =>
        {
            await PairAsync(rig);
            var presenter = new RecordingPresenter();
            await using var phone = await ListenForNotificationsAsync(rig, presenter);
            var chat = rig.DataStore.Data.Chats.Single(candidate => candidate.Id == NotifiedChatId);

            // The reply finishes while the user is at the PC: the phone stays quiet.
            chat.HasUnreadMessages = true;
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Reply, "**Done.** Three hotels fit the budget."));
            await Task.Delay(300);
            Assert.Empty(presenter.Shown);
            Assert.Equal(1, rig.Server.PhoneNotifications.WaitingCount);

            // The user walks away without having read it: the phone hears about it then.
            presence.Away();
            rig.Server.PhoneNotifications.Evaluate();
            await WaitAsync(() => presenter.Shown.Count == 1, "the reply to reach the phone");
            var (notification, alert) = presenter.Shown[0];
            Assert.True(alert);
            Assert.Equal(RemoteProtocol.NotificationKinds.Reply, notification.Kind);
            Assert.Equal(NotifiedChatId, notification.ChatId);
            Assert.Equal("Trip plan", notification.ChatTitle);
            Assert.Equal("Done. Three hotels fit the budget.", notification.Text);

            // Reading the chat anywhere takes it down on the phone.
            chat.HasUnreadMessages = false;
            await WaitAsync(() => presenter.Dismissed.Contains(notification.Id), "the read reply to come down");
            Assert.Empty(rig.Server.PhoneNotifications.Delivered);
        }, seed: SeedNotifiedChat, presence: presence);
    }

    [Fact]
    public Task AFinishedReplyReachesThePhoneWithItsSuggestions()
    {
        var presence = new FakePresence();
        presence.Away();
        return RunAsync(async rig =>
        {
            await PairAsync(rig);
            var presenter = new RecordingPresenter();
            await using var phone = await ListenForNotificationsAsync(rig, presenter);

            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Reply, "Three hotels fit. Want me to book the Dan?"));
            await Task.Delay(300);
            Assert.Empty(presenter.Shown);

            rig.Main.ChatEvents.PublishSuggestions(NotifiedChatId, ["Book the Dan", "Compare prices"]);
            await WaitAsync(() => presenter.Shown.Count == 1, "the reply to reach the phone with its suggestions");
            Assert.Equal(["Book the Dan", "Compare prices"], presenter.Shown[0].Notification.Suggestions);
        }, seed: data =>
        {
            SeedNotifiedChat(data);
            data.Settings.SuggestFollowUps = true;
        }, presence: presence);
    }

    [Fact]
    public Task AQuestionAnsweredOnThePcComesDownOnThePhone()
    {
        var presence = new FakePresence();
        presence.Away();
        return RunAsync(async rig =>
        {
            await PairAsync(rig);
            var presenter = new RecordingPresenter();
            await using var phone = await ListenForNotificationsAsync(rig, presenter);

            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId,
                ChatAttentionKind.Question,
                "Which city first?",
                "question-1"));
            await WaitAsync(() => presenter.Shown.Count == 1, "the question to reach the phone");
            var question = presenter.Shown[0].Notification;
            Assert.Equal(RemoteProtocol.NotificationKinds.Question, question.Kind);
            Assert.Equal("Which city first?", question.Text);

            rig.Main.ChatEvents.ResolveAttention(NotifiedChatId, "question-1");
            await WaitAsync(() => presenter.Dismissed.Contains(question.Id), "the answered question to come down");
        }, seed: SeedNotifiedChat, presence: presence);
    }

    [Fact]
    public Task AChatBehindThePhonesChatListStillNotifiesButOneOnItsScreenDoesNot()
    {
        var presence = new FakePresence();
        presence.Away();
        return RunAsync(async rig =>
        {
            await PairAsync(rig);
            await WaitAsync(() => rig.Shell.IsConnected, "the event stream to attach");
            var presenter = new RecordingPresenter();
            await using var phone = await ListenForNotificationsAsync(rig, presenter);
            await WaitAsync(
                () => rig.Shell.ChatList.Groups.SelectMany(group => group.Chats).Any(chat => chat.Id == NotifiedChatId),
                "the chat to reach the phone");

            // On the phone's screen, what happens in the chat is already in front of the user.
            rig.Shell.ChatList.OpenChatCommand.Execute(
                rig.Shell.ChatList.Groups.SelectMany(group => group.Chats).First(chat => chat.Id == NotifiedChatId));
            await WaitAsync(
                () => rig.Server.EventHub?.IsChatOnPhoneScreen(NotifiedChatId) == true,
                "the open chat to reach the desktop");
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Reply, "Read on the phone"));
            await Task.Delay(300);
            Assert.Empty(presenter.Shown);

            // The phone's chat list covers the selected chat: only list updates should travel.
            rig.Shell.IsDrawerOpen = true;
            await WaitAsync(
                () => rig.Server.EventHub is { } hub
                      && hub.HasChatListSubscriber()
                      && !hub.HasChatSubscriber(NotifiedChatId)
                      && !hub.IsChatOnPhoneScreen(NotifiedChatId),
                "the covered chat to reach the desktop");
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Question, "Which city first?", "question-1"));
            await WaitAsync(() => presenter.Shown.Count == 1, "the question behind the chat list to reach the phone");
            Assert.Equal(RemoteProtocol.NotificationKinds.Question, presenter.Shown[0].Notification.Kind);
        }, seed: SeedNotifiedChat, presence: presence);
    }

    [Fact]
    public Task APhoneThatReconnectsShowsWhatIsStillWaitingWithoutRingingTwice()
    {
        var presence = new FakePresence();
        presence.Away();
        return RunAsync(async rig =>
        {
            await PairAsync(rig);
            var ledger = new PhoneNotificationLedger(null);
            var first = new RecordingPresenter();
            await using (var phone = await ListenForNotificationsAsync(rig, first, ledger))
            {
                rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                    NotifiedChatId, ChatAttentionKind.Reply, "First reply"));
                await WaitAsync(() => first.Shown.Count == 1, "the first reply to reach the phone");
            }

            // The PC notices at once that the phone stopped listening.
            await WaitAsync(
                () => !rig.Server.NotificationDeviceIds.Contains(rig.Client.DeviceId),
                "the closed stream to leave the PC");

            // Something new arrives while the phone is out of reach.
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Input, "Trip details", "form-1"));
            Assert.Equal(2, rig.Server.PhoneNotifications.Delivered.Count);

            var second = new RecordingPresenter();
            await using var reconnected = await ListenForNotificationsAsync(rig, second, ledger);
            await WaitAsync(() => second.Shown.Count == 1, "the waiting form to reach the phone on reconnect");
            Assert.Equal(RemoteProtocol.NotificationKinds.Input, second.Shown[0].Notification.Kind);
            Assert.True(second.Shown[0].Alert);
            await Task.Delay(300);
            Assert.Single(second.Shown);
        }, seed: SeedNotifiedChat, presence: presence);
    }

    [Fact]
    public Task ATestNotificationReachesOnlyAListeningPhone()
    {
        var presence = new FakePresence();
        return RunAsync(async rig =>
        {
            await PairAsync(rig);

            var refused = await rig.Client.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.TestNotification),
                CancellationToken.None);
            Assert.False(refused.Ok);

            var presenter = new RecordingPresenter();
            await using var phone = await ListenForNotificationsAsync(rig, presenter);
            var sent = await rig.Client.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.TestNotification),
                CancellationToken.None);

            Assert.True(sent.Ok, sent.Error);
            await WaitAsync(() => presenter.Shown.Count == 1, "the test notification to arrive");
            Assert.Equal(RemoteProtocol.NotificationKinds.Test, presenter.Shown[0].Notification.Kind);
            // The user is at the PC, and a test still arrives: the user asked for it.
            Assert.Empty(rig.Server.PhoneNotifications.Delivered);
        }, presence: presence);
    }

    [Fact]
    public Task AServerStartedOffTheUiThreadStillNotifies()
    {
        var presence = new FakePresence();
        presence.Away();
        return RunAsync(async rig =>
        {
            // Startup starts the server from InitializeAsync's background continuation.
            rig.Server.Stop();
            Assert.False(rig.Server.PhoneNotifications.IsAttached);
            await Task.Run(rig.Server.Start);
            await WaitAsync(() => rig.Server.PhoneNotifications.IsAttached, "the center to follow the chats");

            await PairAsync(rig);
            var presenter = new RecordingPresenter();
            await using var phone = await ListenForNotificationsAsync(rig, presenter);
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Question, "Ship it?", "question-1"));
            await WaitAsync(() => presenter.Shown.Count == 1, "the question to reach the phone");
        }, seed: SeedNotifiedChat, presence: presence);
    }

    [Fact]
    public Task TurningPhoneNotificationsOffOnThePcTakesThemDown()
    {
        var presence = new FakePresence();
        presence.Away();
        return RunAsync(async rig =>
        {
            await PairAsync(rig);
            var presenter = new RecordingPresenter();
            await using var phone = await ListenForNotificationsAsync(rig, presenter);
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Reply, "Ready"));
            await WaitAsync(() => presenter.Shown.Count == 1, "the reply to reach the phone");

            rig.Main.SettingsVM.PhoneNotificationsEnabled = false;

            await WaitAsync(() => presenter.Dismissed.Count == 1, "turning notifications off to take them down");
            Assert.False(rig.DataStore.Data.Settings.PhoneNotificationsEnabled);

            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Reply, "Another"));
            await Task.Delay(300);
            Assert.Single(presenter.Shown);
        }, seed: SeedNotifiedChat, presence: presence);
    }

    [Fact]
    public Task ARevokedPhoneStopsListening()
    {
        var presence = new FakePresence();
        return RunAsync(async rig =>
        {
            await PairAsync(rig);
            var presenter = new RecordingPresenter();
            await using var phone = await ListenForNotificationsAsync(rig, presenter);

            var device = Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
            Assert.True(await rig.Server.RevokeDeviceAsync(device.DeviceId));

            await WaitAsync(
                () => phone.Listener.State == PhoneNotificationLinkState.Unpaired,
                "the revoked phone to learn it is no longer paired");
            Assert.Empty(rig.Server.NotificationDeviceIds);
        }, presence: presence);
    }

    private const string BrowserEndpoint = "https://fcm.googleapis.com/fcm/send/e2e-browser:APA91bToken";

    private static Task<RemoteCommandResult> RegisterBrowserAsync(Rig rig, TestPushBrowser browser, string endpoint = BrowserEndpoint) =>
        rig.Client.SendCommandAsync(
            new RemoteCommand(RemoteProtocol.Actions.RegisterWebPush)
                .With("endpoint", endpoint)
                .With("p256dh", browser.P256dh)
                .With("auth", browser.Auth),
            CancellationToken.None);

    private static JsonElement ReadPush(TestPushBrowser browser, FakePushService.PushRequest request) =>
        JsonDocument.Parse(browser.Decrypt(request.Body)).RootElement.Clone();

    [Fact]
    public async Task ABrowserThatSubscribedHearsThroughItsPushServiceOnlyWhileTheUserIsAway()
    {
        var presence = new FakePresence();
        var pushService = new FakePushService();
        using var browser = new TestPushBrowser();
        await RunAsync(async rig =>
        {
            await PairAsync(rig);
            var snapshot = await rig.Client.GetSnapshotAsync(CancellationToken.None);
            Assert.Equal(WebPush.PublicKeyOf(rig.DataStore.Data.Settings.RemoteWebPushKey), snapshot!.Settings.WebPushKey);
            Assert.NotNull(snapshot.Settings.WebPushKey);

            var registered = await RegisterBrowserAsync(rig, browser);

            Assert.True(registered.Ok, registered.Error);
            var device = Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
            Assert.Equal(browser.Subscription(BrowserEndpoint), device.WebPush);
            Assert.Contains(device.DeviceId, rig.Server.NotificationDeviceIds);
            await WaitAsync(
                () => rig.Main.SettingsVM.RemoteDevices.Any(row => row.DeviceId == device.DeviceId && row.IsReceivingNotifications),
                "Settings to show the browser receives notifications");

            // At the PC, nothing is pushed.
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Question, "Which city first?", "question-1"));
            await Task.Delay(300);
            Assert.Empty(pushService.Requests);

            presence.Away();
            rig.Server.PhoneNotifications.Evaluate();
            await WaitAsync(() => pushService.Requests.Count == 1, "the question to reach the push service");
            var question = pushService.Requests[0];
            Assert.Equal(new Uri(BrowserEndpoint), question.Uri);
            Assert.Equal("high", question.Headers["Urgency"]);
            var payload = ReadPush(browser, question);
            Assert.Equal(RemoteProtocol.NotificationKinds.Question, payload.GetProperty("kind").GetString());
            Assert.Equal(NotifiedChatId.ToString("D"), payload.GetProperty("chatId").GetString());
            Assert.Equal("Trip plan", payload.GetProperty("title").GetString());
            Assert.Equal("Which city first?", payload.GetProperty("text").GetString());
            Assert.Equal(Program.RemoteDeviceName, payload.GetProperty("host").GetString());

            // A finished reply is awaited too: it reaches a sleeping phone at once, as in the app.
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Reply, "**Done.** Three hotels fit the budget."));
            await WaitAsync(() => pushService.Requests.Count == 2, "the reply to reach the push service");
            Assert.Equal("high", pushService.Requests[1].Headers["Urgency"]);
            var reply = ReadPush(browser, pushService.Requests[1]);
            Assert.Equal("Done. Three hotels fit the budget.", reply.GetProperty("text").GetString());
            // The browser keeps whichever arrives last only if it happened last.
            Assert.True(reply.GetProperty("at").GetInt64() >= payload.GetProperty("at").GetInt64());
        }, seed: SeedNotifiedChat, presence: presence, webPush: new WebPushSender(pushService));
    }

    [Fact]
    public async Task ASubscriptionThePushServiceNoLongerKnowsIsForgotten()
    {
        var presence = new FakePresence();
        presence.Away();
        var pushService = new FakePushService { Status = HttpStatusCode.Gone };
        using var browser = new TestPushBrowser();
        await RunAsync(async rig =>
        {
            await PairAsync(rig);
            Assert.True((await RegisterBrowserAsync(rig, browser)).Ok);

            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Reply, "Ready"));

            await WaitAsync(
                () => rig.DataStore.SnapshotRemotePairedDevices().Single().WebPush is null,
                "the expired subscription to be forgotten");
            Assert.Single(pushService.Requests);
            Assert.Empty(rig.Server.NotificationDeviceIds);
        }, seed: SeedNotifiedChat, presence: presence, webPush: new WebPushSender(pushService));
    }

    [Fact]
    public async Task ABrowsersTestNotificationTravelsThroughItsPushService()
    {
        var presence = new FakePresence();
        var pushService = new FakePushService();
        using var browser = new TestPushBrowser();
        await RunAsync(async rig =>
        {
            await PairAsync(rig);
            Assert.True((await RegisterBrowserAsync(rig, browser)).Ok);

            var sent = await rig.Client.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.TestNotification), CancellationToken.None);

            Assert.True(sent.Ok, sent.Error);
            var test = Assert.Single(pushService.Requests);
            Assert.Equal(RemoteProtocol.NotificationKinds.Test, ReadPush(browser, test).GetProperty("kind").GetString());
            Assert.Equal("high", test.Headers["Urgency"]);
            Assert.Equal("600", test.Headers["TTL"]);

            // A push service that refuses says so, rather than the phone seeming not to listen.
            pushService.Status = HttpStatusCode.Forbidden;
            var refused = await rig.Client.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.TestNotification), CancellationToken.None);
            Assert.False(refused.Ok);
            Assert.Contains("HTTP 403", refused.Error, StringComparison.Ordinal);
            Assert.NotNull(rig.DataStore.SnapshotRemotePairedDevices().Single().WebPush);

            // The PC's own test says so too, rather than that no phone is listening.
            await rig.Main.SettingsVM.SendTestPhoneNotificationCommand.ExecuteAsync(null);
            Assert.Contains("HTTP 403", rig.Main.SettingsVM.PhoneNotificationTestResult, StringComparison.Ordinal);
        }, presence: presence, webPush: new WebPushSender(pushService));
    }

    [Fact]
    public async Task ABrowserCanOnlyRegisterARealSubscriptionAtAKnownPushService()
    {
        var pushService = new FakePushService();
        using var browser = new TestPushBrowser();
        await RunAsync(async rig =>
        {
            await PairAsync(rig);

            var elsewhere = await RegisterBrowserAsync(rig, browser, "https://push.example.com/send/abc");
            var insecure = await RegisterBrowserAsync(rig, browser, "http://fcm.googleapis.com/fcm/send/abc");
            var removed = await RegisterBrowserAsync(rig, browser, "https://permanently-removed.invalid/fcm/send/abc");

            Assert.False(elsewhere.Ok);
            Assert.Equal(Loc.Remote_WebPushUnsupported, elsewhere.Error);
            Assert.False(insecure.Ok);
            Assert.False(removed.Ok);
            Assert.Null(rig.DataStore.SnapshotRemotePairedDevices().Single().WebPush);
            Assert.Empty(rig.Server.NotificationDeviceIds);
        }, webPush: new WebPushSender(pushService));
    }

    [Fact]
    public async Task TurningNotificationsOffOrRevokingTheBrowserForgetsItsSubscription()
    {
        var presence = new FakePresence();
        presence.Away();
        var pushService = new FakePushService();
        using var browser = new TestPushBrowser();
        await RunAsync(async rig =>
        {
            await PairAsync(rig);
            Assert.True((await RegisterBrowserAsync(rig, browser)).Ok);
            // Registering again on the next launch changes nothing.
            Assert.True((await RegisterBrowserAsync(rig, browser)).Ok);

            var unregistered = await rig.Client.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.UnregisterWebPush), CancellationToken.None);

            Assert.True(unregistered.Ok, unregistered.Error);
            Assert.Null(rig.DataStore.SnapshotRemotePairedDevices().Single().WebPush);
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Reply, "Nobody should hear this"));
            await Task.Delay(300);
            Assert.Empty(pushService.Requests);

            Assert.True((await RegisterBrowserAsync(rig, browser)).Ok);
            var device = Assert.Single(rig.DataStore.SnapshotRemotePairedDevices());
            Assert.True(await rig.Server.RevokeDeviceAsync(device.DeviceId));
            rig.Main.ChatEvents.PublishAttention(new ChatAttention(
                NotifiedChatId, ChatAttentionKind.Question, "Still there?", "question-2"));
            await Task.Delay(300);
            Assert.Empty(pushService.Requests);
            Assert.Empty(rig.Server.NotificationDeviceIds);
        }, seed: SeedNotifiedChat, presence: presence, webPush: new WebPushSender(pushService));
    }
}
