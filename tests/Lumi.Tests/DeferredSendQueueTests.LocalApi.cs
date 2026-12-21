using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.LocalApi;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Xunit;

namespace Lumi.Tests;

public sealed partial class DeferredSendQueueTests
{
    [Fact]
    public async Task LocalApi_AcpProcessNegotiatesAndStreamsARealDesktopTurnWithoutOpeningTheProject()
    {
        using var ui = HeadlessTestSession.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var (key, token) = LocalChatServer.IssueKey(null);
            var folder = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "editor")).FullName;
            var store = new DataStore(new AppData
            {
                Projects = [new Project { Name = "Private project", WorkingDirectory = folder }],
                Settings = new UserSettings
                {
                    LocalApiKeys = [key], AutoGenerateTitles = false, AutoSaveChats = false,
                    NotificationsEnabled = false, SuggestFollowUps = false, EnableMemoryAutoSave = false
                }
            });
            using var rpc = new AbortRpc();
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry, (surface, chat) =>
            {
                surface.CurrentChat = chat;
                var host = new DeferredSendHost(surface, chat);
                host.AttachSession(rpc, subscribe: true);
                host.RecordCatalogState();
                return Task.CompletedTask;
            });
            // The test output contains Lumi.dll, not the desktop's self-contained runtime.
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
                ArgumentList = { "exec", "--runtimeconfig", "Lumi.Tests.runtimeconfig.json",
                    "--depsfile", "Lumi.Tests.deps.json", "Lumi.dll", "acp" }
            };
            start.Environment["LUMI_API_TOKEN"] = token;
            start.Environment["LUMI_API_PORT"] = new Uri(sessions.ProgrammaticAccess.Address).Port.ToString();
            using var process = Process.Start(start)!;
            async Task Send(int id, string method, object parameters) => await process.StandardInput.WriteLineAsync(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
            async Task<JsonElement> Receive() =>
                JsonSerializer.Deserialize<JsonElement>(Assert.IsType<string>(await process.StandardOutput.ReadLineAsync(ct)));

            try
            {
                await Send(1, "initialize", new { protocolVersion = 2, clientCapabilities = new { } });
                Assert.Equal(1, (await Receive()).GetProperty("result").GetProperty("protocolVersion").GetInt32());
                await Send(2, "session/prompt", new { sessionId = "other-session", prompt = new object[0] });
                var error = (await Receive()).GetProperty("error");
                Assert.Equal(-32002, error.GetProperty("code").GetInt32());
                Assert.Equal("other-session", error.GetProperty("data").GetProperty("sessionId").GetString());
                await Send(3, "session/new", new { cwd = folder, mcpServers = new object[0] });
                var sessionId = (await Receive()).GetProperty("result").GetProperty("sessionId").GetGuid();
                var chat = Assert.Single(store.Data.Chats);
                Assert.Equal(sessionId, chat.Id);
                Assert.Null(chat.ProjectId);
                Assert.Equal(folder, chat.LocalApiWorkingDirectory);
                await Send(4, "session/prompt", new
                {
                    sessionId, prompt = new object[] { new { type = "text", text = "Read " },
                        new { type = "resource_link", name = "sample", uri = "https://example.test/file" } }
                });
                await rpc.SendReceived.Task.WaitAsync(ct);
                var prompt = Assert.Single(chat.Messages);
                Assert.Contains("https://example.test/file", prompt.Content);
                rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = prompt.Content } });
                rpc.Emit(new AssistantMessageEvent { Data = new AssistantMessageData { MessageId = "answer", Content = "done" } });
                rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
                var update = (await Receive()).GetProperty("params").GetProperty("update");
                Assert.Equal("agent_message_chunk", update.GetProperty("sessionUpdate").GetString());
                Assert.Equal("done", update.GetProperty("content").GetProperty("text").GetString());
                var response = await Receive();
                Assert.Equal(4, response.GetProperty("id").GetInt32());
                Assert.Equal("end_turn", response.GetProperty("result").GetProperty("stopReason").GetString());
            }
            finally
            {
                if (!process.HasExited)
                    process.StandardInput.Close();
                await process.WaitForExitAsync(ct);
            }
            Assert.Equal(0, process.ExitCode);
        }, ct);
    }

    [Fact]
    public async Task LocalApi_KeysBindSessionsToAnIntegrationAndItsExactProjectFolder()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var project = new Project { Name = "Sample", WorkingDirectory = TestProfile.Root };
            var (key, token) = LocalChatServer.IssueKey(project);
            var (other, otherToken) = LocalChatServer.IssueKey(project);
            var privateChat = new Chat { ProjectId = project.Id };
            var store = new DataStore(new AppData
            {
                Projects = [project], Chats = [privateChat],
                Settings = new UserSettings { LocalApiKeys = [key, other] }
            });
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            using var http = new HttpClient { BaseAddress = new Uri(sessions.ProgrammaticAccess.Address) };
            var request = new { cwd = project.WorkingDirectory, mcpServers = new object[0] };

            async Task<HttpStatusCode> PostSession(object input)
            {
                using var response = await http.PostAsync("sessions", JsonContentFor(input));
                return response.StatusCode;
            }

            Assert.Equal(HttpStatusCode.Unauthorized, await PostSession(request));
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            http.DefaultRequestHeaders.Add("Origin", "https://example.test");
            Assert.Equal(HttpStatusCode.Forbidden, await PostSession(request));
            http.DefaultRequestHeaders.Remove("Origin");
            Assert.Equal(HttpStatusCode.Forbidden, await PostSession(new { cwd = "." }));
            Assert.Equal(HttpStatusCode.Forbidden, await PostSession(new
            {
                mcpServers = new[] { new { name = "not-configured", command = "client-command", args = new string[0], env = new object[0] } }
            }));
            Assert.Equal(HttpStatusCode.NotFound, await PostSession(new { sessionId = privateChat.Id }));
            Assert.Single(store.Data.Chats);

            using var created = await http.PostAsync("sessions", JsonContentFor(request));
            created.EnsureSuccessStatusCode();
            var sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
            var chat = Assert.Single(store.Data.Chats, chat => chat.Id == sessionId);
            Assert.Equal(project.Id, chat.ProjectId);
            Assert.Equal(ApprovalMode.AskFirst, chat.ApprovalMode);
            Assert.Equal(key.Id, ChatStorageJson.DeserializeChat(ChatStorageJson.SerializeChat(chat)).LocalApiKeyId);
            var snapshot = JsonSerializer.Serialize(store.CreateIndexSnapshot(), AppDataJsonContext.Default.AppData);
            Assert.DoesNotContain(token, snapshot);
            Assert.Contains(key, JsonSerializer.Deserialize(snapshot, AppDataJsonContext.Default.AppData)!.Settings.LocalApiKeys);

            http.DefaultRequestHeaders.Authorization = new("Bearer", otherToken);
            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("chats", JsonContentFor(new { sessionId, message = "no" }))).StatusCode);
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var before = project.WorkingDirectory;
            project.WorkingDirectory = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "moved")).FullName;
            Assert.Equal(HttpStatusCode.Forbidden, await PostSession(new { sessionId }));
            project.WorkingDirectory = before;
            await sessions.ProgrammaticAccess.RevokeKeyCommand.ExecuteAsync(sessions.ProgrammaticAccess.Rows.Single(r => r.Id == key.Id));
            Assert.Equal(HttpStatusCode.Unauthorized, await PostSession(request));
            Assert.Empty(chat.Messages);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LocalApi_RevocationIsSavedEvenWhenThePortIsOccupied()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var occupied = new TcpListener(IPAddress.Loopback, 0);
            occupied.Start();
            var store = new DataStore(new AppData());
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            var (revoked, _) = LocalChatServer.IssueKey(null);
            var (kept, _) = LocalChatServer.IssueKey(null);
            store.Data.Settings.LocalApiKeys = [revoked, kept];
            using var access = new ProgrammaticAccessViewModel(store,
                new(sessions.OrchestrationService, ((IPEndPoint)occupied.LocalEndpoint).Port));
            Assert.Empty(access.Address);
            List<LocalApiKey>? saved = null;
            store.IndexSaved += () => saved = store.CreateIndexSnapshot().Settings.LocalApiKeys;

            await access.RevokeKeyCommand.ExecuteAsync(access.Rows.First());

            Assert.NotNull(saved);
            Assert.Equal(kept, Assert.Single(saved));
            Assert.False(access.IsChanging);
            Assert.NotEmpty(access.Notice);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LocalApi_ClientConnectorsNeedOneTimeHumanConsentBeforeStartup()
    {
        using var ui = HeadlessTestSession.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var (key, token) = LocalChatServer.IssueKey(null);
            var store = new DataStore(new AppData
            {
                Settings = new UserSettings
                {
                    LocalApiKeys = [key], AutoGenerateTitles = false, AutoSaveChats = false,
                    NotificationsEnabled = false, SuggestFollowUps = false, EnableMemoryAutoSave = false
                }
            });
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry, (surface, chat) =>
            {
                surface.CurrentChat = chat;
                return Task.CompletedTask;
            });
            using var http = new HttpClient { BaseAddress = new Uri(sessions.ProgrammaticAccess.Address) };
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var approval = new TaskCompletionSource<ChatAttention>(TaskCreationOptions.RunContinuationsAsynchronously);
            sessions.ChatEvents.AttentionRaised += attention => approval.TrySetResult(attention);
            var connector = new
            {
                name = "Demo", command = Path.Combine(TestProfile.Root, "unapproved.exe"), args = new[] { "--stdio" },
                env = new[] { new { name = "SAMPLE_TOKEN", value = "private-env-canary" } }
            };
            var response = http.PostAsync("chats", JsonContentFor(new
            {
                message = "test", waitForInput = true, cwd = TestProfile.Root, mcpServers = new[] { connector }
            }), ct);
            var waiting = await approval.Task.WaitAsync(ct);
            Assert.Equal(ChatAttentionKind.Approval, waiting.Kind);
            Assert.True(registry.TryGetLiveOwner(waiting.ChatId, out var owner));
            var request = Assert.Single(owner.PendingPermissionRequests);
            Assert.True(request.IsAlwaysAsk);
            Assert.False(request.CanRemember);
            Assert.Contains("unapproved.exe", request.Subject);
            Assert.Contains("--stdio", request.Subject);
            Assert.Equal(request.Subject, request.Detail);
            Assert.Contains("SAMPLE_TOKEN", request.Warning);
            Assert.DoesNotContain("private-env-canary", request.Warning);
            Assert.Null(Assert.Single(store.Data.Chats).CopilotSessionId);
            await request.DenyCommand.ExecuteAsync(null);
            using var result = await response;
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
            Assert.Contains("connector_denied", await result.Content.ReadAsStringAsync(ct));
            Assert.False(owner.OwnsAnyLiveChat());
            Assert.Empty(store.Data.McpServers);
            Assert.DoesNotContain("private-env-canary",
                JsonSerializer.Serialize(store.CreateIndexSnapshot(), AppDataJsonContext.Default.AppData));
        }, ct);
    }

    [Fact]
    public async Task LocalApi_ReconnectAfterSubmissionFailsTheWaitingCaller()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            using var rpc = new AbortRpc();
            using var host = DeferredSendHost.Create(new Chat { LocalApiKeyId = Guid.NewGuid() });
            host.DataStore.Data.Settings.AutoGenerateTitles = false;
            host.AttachSession(rpc, subscribe: true);
            host.RecordCatalogState();
            using var turn = new LocalChatTurn(host.Chat, new(), true, CancellationToken.None);
            var pending = host.ViewModel.SendLocalTurnAsync(turn, "Hello", () => { });
            await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "Hello" } });
            rpc.Emit(new AssistantMessageDeltaEvent
            {
                Data = new AssistantMessageDeltaData { MessageId = "answer", DeltaContent = "partial" }
            });
            await WaitUntilAsync(() => turn.Updates!.Count == 2);

            host.ResetAfterReconnect();

            var error = await Assert.ThrowsAsync<LocalApiException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal("turn_failed", error.Code);
            Assert.Null(host.Runtime.LocalTurn);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LocalApi_FinalReplyIncludesAllAnswerPiecesFromTheLastModelCall()
    {
        var chat = new Chat();
        chat.Messages.Add(new() { Role = "user", Content = "Explain" });
        using var turn = new LocalChatTurn(chat, new(), false, CancellationToken.None);
        turn.Start(1);
        chat.Messages.AddRange([
            new() { Role = "assistant", Content = "earlier call", ApiCallId = "earlier" },
            new() { Role = "assistant", Content = "progress", ApiCallId = "final", IsProgress = true },
            new() { Role = "assistant", Content = "one", ApiCallId = "final" },
            new() { Role = "reasoning", Content = "private" },
            new() { Role = "assistant", Content = "child", ApiCallId = "final", ParentToolCallId = "tool" },
            new() { Role = "assistant", Content = "two", ApiCallId = "final" },
            new() { Role = "assistant", Content = "partial", ApiCallId = "final", IsInterrupted = true }
        ]);

        turn.Finish(cancelled: false);

        Assert.Equal("one\n\ntwo", (await turn.Completion)?.Text);
    }

    [Fact]
    public async Task LocalApi_CancellationWhileTheSendIsBeingAcknowledgedPreservesBackgroundWork()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var acknowledgement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { FirstSendReply = acknowledgement.Task };
            using var host = DeferredSendHost.Create(new Chat { LocalApiKeyId = Guid.NewGuid(), Title = "Running" });
            host.AttachSession(rpc, subscribe: true);
            host.RecordCatalogState();
            host.Runtime.IsSessionActive = host.Runtime.HasPendingBackgroundWork = true;
            using var turn = new LocalChatTurn(host.Chat, new(), false, CancellationToken.None);
            var pending = host.ViewModel.SendLocalTurnAsync(turn, "Follow up", () => { });
            try
            {
                await rpc.SendReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                turn.Cancel();
                Assert.Equal("cancelled", (await pending.WaitAsync(TimeSpan.FromSeconds(5))).StopReason);
                Assert.True(host.Runtime.HasPendingBackgroundWork);
                Assert.Contains("interrupt", rpc.Operations);
            }
            finally { acknowledgement.TrySetResult(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LocalApi_InterruptsTheRunningModelAndCanPromptAgain()
    {
        using var ui = HeadlessTestSession.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync(ct);
            using var host = DeferredSendHost.Create(new Chat { LocalApiKeyId = Guid.NewGuid() });
            using var inference = new ByokSubagentIntegrationTests.LoopbackResponsesServer();
            var model = AddOwnAccount(host);
            var settings = host.DataStore.Data.Settings;
            settings.AutoGenerateTitles = settings.SuggestFollowUps = false;
            settings.UseBYOKOnly = true;
            var endpoint = settings.ByokEndpoints.Single();
            endpoint.BaseUrl = inference.BaseUrl;
            endpoint.WireApi = "responses";
            host.Chat.LastModelUsed = model;
            host.ViewModel.ApplyModelSelection(model, reasoningEffort: null);
            var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            inference.BeforeReply = () =>
            {
                running.TrySetResult();
                return finish.Task;
            };
            using var turn = new LocalChatTurn(host.Chat, new(), false, ct);
            var pending = host.ViewModel.SendLocalTurnAsync(turn, "First", () => { });
            await running.Task.WaitAsync(ct);
            turn.Cancel();
            Assert.Equal("cancelled", (await pending.WaitAsync(ct)).StopReason);
            await WaitUntilAsync(() => !host.ViewModel.OwnsAnyLiveChat());

            finish.SetResult();
            using var next = new LocalChatTurn(host.Chat, new(), false, ct);
            var reply = await host.ViewModel.SendLocalTurnAsync(next, "Second", () => { });
            Assert.Equal("LOOPBACK_OK", reply.Text);
        }, ct);
    }

    [Fact]
    public async Task LocalApi_StreamsOnlyItsReplyAndCancelsOnlyTheTurnThatIssuedTheId()
    {
        using var ui = HeadlessTestSession.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await ui.Dispatch(async () =>
        {
            await using var connection = new TestCopilot.SimulatedConnection();
            var project = new Project { Name = "Preview", WorkingDirectory = TestProfile.Root };
            var (key, token) = LocalChatServer.IssueKey(project);
            using var rpc = new AbortRpc();
            using var host = DeferredSendHost.Create(new Chat { LocalApiKeyId = key.Id, ProjectId = project.Id });
            host.DataStore.Data.Projects.Add(project);
            host.DataStore.Data.Settings.AutoGenerateTitles = host.DataStore.Data.Settings.SuggestFollowUps = false;
            host.DataStore.Data.Settings.LocalApiKeys = [key];
            host.Chat.Messages.Add(new() { Role = "assistant", Content = "unrelated old reply" });
            host.AttachSession(rpc, subscribe: true);
            host.RecordCatalogState();
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(host.DataStore, TestCopilot.Shared, registry);
            sessions.Retain(host.ViewModel);
            using var http = new HttpClient { BaseAddress = new Uri(sessions.ProgrammaticAccess.Address) };
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var prompt = new { sessionId = host.Chat.Id, message = "Hello from a client" };
            async Task<StreamReader> Start()
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "chats") { Content = JsonContentFor(prompt) };
                request.Headers.Accept.Add(new("text/event-stream"));
                var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                Assert.True(response.IsSuccessStatusCode, response.IsSuccessStatusCode ? "" : await response.Content.ReadAsStringAsync(ct));
                return new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            }
            async Task<JsonElement> Read(StreamReader reader)
            {
                var line = Assert.IsType<string>(await reader.ReadLineAsync(ct));
                Assert.StartsWith("data: ", line);
                Assert.Equal("", await reader.ReadLineAsync(ct));
                return JsonSerializer.Deserialize<JsonElement>(line[6..]);
            }

            using var stream = await Start();
            var first = (await Read(stream)).GetProperty("turnId").GetGuid();
            await rpc.SendReceived.Task.WaitAsync(ct);
            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = prompt.message } });
            rpc.Emit(new AssistantTurnStartEvent { Data = new AssistantTurnStartData { TurnId = "step" } });
            rpc.Emit(new AssistantMessageDeltaEvent { Data = new AssistantMessageDeltaData { MessageId = "answer", DeltaContent = "part" } });
            rpc.Emit(new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "step" } });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("part", (await Read(stream)).GetProperty("text").GetString());
            Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync("chats", JsonContentFor(prompt), ct)).StatusCode);
            rpc.Emit(new AssistantMessageEvent { AgentId = "child", Data = new AssistantMessageData { MessageId = "child", Content = "private" } });
            rpc.Emit(new AssistantMessageEvent { Data = new AssistantMessageData { MessageId = "last", Content = "final" } });
            rpc.RunningShells.Add("preview");
            rpc.Emit(new SubagentStartedEvent
            {
                AgentId = "worker",
                Data = new SubagentStartedData
                {
                    ToolCallId = "worker-tool", AgentName = "task",
                    AgentDisplayName = "Worker", AgentDescription = "Background work"
                }
            });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData() });
            Assert.Equal("final", (await Read(stream)).GetProperty("text").GetString());
            var reply = await Read(stream);
            Assert.Equal("end_turn", reply.GetProperty("stopReason").GetString());
            Assert.Equal("final", reply.GetProperty("text").GetString());
            Assert.True(host.Chat.IsSessionActive);

            using var next = await Start();
            var second = (await Read(next)).GetProperty("turnId").GetGuid();
            await rpc.SecondSendReceived.Task.WaitAsync(ct);
            rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = prompt.message } });
            (await http.PostAsync("cancel", JsonContentFor(new { turnId = first }), ct)).EnsureSuccessStatusCode();
            Assert.DoesNotContain("interrupt", rpc.Operations);
            (await http.PostAsync("cancel", JsonContentFor(new { turnId = second }), ct)).EnsureSuccessStatusCode();
            Assert.Equal("cancelled", (await Read(next)).GetProperty("stopReason").GetString());
            Assert.Empty(rpc.CancelledShells);
            Assert.Equal(0, rpc.AbortCount);
            Assert.Single(rpc.Operations, op => op == "interrupt");
            Assert.Null(host.Runtime.LocalTurn);
            rpc.Emit(new AbortEvent { Data = new AbortData { Reason = AbortReason.UserInitiated } });
            rpc.Emit(new AssistantIdleEvent { Data = new AssistantIdleData { Aborted = true } });
            Dispatcher.UIThread.RunJobs();
            Assert.False(host.Chat.IsRunning);
            Assert.True(host.Chat.IsSessionActive);
            Assert.Equal("InProgress", host.Chat.Messages.Single(m => m.ToolCallId == "worker-tool").ToolStatus);

            Assert.Null(await host.StopGenerationAsync());
            Assert.Equal(["preview"], rpc.CancelledShells);
        }, ct);
    }

    private sealed partial class DeferredSendHost
    {
        public void ResetAfterReconnect() => Invoke("ResetAfterCopilotReconnect");
    }

    private sealed partial class AbortRpc
    {
        [StreamJsonRpc.JsonRpcMethod("session.interruptMainTurn", UseSingleObjectParameterDeserialization = true)]
        public object InterruptMainTurn(object request)
        {
            Operations.Add("interrupt");
            return new { interrupted = true };
        }
    }

    private static StringContent JsonContentFor<T>(T body) =>
        new(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
}
