using System.Text.Json;
using Lumi.Services;
using Lumi.Services.Acp;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lumi.Tests;

public sealed class CopilotAcpIntegrationTests
{
    [SkippableFact, Trait("Category", "Integration")]
    public async Task FullCliUsesClientToolsAndLoadsTheConversationInANewProcess()
    {
        var cli = Environment.GetEnvironmentVariable("LUMI_COPILOT_ACP_CLI");
        Skip.If(string.IsNullOrWhiteSpace(cli), "Set LUMI_COPILOT_ACP_CLI to the full Copilot CLI, not the SDK runtime.");
        Assert.True(Path.IsPathFullyQualified(cli!) && File.Exists(cli));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        using var server = new ByokSubagentIntegrationTests.LoopbackResponsesServer();
        var root = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "copilot-acp")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        const string model = "gpt-6-luna";
        var provider = new AgentRuntime("copilot-acp", "Copilot CLI", new AcpAgentService(cli!, "--acp", "--stdio", "--no-custom-instructions")
        {
            Environment = OfflineEnvironment(root, server.BaseUrl, model)
        });
        var registry = new AgentRuntimeRegistry(TestCopilot.Shared, provider);
        var service = registry.ForModel(provider.Selection(model)).RequireService();
        var calls = new List<string>();
        var approvals = new List<string>();
        var tools = new SessionToolOptions
        {
            Definitions = [AIFunctionFactory.Create((string value) =>
            {
                calls.Add(value);
                return "receipt-" + value;
            }, "echo_marker", "Return a local test receipt.")]
        };
        var permissions = new SessionPermissionOptions
        {
            OnRequest = (request, invocation) =>
            {
                if (request is not PermissionRequestCustomTool tool || !tool.ToolName.Contains("echo_marker", StringComparison.Ordinal))
                    return Task.FromResult<PermissionDecision>(PermissionDecision.Reject("Not the fixture tool."));
                approvals.Add(invocation.SessionId);
                return Task.FromResult<PermissionDecision>(PermissionDecision.ApproveOnce());
            }
        };

        string id;
        await using (var session = await service.CreateSessionAsync(new CreateSessionOptions
            { WorkingDirectory = workspace, Tools = tools, Permissions = permissions }, ct))
        {
            id = session.SessionId;
            Assert.True(session.Capabilities.CanResume);
            server.NextReply = "ACCEPTED_COBALT";
            var replies = new List<string>();
            using var subscription = session.On<AssistantMessageEvent>(message => replies.Add(message.Data.Content));
            await ReplyAsync(session, "Remember COBALT_174", ct);
            Assert.Equal("ACCEPTED_COBALT", Assert.Single(replies));
            var first = server.Requests.First(request => request.Body.Contains("COBALT_174", StringComparison.Ordinal));
            Assert.Equal(model, first.Model);
            using var body = JsonDocument.Parse(first.Body);
            var names = body.RootElement.GetProperty("tools").EnumerateArray()
                .Select(tool => tool.TryGetProperty("name", out var name) ? name.GetString() : null).OfType<string>().ToList();
            var echo = Assert.Single(names, name => name.EndsWith("echo_marker", StringComparison.Ordinal));
            server.NextToolCall = (echo, """{"value":"blue"}""");
            server.NextReply = "TOOL_FINISHED";
            await ReplyAsync(session, "Call the test tool", ct);
            Assert.Equal(id, Assert.Single(approvals));
            Assert.Equal("blue", Assert.Single(calls));
            Assert.Contains(server.Requests, request => request.Body.Contains("receipt-blue", StringComparison.Ordinal));

            // Cancel another chat while a response is in flight. Its abort cannot finish this chat.
            await using var other = await service.CreateSessionAsync(new CreateSessionOptions
                { WorkingDirectory = workspace, Permissions = permissions }, ct);
            Assert.NotEqual(id, other.SessionId);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.BeforeReply = () => { entered.TrySetResult(); return release.Task; };
            var aborted = new List<AbortEvent>();
            using var onAbort = other.On<AbortEvent>(aborted.Add);
            try
            {
                await other.SendAsync(new MessageOptions { Prompt = "CANCEL_OTHER_392" }, ct);
                await entered.Task.WaitAsync(ct);
                await other.AbortAsync(ct);
                Assert.Single(aborted);
            }
            finally
            {
                server.BeforeReply = null;
                release.TrySetResult();
            }
            server.NextReply = "STILL_CONNECTED";
            await ReplyAsync(session, "Continue the first chat", ct);
            Assert.Equal("STILL_CONNECTED", replies.Last());
        }

        await using var loaded = await service.ResumeSessionAsync(id, new ResumeSessionOptions
            { WorkingDirectory = workspace, Tools = tools, Permissions = permissions }, ct);
        Assert.Equal(id, loaded.SessionId);
        server.NextReply = "LOADED";
        var answers = new List<string>();
        using var listener = loaded.On<AssistantMessageEvent>(message => answers.Add(message.Data.Content));
        await ReplyAsync(loaded, "Read the previous marker", ct);
        Assert.Equal("LOADED", Assert.Single(answers));
        Assert.Contains(server.Requests, request => request.Body.Contains("Read the previous marker", StringComparison.Ordinal)
            && request.Body.Contains("COBALT_174", StringComparison.Ordinal)
            && request.Body.Contains("ACCEPTED_COBALT", StringComparison.Ordinal)
            && !request.Body.Contains("CANCEL_OTHER_392", StringComparison.Ordinal));
    }

    private static async Task ReplyAsync(IAgentSession session, string prompt, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var idle = session.On<SessionIdleEvent>(_ => done.TrySetResult());
        using var failed = session.On<SessionErrorEvent>(error => done.TrySetException(new InvalidOperationException(error.Data.Message)));
        await session.SendAsync(new MessageOptions { Prompt = prompt }, ct);
        await done.Task.WaitAsync(ct);
    }

    // Neither the developer's login nor a provider configured in the parent process may reach this CLI.
    private static Dictionary<string, string> OfflineEnvironment(string root, string url, string model)
    {
        var env = new Dictionary<string, string>
        {
            ["HOME"] = root, ["USERPROFILE"] = root,
            ["COPILOT_HOME"] = Path.Combine(root, "home"), ["COPILOT_CACHE_HOME"] = Path.Combine(root, "cache"),
            ["COPILOT_OFFLINE"] = "true", ["COPILOT_MODEL"] = model,
            ["COPILOT_PROVIDER_BASE_URL"] = url, ["COPILOT_PROVIDER_WIRE_API"] = "responses"
        };
        foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "TMPDIR" })
            if (Environment.GetEnvironmentVariable(key) is { } value)
                env[key] = value;
        return env;
    }
}
