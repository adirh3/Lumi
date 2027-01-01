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
        var catalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings, activeModelToken: route.SelectionToken, ct: ct);
        var hooks = ChatViewModel.BuildSessionHooks(catalog.RegisteredModels);
        var create = SessionConfigBuilder.Build(
            null, route.SessionModelId, root, null, [], [], [], null, null, null, hooks,
            enableCapabilityDiscovery: false, byokCatalog: catalog, disableGitHubCapi: true);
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
        }

        sol.IsEnabled = false;
        await using (var resumed = await Resume())
        {
            Assert.Equal(id, resumed.SessionId);
            inference.Begin(ByokConfigHelper.GetSessionModelId(sol));
            await SendProbe(resumed);
            Assert.DoesNotContain(inference.Requests, request => request.IsChild);
        }

        async Task<CopilotSession> Resume()
        {
            var currentCatalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings, activeModelToken: route.SelectionToken, ct: ct);
            var config = SessionConfigBuilder.BuildForResume(
                null, route.SessionModelId, root, null, [], [], [], null, null, null,
                ChatViewModel.BuildSessionHooks(currentCatalog.RegisteredModels),
                enableCapabilityDiscovery: false, byokCatalog: currentCatalog, disableGitHubCapi: true);
            config.Tools.AvailableTools = ["task"];
            return await client.ResumeSessionAsync(id, config, ct);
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

    [SkippableTheory, Trait("Category", "Integration")]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SubagentFollowsItsOwnModelsVisionChoice_InANewChatAndAReopenedOne(bool chatVision, bool subagentVision)
    {
        Skip.If(Environment.GetEnvironmentVariable("LUMI_INTEGRATION_TESTS") != "1",
            "Set LUMI_INTEGRATION_TESTS=1 to run the isolated native runtime test.");
        var root = Directory.CreateDirectory(
            Path.Combine(TestProfile.Root, $"byok-subagent-vision-{subagentVision}")).FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var picture = Path.Combine(root, "dot.png");
        await File.WriteAllBytesAsync(picture, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9ZQMcAAAAASUVORK5CYII="), ct);
        var inference = new DelegatingInference { PictureForChild = picture };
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
        var chatModel = new ByokModel
        {
            Id = "chat-entry", EndpointId = endpoint.Id, ModelId = "chat-deployment", DisplayName = "Chat",
            SupportsVisionOverride = chatVision, DefaultContextWindowTokens = 200_000
        };
        var subagentModel = new ByokModel
        {
            Id = "sub-entry", EndpointId = endpoint.Id, ModelId = "sub-deployment", DisplayName = "Sub",
            SupportsVisionOverride = subagentVision, DefaultContextWindowTokens = 200_000
        };
        var settings = new UserSettings { ByokEndpoints = [endpoint], ByokModels = [chatModel, subagentModel] };
        var route = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(chatModel));
        var catalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings, activeModelToken: route.SelectionToken, ct: ct);
        var hooks = ChatViewModel.BuildSessionHooks(catalog.RegisteredModels);

        var create = SessionConfigBuilder.Build(
            null, route.SessionModelId, root, null, [], [], [], null, null, null, hooks,
            enableCapabilityDiscovery: false, byokCatalog: catalog, disableGitHubCapi: true);
        create.Tools.AvailableTools = ["task", "view"];
        string id;
        await using (var session = await client.CreateSessionAsync(create, ct))
        {
            id = session.SessionId;
            await VerifySubagent(session);
        }

        var resume = SessionConfigBuilder.BuildForResume(
            null, route.SessionModelId, root, null, [], [], [], null, null, null, hooks,
            enableCapabilityDiscovery: false, byokCatalog: catalog, disableGitHubCapi: true);
        resume.Tools.AvailableTools = ["task", "view"];
        await using (var resumed = await client.ResumeSessionAsync(id, resume, ct))
        {
            // A chat sets its model again whenever it's reopened.
            await resumed.SetModelAsync(route.SessionModelId!, SessionConfigBuilder.CreateSetModelOptions(
                route.SelectionToken, null, null,
                ByokConfigHelper.BuildModelCapabilitiesOverride(route.ByokModel, null), route.ByokModel), ct);
            await VerifySubagent(resumed);
        }

        async Task VerifySubagent(CopilotSession session)
        {
            inference.Begin(subagentModel.DisplayName);
            await session.SendAndWaitAsync(new MessageOptions { Prompt = "Delegate this fixture." },
                TimeSpan.FromSeconds(30), ct);
            var afterOpening = Assert.Single(inference.Requests, request => request.IsChild && request.ToolResults.Length > 0);
            Assert.Equal("sub-deployment", afterOpening.Model);
            Assert.Equal(subagentVision, afterOpening.HasPicture);
        }
    }

    private sealed class DelegatingInference : CopilotRequestHandler
    {
        private int _rootRequests;
        private string _requestedModel = "";
        public ConcurrentQueue<(bool IsChild, string? Model, string[] ToolResults, bool HasPicture)> Requests { get; } = new();

        /// <summary>A picture the sub-agent opens before it answers.</summary>
        public string? PictureForChild { get; init; }

        public void Begin(string requestedModel)
        {
            _rootRequests = 0;
            _requestedModel = requestedModel;
            Requests.Clear();
        }

        protected override async Task<HttpResponseMessage> SendRequestAsync(
            HttpRequestMessage request, CopilotRequestContext context)
        {
            Assert.Equal("https://byok-subagents.test/v1/responses", request.RequestUri?.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(context.CancellationToken));
            var model = body.RootElement.GetProperty("model").GetString();
            var isChild = !string.IsNullOrEmpty(context.ParentAgentId);
            var input = body.RootElement.GetProperty("input");
            var toolResults = input.EnumerateArray()
                .Where(item => item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output")
                .Select(item => item.GetRawText()).ToArray();
            Requests.Enqueue((isChild, model, toolResults, input.GetRawText().Contains("input_image")));
            var delegateTask = !isChild && Interlocked.Increment(ref _rootRequests) == 1;
            var openPicture = isChild && PictureForChild is not null && toolResults.Length == 0;
            var callsTool = delegateTask || openPicture;
            var id = Guid.NewGuid().ToString("N");
            var text = isChild ? "CHILD_COMPLETE" : "DELEGATION_COMPLETE";
            var item = callsTool
                ? new JsonObject
                {
                    ["type"] = "function_call", ["id"] = "fc_" + id, ["call_id"] = "call_" + id,
                    ["name"] = openPicture ? "view" : "task", ["status"] = "completed",
                    ["arguments"] = openPicture
                        ? JsonSerializer.Serialize(new { path = PictureForChild })
                        : JsonSerializer.Serialize(new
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
            if (!callsTool)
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

    [SkippableFact, Trait("Category", "Integration")]
    public async Task MultiProviderSession_SwitchesBetweenEndpointsInOneSessionWithoutReplay()
    {
        Skip.If(Environment.GetEnvironmentVariable("LUMI_INTEGRATION_TESTS") != "1",
            "Set LUMI_INTEGRATION_TESTS=1 to run the isolated native runtime test.");
        var root = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "multi-provider-switch")).FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var inference = new MultiEndpointInference();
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

        var epA = new ByokEndpoint
        {
            Id = "provider-a", Name = "Provider A", ProviderType = "openai", WireApi = "responses",
            BaseUrl = "https://provider-a.test/v1", ApiKeyMode = ByokApiKeyMode.Stored, ApiKey = "secret-a"
        };
        var epB = new ByokEndpoint
        {
            Id = "provider-b", Name = "Provider B", ProviderType = "openai", WireApi = "responses",
            BaseUrl = "https://provider-b.test/v1", ApiKeyMode = ByokApiKeyMode.Stored, ApiKey = "secret-b"
        };
        var modelA = new ByokModel { Id = "model-a", EndpointId = epA.Id, ModelId = "wire-model-a", DisplayName = "Model A" };
        var modelB = new ByokModel { Id = "model-b", EndpointId = epB.Id, ModelId = "wire-model-b", DisplayName = "Model B" };
        var settings = new UserSettings
        {
            UseBYOKOnly = true,
            ByokEndpoints = [epA, epB],
            ByokModels = [modelA, modelB]
        };

        var routeA = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(modelA));
        var routeB = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(modelB));
        var catalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings, activeModelToken: routeA.SelectionToken, ct: ct);

        var create = SessionConfigBuilder.Build(
            null, routeA.SessionModelId, root, null, [], [], [], null, null, null, null,
            enableCapabilityDiscovery: false, byokCatalog: catalog, disableGitHubCapi: true);
        create.Tools.AvailableTools = [];

        await using var session = await client.CreateSessionAsync(create, ct);
        var originalSessionId = session.SessionId;

        // Turn 1 on Provider A
        var reply1 = await session.SendAndWaitAsync(new MessageOptions { Prompt = "Remember alpha-token-1." }, TimeSpan.FromSeconds(30), ct);
        Assert.Equal("REPLY_FROM_PROVIDER_A", reply1?.Data.Content);

        // Switch in-place to Provider B (same session, no teardown or replay)
        var switchToB = await SessionModelSwitch.SwitchAsync(
            session, routeB, SessionConfigBuilder.CreateSetModelOptions(routeB.SelectionToken, null, null), ct);
        Assert.False(switchToB.Deferred);

        var reply2 = await session.SendAndWaitAsync(new MessageOptions { Prompt = "Now reply from B." }, TimeSpan.FromSeconds(30), ct);
        Assert.Equal("REPLY_FROM_PROVIDER_B", reply2?.Data.Content);
        Assert.Equal(originalSessionId, session.SessionId);

        // Switch back in-place to Provider A
        var switchToA = await SessionModelSwitch.SwitchAsync(
            session, routeA, SessionConfigBuilder.CreateSetModelOptions(routeA.SelectionToken, null, null), ct);
        Assert.False(switchToA.Deferred);

        var reply3 = await session.SendAndWaitAsync(new MessageOptions { Prompt = "Final check on A." }, TimeSpan.FromSeconds(30), ct);
        Assert.Equal("REPLY_FROM_PROVIDER_A", reply3?.Data.Content);
        Assert.Equal(originalSessionId, session.SessionId);

        var requests = inference.Requests.ToArray();
        Assert.Equal(3, requests.Length);

        Assert.Equal("https://provider-a.test/v1/responses", requests[0].Url);
        Assert.Equal("Bearer secret-a", requests[0].Auth);
        Assert.Equal("wire-model-a", requests[0].Model);

        Assert.Equal("https://provider-b.test/v1/responses", requests[1].Url);
        Assert.Equal("Bearer secret-b", requests[1].Auth);
        Assert.Equal("wire-model-b", requests[1].Model);
        Assert.Contains("alpha-token-1", requests[1].Body);

        Assert.Equal("https://provider-a.test/v1/responses", requests[2].Url);
        Assert.Equal("Bearer secret-a", requests[2].Auth);
        Assert.Equal("wire-model-a", requests[2].Model);
        Assert.Contains("REPLY_FROM_PROVIDER_B", requests[2].Body);
    }

    [SkippableFact, Trait("Category", "Integration")]
    public async Task GhcpStartedSession_SpawnsByokSubagent_AndSwitchesGhcpToByokAndBackInOneSession()
    {
        Skip.If(Environment.GetEnvironmentVariable("LUMI_INTEGRATION_TESTS") != "1",
            "Set LUMI_INTEGRATION_TESTS=1 to run the live GHCP + BYOK runtime test.");

        using var byokServer = new LoopbackResponsesServer();
        var root = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "ghcp-plus-byok")).FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;

        var runtime = RuntimeConnection.ForSpawnedStdio(TestCopilot.BundledRuntimePath);
        runtime.BaseDirectory = Path.Combine(root, "copilot");
        runtime.WorkingDirectory = root;
        await using var client = new CopilotClient(new CopilotClientOptions
        {
            Mode = CopilotClientMode.Empty,
            Runtime = runtime,
            GitHub = new ClientGitHubOptions { UseLoggedInUser = true },
            Observability = new ClientObservabilityOptions { LogLevel = CopilotLogLevel.Error }
        });
        await client.StartAsync(ct);

        var authStatus = await client.GetAuthStatusAsync(ct);
        Skip.If(!authStatus.IsAuthenticated, "Live GitHub Copilot authentication is required.");

        var availableCopilotModels = await client.ListModelsAsync(ct);
        var ghcpModel = availableCopilotModels
            .FirstOrDefault(m => string.Equals(m.Id, "gpt-6-luna", StringComparison.OrdinalIgnoreCase))?.Id
            ?? availableCopilotModels.FirstOrDefault(m => !string.Equals(m.Id, "auto", StringComparison.OrdinalIgnoreCase))?.Id;
        Skip.If(string.IsNullOrWhiteSpace(ghcpModel), "No GitHub Copilot model available.");

        var endpoint = new ByokEndpoint
        {
            Id = "loopback-byok",
            Name = "Loopback BYOK",
            ProviderType = "openai",
            WireApi = "responses",
            BaseUrl = byokServer.BaseUrl,
            ApiKeyMode = ByokApiKeyMode.Stored,
            ApiKey = "loopback-secret-key",
            IsEnabled = true
        };
        var byokModel = new ByokModel
        {
            Id = "synth-sub",
            EndpointId = endpoint.Id,
            ModelId = "wire-synth-sub",
            DisplayName = "SynthSub",
            IsEnabled = true
        };
        var settings = new UserSettings
        {
            UseBYOKOnly = false,
            ByokEndpoints = [endpoint],
            ByokModels = [byokModel]
        };

        var byokRoute = ByokConfigHelper.ResolveSessionModelRoute(settings, ByokConfigHelper.BuildModelToken(byokModel));
        var ghcpRoute = ByokConfigHelper.ResolveSessionModelRoute(settings, ghcpModel);
        var catalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings, ct: ct);
        var hooks = ChatViewModel.BuildSessionHooks(catalog.RegisteredModels, allowBareSubagentAliases: false);

        // Start a session on a real GitHub Copilot model with the BYOK catalog registered.
        var create = SessionConfigBuilder.Build(
            systemPrompt: null,
            model: ghcpModel,
            workingDirectory: root,
            mcpPlan: null,
            skillDirectories: [],
            customAgents: [],
            tools: [],
            reasoningEffort: null,
            userInputHandler: null,
            onPermission: null,
            hooks: hooks,
            enableCapabilityDiscovery: false,
            byokCatalog: catalog,
            disableGitHubCapi: false);
        create.Tools.AvailableTools = ["task"];

        await using var session = await client.CreateSessionAsync(create, ct);
        var originalSessionId = session.SessionId;

        // 1. GHCP-started session spawns a BYOK subagent via `task` using its canonical byok: token.
        byokServer.NextReply = "HELLO_FROM_SYNTH_SUBAGENT_9471";
        var subagentReply = await session.SendAndWaitAsync(new MessageOptions
        {
            Prompt = $"Delegate this to the `task` tool rather than answering yourself, because this test verifies subagent routing to another configured model. Call `task` with agent_type=\"general-purpose\", mode=\"sync\", model=\"{byokRoute.SelectionToken}\", name=\"EchoCheck\", description=\"Run model routing check\", prompt=\"Reply with your test greeting.\" Wait for the tool result and output the subagent's exact reply verbatim."
        }, TimeSpan.FromSeconds(90), ct);

        Assert.Equal(originalSessionId, session.SessionId);
        Assert.Contains("HELLO_FROM_SYNTH_SUBAGENT_9471", subagentReply?.Data.Content ?? string.Empty, StringComparison.Ordinal);
        var subagentReq = Assert.Single(byokServer.Requests);
        Assert.Equal("Bearer loopback-secret-key", subagentReq.Auth);
        Assert.Equal("wire-synth-sub", subagentReq.Model);

        // 2. Switch the SAME session in-place from GHCP -> BYOK without teardown or replay.
        var switchToByok = await SessionModelSwitch.SwitchAsync(
            session, byokRoute, SessionConfigBuilder.CreateSetModelOptions(byokRoute.SelectionToken, null, null), ct);
        Assert.False(switchToByok.Deferred);

        byokServer.NextReply = "BYOK_DIRECT_TURN_MARKER_4820";
        var byokTurnReply = await session.SendAndWaitAsync(
            new MessageOptions { Prompt = "Direct turn on BYOK model." }, TimeSpan.FromSeconds(30), ct);
        Assert.Equal(originalSessionId, session.SessionId);
        Assert.Equal("BYOK_DIRECT_TURN_MARKER_4820", byokTurnReply?.Data.Content);

        var allReqs = byokServer.Requests.ToArray();
        Assert.Equal(2, allReqs.Length);
        Assert.Equal("Bearer loopback-secret-key", allReqs[1].Auth);
        Assert.Equal("wire-synth-sub", allReqs[1].Model);
        Assert.Contains("HELLO_FROM_SYNTH_SUBAGENT_9471", allReqs[1].Body, StringComparison.Ordinal);

        // 3. Switch the SAME session in-place back from BYOK -> GHCP and verify GHCP sees the BYOK turn's reply.
        var switchBackToGhcp = await SessionModelSwitch.SwitchAsync(
            session, ghcpRoute, SessionConfigBuilder.CreateSetModelOptions(ghcpModel, null, null), ct);
        Assert.False(switchBackToGhcp.Deferred);

        var ghcpFollowUp = await session.SendAndWaitAsync(
            new MessageOptions { Prompt = "Repeat verbatim the exact marker string from your immediately previous assistant message (the one containing 4820). Output only that marker." },
            TimeSpan.FromSeconds(60), ct);
        Assert.Equal(originalSessionId, session.SessionId);
        Assert.Contains("BYOK_DIRECT_TURN_MARKER_4820", ghcpFollowUp?.Data.Content ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(2, byokServer.Requests.Count); // Turn 3 went to GHCP, not BYOK.

        Assert.False((await SessionModelSwitch.SwitchAsync(session, byokRoute, new SetModelOptions(), ct)).Deferred);
        var replyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byokServer.BeforeReply = () =>
        {
            replyStarted.TrySetResult();
            return releaseReply.Task;
        };
        var inFlight = session.SendAndWaitAsync(
            new MessageOptions { Prompt = "Continue the BYOK fixture." }, TimeSpan.FromSeconds(30), ct);
        try
        {
            await replyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var disabled = await session.Rpc.Options.UpdateAsync(
                github: new Microsoft.Copilot.Rpc.SessionUpdateGitHubOptions { Capi = new() { Enabled = false } },
                cancellationToken: ct);
            Assert.True(disabled.Success);
            var afterDisable = await session.Rpc.Model.ListAsync(cancellationToken: ct);
            Assert.DoesNotContain(afterDisable.List, entry => entry.GetProperty("id").GetString() == ghcpModel);
        }
        finally
        {
            byokServer.BeforeReply = null;
            releaseReply.TrySetResult();
        }
        Assert.Equal("BYOK_DIRECT_TURN_MARKER_4820", (await inFlight)?.Data.Content);

        // 4. Verify UseBYOKOnly toggle true -> false on resume re-enables CAPI in the same session.
        var byokOnlyCreate = SessionConfigBuilder.Build(
            null, byokRoute.SessionModelId, root, null, [], [], [], null, null, null, null,
            enableCapabilityDiscovery: false, byokCatalog: catalog, disableGitHubCapi: true);
        byokOnlyCreate.Tools.AvailableTools = [];
        string byokOnlySessionId;
        await using (var byokOnlySession = await client.CreateSessionAsync(byokOnlyCreate, ct))
        {
            byokOnlySessionId = byokOnlySession.SessionId;
            byokServer.NextReply = "BYOK_ONLY_TURN_7712";
            var r1 = await byokOnlySession.SendAndWaitAsync(new MessageOptions { Prompt = "Hello BYOK only." }, TimeSpan.FromSeconds(30), ct);
            Assert.Equal("BYOK_ONLY_TURN_7712", r1?.Data.Content);
        }

        // Resume the SAME session with disableGitHubCapi: false and switch to GHCP.
        var reenabledResume = SessionConfigBuilder.BuildForResume(
            null, ghcpModel, root, null, [], [], [], null, null, null, null,
            enableCapabilityDiscovery: false, byokCatalog: catalog, disableGitHubCapi: false);
        reenabledResume.Tools.AvailableTools = [];
        await using (var resumed = await client.ResumeSessionAsync(byokOnlySessionId, reenabledResume, ct))
        {
            Assert.Equal(byokOnlySessionId, resumed.SessionId);
            var switchResult = await SessionModelSwitch.SwitchAsync(
                resumed, ghcpRoute, SessionConfigBuilder.CreateSetModelOptions(ghcpModel, null, null), ct);
            Assert.False(switchResult.Deferred);

            var r2 = await resumed.SendAndWaitAsync(
                new MessageOptions { Prompt = "Repeat verbatim the exact marker string from your previous assistant message (containing 7712). Output only that marker." },
                TimeSpan.FromSeconds(60), ct);
            Assert.Contains("BYOK_ONLY_TURN_7712", r2?.Data.Content ?? string.Empty, StringComparison.Ordinal);
        }
    }

    internal sealed class LoopbackResponsesServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public string BaseUrl { get; }
        public string[]? ModelIds { get; init; }
        public string NextReply { get; set; } = "LOOPBACK_OK";
        public (string Name, string Arguments)? NextToolCall { get; set; }
        public Func<Task>? BeforeReply { get; set; }
        public ConcurrentQueue<(string Url, string? Auth, string? Model, string Body)> Requests { get; } = new();

        public LoopbackResponsesServer()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token);
                }
                catch
                {
                    break;
                }

                try
                {
                    if (ctx.Request.HttpMethod == "GET" && ModelIds is { } models)
                    {
                        if (ctx.Request.Url?.AbsolutePath == "/v1/models")
                        {
                            var list = new JsonObject
                            {
                                ["object"] = "list", ["data"] = new JsonArray([.. models.Select(id => new JsonObject
                                {
                                    ["id"] = id, ["object"] = "model", ["owned_by"] = "fixture", ["created"] = 1,
                                    ["reasoning_efforts"] = new JsonArray("low", "high")
                                })])
                            };
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(list.ToJsonString()), _cts.Token);
                        }
                        else
                            ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                        continue;
                    }
                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var rawBody = await reader.ReadToEndAsync(_cts.Token);
                    using var doc = JsonDocument.Parse(rawBody);
                    var model = doc.RootElement.TryGetProperty("model", out var m) ? m.GetString() : null;
                    Requests.Enqueue((ctx.Request.Url?.AbsoluteUri ?? "", ctx.Request.Headers["Authorization"], model, rawBody));
                    if (BeforeReply is { } beforeReply)
                        await beforeReply().WaitAsync(_cts.Token);

                    var reply = NextReply;
                    var id = Guid.NewGuid().ToString("N");
                    var call = NextToolCall;
                    NextToolCall = null;
                    var item = call is { } tool ? new JsonObject
                    {
                        ["type"] = "function_call", ["id"] = "fc_" + id, ["call_id"] = "call_" + id,
                        ["name"] = tool.Name, ["arguments"] = tool.Arguments, ["status"] = "completed"
                    } : new JsonObject
                    {
                        ["type"] = "message", ["id"] = "msg_" + id, ["role"] = "assistant", ["status"] = "completed",
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "output_text", ["text"] = reply, ["annotations"] = new JsonArray()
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
                    if (call is null)
                        Add("response.output_text.delta", new JsonObject
                        {
                            ["output_index"] = 0, ["item_id"] = "msg_" + id, ["content_index"] = 0, ["delta"] = reply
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
                    var bytes = Encoding.UTF8.GetBytes(events.ToString());
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes, _cts.Token);
                    ctx.Response.Close();
                }
                catch
                {
                    try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            _cts.Dispose();
        }
    }

    private sealed class MultiEndpointInference : CopilotRequestHandler
    {
        public ConcurrentQueue<(string Url, string? Auth, string? Model, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendRequestAsync(
            HttpRequestMessage request, CopilotRequestContext context)
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            var auth = request.Headers.Authorization?.ToString();
            var rawBody = await request.Content!.ReadAsStringAsync(context.CancellationToken);
            using var body = JsonDocument.Parse(rawBody);
            var model = body.RootElement.GetProperty("model").GetString();
            Requests.Enqueue((url, auth, model, rawBody));

            var reply = url.Contains("provider-b.test", StringComparison.Ordinal)
                ? "REPLY_FROM_PROVIDER_B"
                : "REPLY_FROM_PROVIDER_A";
            var id = Guid.NewGuid().ToString("N");
            var item = new JsonObject
            {
                ["type"] = "message", ["id"] = "msg_" + id, ["role"] = "assistant", ["status"] = "completed",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "output_text", ["text"] = reply, ["annotations"] = new JsonArray()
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
            Add("response.output_text.delta", new JsonObject
            {
                ["output_index"] = 0, ["item_id"] = "msg_" + id, ["content_index"] = 0, ["delta"] = reply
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
