using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Xunit;

namespace Lumi.Tests;

public sealed class ByokSubagentIntegrationTests
{
    [SkippableFact, Trait("Category", "Integration")]
    public async Task SameEndpointModelReceivesSubagentInferenceOnCreateAndResume()
    {
        Skip.If(Environment.GetEnvironmentVariable("LUMI_INTEGRATION_TESTS") != "1",
            "Set LUMI_INTEGRATION_TESTS=1 to run the isolated native runtime test.");
        var root = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "byok-subagents")).FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var inference = new DelegatingInference();
        var runtime = RuntimeConnection.ForSpawnedStdio(TestCopilot.BundledRuntimePath);
        runtime.BaseDirectory = Path.Combine(root, "copilot");
        runtime.WorkingDirectory = root;
        await using var client = new CopilotClient(new CopilotClientOptions
        {
            Mode = CopilotClientMode.Empty,
            Runtime = runtime,
            GitHub = new ClientGitHubOptions { UseLoggedInUser = false },
            Models = new ClientModelOptions { RequestHandler = inference },
            Observability = new ClientObservabilityOptions { LogLevel = CopilotLogLevel.Error }
        });
        await client.StartAsync(ct);

        var endpoint = new ByokEndpoint
        {
            Id = "foundry", Name = "Synthetic Foundry endpoint", ProviderType = "openai", WireApi = "responses",
            BaseUrl = "https://byok-subagents.test/v1", ApiKeyMode = ByokApiKeyMode.Stored,
            ApiKey = "synthetic-byok-key"
        };
        var astra = new ByokModel { Id = "astra-entry", EndpointId = endpoint.Id, ModelId = "astra-deployment", DisplayName = "Astra" };
        var sol = new ByokModel { Id = "sol-entry", EndpointId = endpoint.Id, ModelId = "sol-deployment", DisplayName = "Sol" };
        var settings = new UserSettings { ByokEndpoints = [endpoint], ByokModels = [astra, sol] };
        var route = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(astra));
        Assert.True(route.IsByok);
        var models = ByokConfigHelper.GetSessionEndpointModels(settings, route.ByokModel?.EndpointId);
        var hooks = ChatViewModel.BuildSessionHooks(models);
        var create = SessionConfigBuilder.Build(
            null, route.WireModelId, root, null, [], [], [], null, null, null, hooks,
            provider: route.Provider, enableCapabilityDiscovery: false,
            providerModelId: astra.Id, byokEndpointModels: models);
        create.Tools.AvailableTools = ["task"];
        string id;
        await using (var session = await client.CreateSessionAsync(create, ct))
        {
            id = session.SessionId;
            inference.Begin(sol.DisplayName);
            await VerifyDelegation(session);
        }

        await using (var resumed = await Resume())
        {
            inference.Begin(sol.ModelId);
            await VerifyDelegation(resumed);

            var rootMessages = (await resumed.GetEventsAsync(ct)).OfType<UserMessageEvent>()
                .Count(evt => ChatViewModel.IsRootAgentEvent(evt));
            inference.Begin(sol.ModelId, delegateFromRoot: false);
            var started = await resumed.Rpc.Tasks.StartAgentAsync("general-purpose",
                "Return the synthetic child marker.", "Direct continuation", "Continue the synthetic task", cancellationToken: ct);
            Assert.False(string.IsNullOrWhiteSpace(started.AgentId));
            await resumed.Rpc.Tasks.WaitForPendingAsync(ct);
            var tasks = await resumed.Rpc.Tasks.ListAsync(ct);
            var direct = Assert.Single(tasks.Tasks.OfType<Microsoft.Copilot.Rpc.TaskInfoAgent>(),
                task => task.Id == started.AgentId);
            var events = await resumed.GetEventsAsync(ct);
            var directStarts = events.OfType<SubagentStartedEvent>()
                .Where(evt => evt.AgentId == started.AgentId).ToArray();
            Assert.True(directStarts.Length > 0,
                $"No direct start event; registry status={direct.Status}, toolCallId={direct.ToolCallId}");
            Assert.Equal(direct.ToolCallId, directStarts[0].Data.ToolCallId);
            Assert.Equal(Microsoft.Copilot.Rpc.TaskStatus.Idle, direct.Status);
            var followUp = await resumed.Rpc.Tasks.SendMessageAsync(started.AgentId, "Continue the fixture.", cancellationToken: ct);
            Assert.True(followUp.Sent, followUp.Error);
            await resumed.Rpc.Tasks.WaitForPendingAsync(ct);
            Assert.Equal(2, inference.Requests.Count(request => request.AgentId == started.AgentId));
            Assert.Equal(rootMessages, (await resumed.GetEventsAsync(ct)).OfType<UserMessageEvent>()
                .Count(evt => ChatViewModel.IsRootAgentEvent(evt)));
        }

        sol.IsEnabled = false;
        await using (var resumed = await Resume())
        {
            Assert.Equal(id, resumed.SessionId);
            inference.Begin($"{ByokConfigHelper.SessionProviderName}/{sol.Id}");
            await SendProbe(resumed);
            Assert.DoesNotContain(inference.Requests, request => request.IsChild);
        }

        Task<CopilotSession> Resume()
        {
            var enabled = ByokConfigHelper.GetSessionEndpointModels(settings, endpoint.Id);
            var config = SessionConfigBuilder.BuildForResume(
                null, route.WireModelId, root, null, [], [], [], null, null, null, ChatViewModel.BuildSessionHooks(enabled),
                provider: route.Provider, enableCapabilityDiscovery: false,
                providerModelId: astra.Id, byokEndpointModels: enabled);
            config.Tools.AvailableTools = ["task"];
            return client.ResumeSessionAsync(id, config, ct);
        }

        async Task VerifyDelegation(CopilotSession session)
        {
            await SendProbe(session);
            var requests = inference.Requests.ToArray();
            Assert.True(requests.Any(request => request.IsChild),
                string.Join("\n", requests.SelectMany(request => request.ToolResults)));
            Assert.Equal("sol-deployment", Assert.Single(requests, request => request.IsChild).Model);
        }

        async Task SendProbe(CopilotSession session)
        {
            var result = await session.SendAndWaitAsync(new MessageOptions { Prompt = "Delegate this fixture." },
                TimeSpan.FromSeconds(30), ct);
            Assert.Equal("DELEGATION_COMPLETE", result?.Data.Content);
            Assert.All(inference.Requests.Where(request => !request.IsChild),
                request => Assert.Equal("astra-deployment", request.Model));
        }
    }

    private sealed class DelegatingInference : CopilotRequestHandler
    {
        private int _rootRequests;
        private bool _delegateFromRoot;
        private string _requestedModel = "";
        public ConcurrentQueue<(bool IsChild, string? Model, string[] ToolResults, string? AgentId)> Requests { get; } = new();

        public void Begin(string requestedModel, bool delegateFromRoot = true)
        {
            _rootRequests = 0;
            _requestedModel = requestedModel;
            _delegateFromRoot = delegateFromRoot;
            Requests.Clear();
        }

        protected override async Task<HttpResponseMessage> SendRequestAsync(
            HttpRequestMessage request, CopilotRequestContext context)
        {
            Assert.Equal("https://byok-subagents.test/v1/responses", request.RequestUri?.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(context.CancellationToken));
            var model = body.RootElement.GetProperty("model").GetString();
            var isChild = !string.IsNullOrEmpty(context.ParentAgentId);
            Requests.Enqueue((isChild, model, body.RootElement.GetProperty("input").EnumerateArray()
                .Where(item => item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output")
                .Select(item => item.GetRawText()).ToArray(), context.AgentId));
            var delegateTask = _delegateFromRoot && !isChild && Interlocked.Increment(ref _rootRequests) == 1;
            var id = Guid.NewGuid().ToString("N");
            var text = isChild ? "CHILD_COMPLETE" : "DELEGATION_COMPLETE";
            var item = delegateTask
                ? new JsonObject
                {
                    ["type"] = "function_call", ["id"] = "fc_" + id, ["call_id"] = "call_" + id,
                    ["name"] = "task", ["status"] = "completed",
                    ["arguments"] = JsonSerializer.Serialize(new
                    {
                        agent_type = "general-purpose", name = "Routing probe", description = "Check model routing",
                        prompt = "Return the synthetic child marker.", mode = "sync", model = _requestedModel
                    })
                }
                : new JsonObject
                {
                    ["type"] = "message", ["id"] = "msg_" + id, ["role"] = "assistant", ["status"] = "completed",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "output_text", ["text"] = text, ["annotations"] = new JsonArray()
                    })
                };
            var events = new StringBuilder();
            void Add(string type, JsonObject data)
            {
                data["type"] = type;
                events.Append("event: ").Append(type).Append("\ndata: ").Append(data.ToJsonString()).Append("\n\n");
            }
            JsonObject Response(string status) => new()
            {
                ["id"] = "resp_" + id, ["object"] = "response", ["status"] = status, ["output"] = new JsonArray()
            };
            Add("response.created", new JsonObject { ["response"] = Response("in_progress") });
            Add("response.output_item.added", new JsonObject { ["output_index"] = 0, ["item"] = item.DeepClone() });
            if (!delegateTask)
                Add("response.output_text.delta", new JsonObject
                {
                    ["output_index"] = 0, ["item_id"] = "msg_" + id, ["content_index"] = 0, ["delta"] = text
                });
            Add("response.output_item.done", new JsonObject { ["output_index"] = 0, ["item"] = item });
            Add("response.completed", new JsonObject
            {
                ["response"] = new JsonObject
                {
                    ["id"] = "resp_" + id, ["object"] = "response", ["status"] = "completed",
                    ["output"] = new JsonArray(item.DeepClone()),
                    ["usage"] = new JsonObject { ["input_tokens"] = 20, ["output_tokens"] = 5, ["total_tokens"] = 25 }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(events.ToString(), Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
