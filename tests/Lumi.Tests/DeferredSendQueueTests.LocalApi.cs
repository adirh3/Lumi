using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalApi_AcpProcessNegotiatesAndStreamsARealDesktopTurnWithoutOpeningTheProject(bool manualKey)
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
                    LocalApiKeys = manualKey ? [key] : [], AutoGenerateTitles = false, AutoSaveChats = false,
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
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), startBackgroundJobs: false,
                chatSurfaceRegistry: registry, chatSessionStore: sessions);
            // The test output contains Lumi.dll, not the desktop's self-contained runtime.
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
                ArgumentList = { "exec", "--runtimeconfig", "Lumi.Tests.runtimeconfig.json",
                    "--depsfile", "Lumi.Tests.deps.json", "Lumi.dll", "acp" }
            };
            var access = sessions.ProgrammaticAccess;
            var approvals = Channel.CreateUnbounded<AcpApprovalViewModel>();
            if (manualKey)
            {
                start.Environment["LUMI_API_TOKEN"] = token;
                start.Environment["LUMI_API_PORT"] = new Uri(access.Address).Port.ToString();
            }
            else
            {
                start.Environment.Remove("LUMI_API_TOKEN");
                start.Environment.Remove("LUMI_API_PORT");
                _ = access.ListenForAcpAsync((approval, lifetime) =>
                {
                    approvals.Writer.TryWrite(approval);
                    return approval.Decision.WaitAsync(lifetime);
                });
            }
            using var process = Process.Start(start)!;
            async Task Send(int id, string method, object parameters) => await process.StandardInput.WriteLineAsync(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
            async Task<JsonElement> Receive() =>
                JsonSerializer.Deserialize<JsonElement>(Assert.IsType<string>(await process.StandardOutput.ReadLineAsync(ct)));

            try
            {
                await Send(1, "initialize", new
                {
                    protocolVersion = 2, clientCapabilities = new { },
                    clientInfo = new { name = "zed", title = "Zed Preview", version = "1" }
                });
                var initialized = (await Receive()).GetProperty("result");
                Assert.Equal(1, initialized.GetProperty("protocolVersion").GetInt32());
                var agent = initialized.GetProperty("agentCapabilities");
                Assert.True(agent.GetProperty("loadSession").GetBoolean());
                var capabilities = agent.GetProperty("sessionCapabilities");
                foreach (var capability in new[] { "list", "resume", "delete", "title", "close", "options" })
                    Assert.Empty(capabilities.GetProperty(capability).EnumerateObject());
                if (manualKey)
                {
                    // The key has a chat from a previous connection. Deletion doesn't require a resume.
                    var earlier = await sessions.OrchestrationService.OpenLocalSessionAsync(key, new(Cwd: folder), ct);
                    await Send(20, "session/delete", new { sessionId = earlier.Id });
                    Assert.Empty((await Receive()).GetProperty("result").EnumerateObject());
                    Assert.Empty(store.Data.Chats);
                }
                else
                {
                    var method = Assert.Single(initialized.GetProperty("authMethods").EnumerateArray());
                    Assert.Equal("agent", method.GetProperty("type").GetString());
                    var login = new { methodId = method.GetProperty("id").GetString() };
                    await Send(10, "session/new", new { cwd = folder, mcpServers = new object[0] });
                    Assert.Equal(-32000, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
                    await Send(18, "session/delete", new { sessionId = Guid.NewGuid() });
                    Assert.Equal(-32000, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
                    await Send(11, "authenticate", new { methodId = "unknown" });
                    Assert.Equal(-32602, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
                    Assert.False(approvals.Reader.TryPeek(out _));

                    await Send(12, "authenticate", login);
                    var denied = await approvals.Reader.ReadAsync(ct);
                    Assert.Equal("Zed Preview", denied.ClientTitle);
                    // This is dotnet exec, not Zed. A reported name can't enable persistent trust.
                    Assert.False(denied.RememberCommand.CanExecute(null));
                    denied.DenyCommand.Execute(null);
                    Assert.Equal(-32000, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());

                    await Send(13, "authenticate", login);
                    await approvals.Reader.ReadAsync(ct);
                    await process.StandardInput.WriteLineAsync(
                        """{"jsonrpc":"2.0","method":"$/cancel_request","params":{"requestId":13}}""");
                    Assert.Equal(-32800, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
                    await WaitUntilAsync(() => !access.HasAccess);
                    Assert.Empty(access.Address);
                    Assert.Empty(store.Data.Chats);

                    await Send(14, "authenticate", login);
                    (await approvals.Reader.ReadAsync(ct)).AllowOnceCommand.Execute(null);
                    Assert.Empty((await Receive()).GetProperty("result").EnumerateObject());
                    Assert.Empty(store.CreateIndexSnapshot().Settings.LocalApiKeys);
                    Assert.Empty(store.CreateIndexSnapshot().Settings.AcpGrants);
                    Assert.Single(access.Rows);
                }
                await Send(2, "session/prompt", new { sessionId = "other-session", prompt = new object[0] });
                var error = (await Receive()).GetProperty("error");
                Assert.Equal(-32002, error.GetProperty("code").GetInt32());
                Assert.Equal("other-session", error.GetProperty("data").GetProperty("sessionId").GetString());
                await Send(15, "session/new", new { cwd = folder });
                Assert.Equal(-32602, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
                await Send(3, "session/new", new { cwd = folder, mcpServers = new object[0] });
                var sessionId = (await Receive()).GetProperty("result").GetProperty("sessionId").GetGuid();
                var chat = Assert.Single(store.Data.Chats);
                Assert.Equal(sessionId, chat.Id);
                Assert.Null(chat.ProjectId);
                Assert.Equal(folder, chat.LocalApiWorkingDirectory);
                await Send(16, "session/resume", new { sessionId, cwd = folder, mcpServers = "invalid" });
                Assert.Equal(-32602, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
                // The ACP Rust SDK omits the empty server list on resume.
                await Send(17, "session/resume", new { sessionId, cwd = folder });
                var resumed = (await Receive()).GetProperty("result");
                Assert.False(resumed.TryGetProperty("sessionId", out _));
                Assert.Equal("interactive", resumed.GetProperty("modes").GetProperty("currentModeId").GetString());
                await Send(4, "session/prompt", new
                {
                    sessionId, prompt = new object[] { new { type = "text", text = "Read " },
                        new { type = "resource_link", name = "sample", uri = "https://example.test/file" } }
                });
                await rpc.SendReceived.Task.WaitAsync(ct);
                await Send(5, "session/delete", new { sessionId });
                Assert.Contains("session_busy", (await Receive()).GetProperty("error").GetProperty("message").GetString());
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

                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                await WaitUntilAsync(() => !chat.IsSessionActive);
                await Send(22, "session/set_mode", new { sessionId, modeId = "autopilot" });
                Assert.Empty((await Receive()).GetProperty("result").EnumerateObject());
                await Send(23, "session/prompt", new { sessionId, prompt = new[] { new { type = "text", text = "Next" } } });
                await rpc.SecondSendReceived.Task.WaitAsync(ct);
                rpc.Emit(new UserMessageEvent { Data = new UserMessageData { Content = "Next" } });
                Assert.Equal("autopilot", rpc.SentMessages[1].GetProperty("agentMode").GetString());
                Assert.Equal(ApprovalMode.AskFirst, chat.ApprovalMode);
                await Send(24, "session/close", new { sessionId });
                var interrupted = await Receive();
                Assert.Equal(23, interrupted.GetProperty("id").GetInt32());
                Assert.Equal("cancelled", interrupted.GetProperty("result").GetProperty("stopReason").GetString());
                Assert.Empty((await Receive()).GetProperty("result").EnumerateObject());
                Assert.Contains("interrupt", rpc.Operations);
                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData { Aborted = true } });
                await WaitUntilAsync(() => !chat.IsSessionActive);
                await WaitUntilAsync(() => rpc.DestroyCount == 1);
                await Send(25, "session/close", new { sessionId });
                Assert.Empty((await Receive()).GetProperty("result").EnumerateObject());
                await Send(26, "session/prompt", new { sessionId, prompt = new object[0] });
                Assert.Equal(-32002, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
                await Send(27, "session/resume", new { sessionId, cwd = folder });
                Assert.Equal("autopilot", (await Receive()).GetProperty("result").GetProperty("modes").GetProperty("currentModeId").GetString());

                await Send(6, "session/delete", new { });
                Assert.Equal(-32602, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
                await Send(21, "session/delete", new { sessionId = sessionId.ToString("N") });
                Assert.Empty((await Receive()).GetProperty("result").EnumerateObject());
                Assert.Same(chat, store.FindChat(sessionId));
                var deleted = new List<Guid>();
                main.ChatDeleted += deleted.Add;
                await Send(7, "session/delete", new { sessionId });
                Assert.Empty((await Receive()).GetProperty("result").EnumerateObject());
                Assert.Empty(store.Data.Chats);
                await Send(8, "session/delete", new { sessionId });
                Assert.Empty((await Receive()).GetProperty("result").EnumerateObject());
                Assert.Equal(sessionId, Assert.Single(deleted));
                await Send(9, "session/prompt", new { sessionId, prompt = new object[0] });
                Assert.Equal(-32002, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
                await Send(19, "session/resume", new { sessionId, cwd = folder });
                Assert.Equal(-32002, (await Receive()).GetProperty("error").GetProperty("code").GetInt32());
            }
            finally
            {
                if (!process.HasExited)
                    process.StandardInput.Close();
                await process.WaitForExitAsync(ct);
            }
            Assert.Equal(0, process.ExitCode);
            if (!manualKey)
            {
                await WaitUntilAsync(() => !access.HasAccess);
                Assert.Empty(access.Address);
            }
        }, ct);
    }

    [Fact]
    public async Task LocalApi_HistoryListsOnlyOwnedChatsAndReplaysStoredAndLiveMessagesBeforeTheLoadReply()
    {
        using var ui = HeadlessTestSession.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await ui.Dispatch(async () =>
        {
            using var database = new ChatStore(Path.Combine(TestProfile.Root, $"history-{Guid.NewGuid():N}.db"));
            var store = new DataStore(new AppData(), database);
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            using var client = new LocalChatClient();
            var key = await ConnectEditorAsync(sessions, client, ct);
            var cwd = TestProfile.Root;
            var chat = new Chat { LocalApiKeyId = key, LocalApiWorkingDirectory = cwd, Title = "Old" };
            var sessionId = chat.Id;
            var other = new Chat { Title = "Private", LocalApiWorkingDirectory = cwd };
            store.Data.Chats.AddRange([chat, other, new Chat { LocalApiKeyId = key, LocalApiWorkingDirectory = Path.GetTempPath() }]);
            for (var i = 0; i < 50; i++)
                store.Data.Chats.Add(new Chat { LocalApiKeyId = key, LocalApiWorkingDirectory = cwd, UpdatedAt = chat.UpdatedAt.AddDays(-1) });
            for (var i = 0; i < 65; i++)
            {
                chat.Messages.Add(new() { Role = "user", Content = $"Question {i}" });
                chat.Messages.Add(new() { Role = "assistant", Content = $"Answer {i}" });
            }
            chat.Messages.AddRange([
                new() { Role = "system", Content = "private-system" },
                new() { Role = "reasoning", Content = "private-thought" },
                new() { Role = "assistant", ParentToolCallId = "child", Content = "private-child" },
                new() { Role = "tool", ToolName = "build", ToolCallId = "call", ToolStatus = "Completed",
                    Content = "private-args", ToolOutput = "private-output" },
                new() { Role = "user", Content = "Last question" }]);
            await store.SaveChatAsync(chat, ct);
            Assert.True(store.TryReleaseChatMessages(chat));

            var index = await AcpExchangeAsync(client, ct,
                ("session/list", new { cwd, cursor = "not-a-cursor" }),
                ("session/set_title", new { sessionId = other.Id, title = "No" }),
                ("session/set_title", new { sessionId, title = "  Saved title  " }),
                ("session/list", new { cwd }));
            Assert.Equal(-32602, index[0].GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(-32002, index[1].GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("Private", other.Title);
            Assert.Equal("Saved title", index[2].GetProperty("result").GetProperty("title").GetString());
            var page = index[3].GetProperty("result");
            var listed = page.GetProperty("sessions");
            Assert.Equal(50, listed.GetArrayLength());
            Assert.Equal(sessionId, listed[0].GetProperty("sessionId").GetGuid());
            Assert.Equal("Saved title", listed[0].GetProperty("title").GetString());
            Assert.Equal(cwd, listed[0].GetProperty("cwd").GetString());
            Assert.Equal(chat.UpdatedAt, listed[0].GetProperty("updatedAt").GetDateTimeOffset());
            var cursor = page.GetProperty("nextCursor").GetString();
            var last = Assert.Single(await AcpExchangeAsync(client, ct, ("session/list", new { cwd, cursor }))).GetProperty("result");
            Assert.False(last.TryGetProperty("nextCursor", out _));
            var lastId = Assert.Single(last.GetProperty("sessions").EnumerateArray()).GetProperty("sessionId").GetGuid();
            Assert.DoesNotContain(listed.EnumerateArray(), item => item.GetProperty("sessionId").GetGuid() == lastId);
            Assert.Empty(chat.Messages);

            await store.LoadChatMessagesAsync(chat, ct);
            var question = Assert.Single(chat.Messages);
            chat.Messages.Add(new() { Role = "assistant", Content = "Not saved yet" });
            var replay = await AcpExchangeAsync(client, ct,
                ("session/load", new { sessionId = other.Id, cwd, mcpServers = new object[0] }),
                ("session/load", new { sessionId, cwd, mcpServers = new object[0] }),
                ("session/resume", new { sessionId, cwd }));
            Assert.Equal(-32002, replay[0].GetProperty("error").GetProperty("code").GetInt32());
            var updates = replay[1..^2].Select(line => line.GetProperty("params").GetProperty("update")).ToList();
            Assert.Equal(133, updates.Count);
            Assert.Equal("user_message_chunk", updates[0].GetProperty("sessionUpdate").GetString());
            Assert.Equal("Question 0", updates[0].GetProperty("content").GetProperty("text").GetString());
            Assert.Equal("Answer 64", updates[129].GetProperty("content").GetProperty("text").GetString());
            Assert.Equal("tool_call", updates[130].GetProperty("sessionUpdate").GetString());
            Assert.Equal("completed", updates[130].GetProperty("status").GetString());
            Assert.Equal(question.Id, updates[131].GetProperty("messageId").GetGuid());
            Assert.Equal("agent_message_chunk", updates[132].GetProperty("sessionUpdate").GetString());
            Assert.Equal("Not saved yet", updates[132].GetProperty("content").GetProperty("text").GetString());
            Assert.DoesNotContain(replay, line => line.GetRawText().Contains("private-"));
            Assert.Equal(2, replay[^2].GetProperty("id").GetInt32());
            Assert.Equal(3, replay[^1].GetProperty("id").GetInt32());
            Assert.All(replay[^2..], line => Assert.True(line.TryGetProperty("result", out _)));
            Assert.Equal(2, chat.Messages.Count);
        }, ct);
    }

    [Fact]
    public async Task LocalApi_OptionsUseTheActualCatalogWithoutChangingDefaultsOrApprovals()
    {
        using var ui = HeadlessTestSession.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await ui.Dispatch(async () =>
        {
            var store = new DataStore(new AppData { Settings = new UserSettings { PreferredModel = "plain" } });
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            sessions.AgentRuntimes.Connect(new("local", "Local", new AcpAgentTests.Recorder(new() { AsksBeforeReading = true })));
            var picker = sessions.AcquireDraft(null);
            var qualified = CopilotAccountSelection.For("private-account", "other");
            picker.UpdateModelCapabilities([
                new ModelInfo { Id = "plain", Name = "Plain" },
                new ModelInfo { Id = "thinking", Name = "Thinking", SupportedReasoningEfforts = ["low", "high"] }
            ], new HashSet<string> { "thinking" });
            picker.ApplyAvailableModels(["plain", "thinking", qualified], "plain");
            using var client = new LocalChatClient();
            await ConnectEditorAsync(sessions, client, ct);
            var cwd = TestProfile.Root;
            var mcpServers = new object[0];
            var model = new { configId = "model", value = "thinking" };
            var invalid = await AcpExchangeAsync(client, ct,
                ("session/options", new { cwd }),
                ("session/new", new { cwd, mcpServers, configOptions = new[] { model, model } }),
                ("session/new", new { cwd, mcpServers, configOptions = new[] { new { configId = "mode", value = 0 } } }),
                ("session/new", new { cwd, mcpServers, systemPrompt = new { mode = "override" } }));
            Assert.Equal("plain", Current(invalid[0], "model"));
            Assert.DoesNotContain("private-account", invalid[0].GetRawText());
            Assert.DoesNotContain("agent:local", invalid[0].GetRawText());
            Assert.All(invalid[1..], line => Assert.Equal(-32602, line.GetProperty("error").GetProperty("code").GetInt32()));
            Assert.Empty(store.Data.Chats);

            var created = Assert.Single(await AcpExchangeAsync(client, ct, ("session/new", new
            {
                cwd, mcpServers, configOptions = new[] { model, new { configId = "reasoning", value = "low" },
                    new { configId = "context", value = "long_context" }, new { configId = "stale", value = "ignored" } }
            })));
            var chat = Assert.Single(store.Data.Chats);
            var sessionId = chat.Id;
            Assert.Equal("thinking", Current(created, "model"));
            Assert.Equal("low", Current(created, "reasoning"));
            Assert.Equal("long_context", Current(created, "context"));
            Assert.Equal(("thinking", "low", "long_context"), (chat.LastModelUsed, chat.LastReasoningEffortUsed, chat.LastContextWindowTierUsed));
            var changed = await AcpExchangeAsync(client, ct,
                ("session/options", new { sessionId, cwd }),
                ("session/set_mode", new { sessionId, modeId = "autopilot" }),
                ("session/resume", new { sessionId, cwd, configOptions = new[] { new { configId = "mode", value = "autopilot" } } }),
                ("session/set_mode", new { sessionId, modeId = "allow-all" }),
                ("session/set_config_option", new { sessionId, configId = "model", value = "plain" }),
                ("session/set_config_option", new { sessionId, configId = "reasoning", value = "low" }),
                ("session/set_config_option", new { sessionId, configId = "model", value = "unknown" }));
            Assert.Equal("low", Current(changed[0], "reasoning"));
            Assert.Equal(-32002, changed[1].GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("autopilot", changed[2].GetProperty("result").GetProperty("modes").GetProperty("currentModeId").GetString());
            Assert.Equal("plain", Current(changed[4], "model"));
            Assert.Equal("autopilot", Current(changed[4], "mode"));
            Assert.Equal(2, changed[4].GetProperty("result").GetProperty("configOptions").GetArrayLength());
            foreach (var i in new[] { 3, 5, 6 })
                Assert.Equal(-32602, changed[i].GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("plain", chat.LastModelUsed);
            Assert.Null(chat.LastReasoningEffortUsed);
            Assert.Equal(ApprovalMode.AskFirst, chat.ApprovalMode);
            Assert.Equal("plain", store.Data.Settings.PreferredModel);
            Assert.Equal(ChatRunOptions.None, picker.DraftRunOptions);
            Assert.Null(picker.CurrentChat);

            picker.CurrentChat = chat;
            var onScreen = await AcpExchangeAsync(client, ct,
                ("session/load", new { sessionId, cwd, mcpServers, configOptions = new[] { model } }),
                ("session/set_config_option", new { sessionId, configId = "reasoning", value = "low" }));
            Assert.Equal("low", Current(onScreen[1], "reasoning"));
            Assert.Equal("thinking", picker.SelectedModel);
            Assert.Equal("low", picker.GetSelectedReasoningEffort());
            Assert.Equal("plain", store.Data.Settings.PreferredModel);

            store.Data.Settings.UseBYOKOnly = true;
            var restricted = await AcpExchangeAsync(client, ct,
                ("session/resume", new { sessionId, cwd }),
                ("session/set_config_option", new { sessionId, configId = "model", value = "plain" }));
            Assert.Equal(-32602, restricted[1].GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("thinking", chat.LastModelUsed);
            sessions.Release(picker);
        }, ct);

        static string? Current(JsonElement reply, string id) =>
            reply.GetProperty("result").GetProperty("configOptions").EnumerateArray()
                .Single(option => option.GetProperty("id").GetString() == id).GetProperty("currentValue").GetString();
    }

    [Fact]
    public async Task LocalApi_DesktopEditBlocksModelChangesButNotTheEditorsMode()
    {
        using var ui = HeadlessTestSession.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await ui.Dispatch(async () =>
        {
            var cwd = TestProfile.Root;
            using var host = DeferredSendHost.Create(new Chat
            {
                LocalApiWorkingDirectory = cwd, LastModelUsed = "thinking", LastReasoningEffortUsed = "low",
                LastContextWindowTierUsed = "default", Messages = [new() { Role = "user", Content = "Original", Model = "plain" }]
            });
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(host.DataStore, TestCopilot.Shared, registry);
            sessions.Retain(host.ViewModel);
            using var client = new LocalChatClient();
            host.Chat.LocalApiKeyId = await ConnectEditorAsync(sessions, client, ct);
            host.ViewModel.UpdateModelCapabilities([
                new ModelInfo { Id = "plain", Name = "Plain" },
                new ModelInfo { Id = "thinking", Name = "Thinking", SupportedReasoningEfforts = ["low", "high"] }
            ], new HashSet<string> { "thinking" });
            host.ViewModel.ApplyAvailableModels(["plain", "thinking"], "plain");
            host.BeginEdit(host.Chat.Messages.Single());
            Assert.True(host.ViewModel.IsEditingMessage);

            var sessionId = host.Chat.Id;
            var replies = await AcpExchangeAsync(client, ct,
                ("session/resume", new { sessionId, cwd, configOptions = new[] {
                    new { configId = "model", value = "plain" }, new { configId = "mode", value = "autopilot" } } }),
                ("session/set_config_option", new { sessionId, configId = "model", value = "plain" }),
                ("session/set_config_option", new { sessionId, configId = "reasoning", value = "high" }),
                ("session/set_config_option", new { sessionId, configId = "context", value = "long_context" }));

            Assert.Equal("autopilot", replies[0].GetProperty("result").GetProperty("modes").GetProperty("currentModeId").GetString());
            Assert.Equal("thinking", host.Chat.LastModelUsed);
            Assert.All(replies[1..], reply => Assert.Contains("session_editing", reply.GetProperty("error").GetProperty("message").GetString()));
            await host.ViewModel.CancelComposerEditCommand.ExecuteAsync(null);
            Assert.Equal(("thinking", "low", "default"), (host.Chat.LastModelUsed, host.Chat.LastReasoningEffortUsed, host.Chat.LastContextWindowTierUsed));
            Assert.Equal(ChatRunOptions.Autopilot, host.Chat.LocalApiRunOptions);
        }, ct);
    }

    private static async Task<Guid> ConnectEditorAsync(ChatSessionStore sessions, LocalChatClient client, CancellationToken ct)
    {
        var access = sessions.ProgrammaticAccess;
        _ = access.ListenForAcpAsync((_, _) => Task.FromResult(AcpAccessChoice.Once));
        await client.ConnectAgentAsync(new("editor", null, true), ct);
        return Assert.Single(access.Rows).Id;
    }

    private static async Task<JsonElement[]> AcpExchangeAsync(LocalChatClient client, CancellationToken ct,
        params (string Method, object Parameters)[] requests)
    {
        var lines = requests.Select((request, i) => JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = i + 1, method = request.Method, @params = request.Parameters
        }));
        using var input = new StringReader(string.Join('\n', lines.Prepend(
            """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":1}}""")));
        using var output = new StringWriter();
        await new AcpAgent(client, output).RunAsync(input, ct);
        return [.. output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))];
    }

    [Fact]
    public async Task LocalApi_DeleteChecksTheGrantAndNeverRemovesRelatedChatsOrJobs()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var project = new Project { Name = "Shared", WorkingDirectory = TestProfile.Root };
            var (key, token) = LocalChatServer.IssueKey(project);
            var (other, otherToken) = LocalChatServer.IssueKey(project);
            var chat = new Chat { ProjectId = project.Id, LocalApiKeyId = key.Id, Title = "From an editor" };
            chat.Messages.Add(new() { Role = "user", Content = "Stored prompt" });
            using var database = new ChatStore(Path.Combine(TestProfile.Root, $"acp-{chat.Id:N}.db"));
            var store = new DataStore(new AppData
            {
                Projects = [project], Chats = [chat],
                Settings = new UserSettings { LocalApiKeys = [key, other] }
            }, database);
            await store.SaveChatAsync(chat);
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), startBackgroundJobs: false);
            using var http = new HttpClient { BaseAddress = new Uri(main.SettingsVM.ProgrammaticAccess!.Address) };
            async Task<HttpStatusCode> Delete()
            {
                using var response = await http.PostAsync("sessions/delete", JsonContentFor(new { sessionId = chat.Id }));
                return response.StatusCode;
            }

            http.DefaultRequestHeaders.Authorization = new("Bearer", otherToken);
            Assert.Equal(HttpStatusCode.OK, await Delete());
            Assert.Same(chat, store.FindChat(chat.Id));
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            project.WorkingDirectory = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "moved-project")).FullName;
            Assert.Equal(HttpStatusCode.Forbidden, await Delete());
            project.WorkingDirectory = TestProfile.Root;
            chat.IsSessionActive = true;
            Assert.Equal(HttpStatusCode.Conflict, await Delete());
            chat.IsSessionActive = false;
            var child = new Chat { ProjectId = project.Id, ParentChatId = chat.Id };
            store.Data.Chats.Add(child);
            Assert.Equal(HttpStatusCode.Conflict, await Delete());
            Assert.Same(child, store.FindChat(child.Id));
            child.ParentChatId = null;
            await store.SaveChatAsync(child);
            var job = new BackgroundJob { ChatId = child.Id, SourceChatId = chat.Id };
            store.AddBackgroundJob(job);
            Assert.Equal(HttpStatusCode.Conflict, await Delete());
            Assert.Same(job, Assert.Single(store.SnapshotBackgroundJobs()));
            store.RemoveBackgroundJob(job);

            Assert.Equal(1, database.GetStoredMessageCount(chat.Id));
            Assert.Equal(HttpStatusCode.OK, await Delete());
            Assert.Same(child, Assert.Single(store.Data.Chats));
            Assert.Equal(child.Id, Assert.Single(database.LoadChats()).Chat.Id);
            Assert.Equal(0, database.GetStoredMessageCount(chat.Id));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LocalApi_TheFirstSessionCanStartAsSoonAsTheLoginReplyIsVisible()
    {
        using var ui = HeadlessTestSession.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await ui.Dispatch(async () =>
        {
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(new DataStore(new AppData()), TestCopilot.Shared, registry);
            _ = sessions.ProgrammaticAccess.ListenForAcpAsync((_, _) => Task.FromResult(AcpAccessChoice.Once));
            using var client = new LocalChatClient();
            // Deliver the editor's next request inline, before the login response's WriteLine returns.
            var next = new TaskCompletionSource<string?>();
            using var input = new LoginInput(next.Task);
            using var output = new LoginOutput(() => next.SetResult(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 3, method = "session/new", @params = new { cwd = TestProfile.Root, mcpServers = new object[0] }
            })));
            await Task.Run(() => new AcpAgent(client, output).RunAsync(input, timeout.Token)).WaitAsync(timeout.Token);
            var response = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Last();
            var message = JsonSerializer.Deserialize<JsonElement>(response);
            Assert.True(message.TryGetProperty("result", out var result), response);
            Assert.True(result.GetProperty("sessionId").TryGetGuid(out _));
        }, timeout.Token);
    }

    private sealed class LoginInput(Task<string?> next) : StringReader("""
        {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}
        {"jsonrpc":"2.0","id":2,"method":"authenticate","params":{"methodId":"lumi"}}
        """)
    {
        private int _line;
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            ++_line == 3 ? new(next) : base.ReadLineAsync(cancellationToken);
    }

    private sealed class LoginOutput(Action startSession) : StringWriter
    {
        private int _line;
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (++_line == 2)
                startSession();
        }
    }

    [Fact]
    public async Task LocalApi_RememberedApplicationGetsAFreshBearerForItsOwnChatsUntilRevoked()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var project = new Project { Name = "Selected", WorkingDirectory = TestProfile.Root };
            var store = new DataStore(new AppData { Projects = [project] });
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            var access = sessions.ProgrammaticAccess;
            var client = new AcpAccessRequest("editor", "My editor", true);
            var launcher = new AcpLauncher(Path.Combine(TestProfile.Root, "editor.exe"), "approved-build");
            using var lifetime = new CancellationTokenSource();
            var grant = await access.ConnectAsync(client, launcher, () => { }, (approval, _) =>
            {
                approval.Scope = approval.Scopes.Single(x => x.Value == project.Id);
                Assert.Equal(project.WorkingDirectory, approval.Folder);
                approval.RememberCommand.Execute(null);
                return approval.Decision;
            }, lifetime.Token);
            Assert.NotNull(grant.Token);
            using var http = new HttpClient();
            async Task<HttpResponseMessage> Open(AcpAccessReply ticket, object options)
            {
                http.DefaultRequestHeaders.Authorization = new("Bearer", ticket.Token);
                return await http.PostAsync($"http://127.0.0.1:{ticket.Port}/sessions", JsonContentFor(options));
            }

            (await Open(grant, new { cwd = TestProfile.Root })).EnsureSuccessStatusCode();
            var chat = Assert.Single(store.Data.Chats);
            Assert.Equal(project.Id, chat.ProjectId);
            var json = JsonSerializer.Serialize(store.CreateIndexSnapshot(), AppDataJsonContext.Default.AppData);
            Assert.DoesNotContain(grant.Token, json);
            lifetime.Cancel();
            await WaitUntilAsync(() => access.Address.Length == 0);

            var data = JsonSerializer.Deserialize(json, AppDataJsonContext.Default.AppData)!;
            data.Chats = [chat];
            using var nextRegistry = new ChatSurfaceRegistry();
            using var reopened = new ChatSessionStore(new DataStore(data), TestCopilot.Shared, nextRegistry);
            var restored = reopened.ProgrammaticAccess;
            var closed = false;
            Task<AcpAccessReply> Silent(AcpLauncher? source, string? name = null) =>
                restored.ConnectAsync(new(name, null, false), source, () => closed = true,
                    (_, _) => throw new InvalidOperationException("A session must not prompt for access."), CancellationToken.None);

            Assert.Null((await Silent(null, client.Name)).Token);
            Assert.Null((await Silent(launcher with { Fingerprint = "different-build" }, client.Name)).Token);
            Assert.Null((await Silent(launcher with { Executable = launcher.Executable + ".copy" }, client.Name)).Token);
            Assert.Empty(restored.Address);

            var fresh = await Silent(launcher);
            Assert.NotNull(fresh.Token);
            Assert.NotEqual(grant.Token, fresh.Token);
            (await Open(fresh, new { sessionId = chat.Id })).EnsureSuccessStatusCode();
            (await Open(await Silent(launcher, "Editor"), new { sessionId = chat.Id })).EnsureSuccessStatusCode();
            Assert.Equal("My editor", Assert.Single(restored.Rows).Prefix);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await Open(grant with { Port = fresh.Port }, new { sessionId = chat.Id })).StatusCode);
            data.Projects.Single().WorkingDirectory = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "new-root")).FullName;
            Assert.Null((await Silent(launcher)).Token);
            data.Projects.Single().WorkingDirectory = TestProfile.Root;
            await restored.RevokeKeyCommand.ExecuteAsync(Assert.Single(restored.Rows));
            Assert.True(closed);
            Assert.Empty(data.Settings.AcpGrants);
            Assert.Empty(restored.Address);
            Assert.Null((await Silent(launcher)).Token);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LocalApi_AnEditorUpdateNeedsConsentAndItsLiveGrantCanBeRevokedSeparately()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            var store = new DataStore(new AppData());
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            var access = sessions.ProgrammaticAccess;
            var launcher = new AcpLauncher(Path.Combine(TestProfile.Root, "SampleEditor.exe"), "original");
            using var first = new CancellationTokenSource();
            var prompts = 0;
            Task<AcpAccessChoice> Approve(AcpApprovalViewModel approval, CancellationToken _)
            {
                prompts++;
                Assert.Equal("SampleEditor", approval.ClientTitle);
                approval.RememberCommand.Execute(null);
                return approval.Decision;
            }

            var client = new AcpAccessRequest(null, null, true);
            var original = await access.ConnectAsync(client, launcher, () => { }, Approve, first.Token);
            Assert.NotNull(original.Token);
            var originalId = Assert.Single(access.Rows).Id;
            first.Cancel();
            await WaitUntilAsync(() => access.Address.Length == 0);

            var disconnected = false;
            var updated = await access.ConnectAsync(client, launcher with { Fingerprint = "updated" },
                () => disconnected = true, Approve, CancellationToken.None);
            Assert.NotNull(updated.Token);
            Assert.Equal(2, prompts);
            var connected = Assert.Single(access.Rows, row => row.IsConnected);
            Assert.NotEqual(originalId, connected.Id);
            await access.RevokeKeyCommand.ExecuteAsync(connected);
            Assert.True(disconnected);
            Assert.Equal(originalId, Assert.Single(access.Rows).Id);
            Assert.Empty(access.Address);
        }, CancellationToken.None);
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
        public void ResetAfterReconnect() => ViewModel.ResetAfterReconnect(TestCopilot.Shared);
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
