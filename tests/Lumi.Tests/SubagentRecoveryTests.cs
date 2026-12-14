using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

public sealed class SubagentRecoveryTests
{
    [Fact]
    public async Task ReplayUsesAgentTerminalEventsNotTheSpawnToolResult()
    {
        using var source = new StringReader("""
            {"type":"subagent.started","agentId":"agent-a","data":{"toolCallId":"cancelled"}}
            {"type":"tool.execution_complete","data":{"toolCallId":"cancelled","success":true}}
            {"type":"subagent.started","agentId":"agent-b","data":{"toolCallId":"interrupted"}}
            {"type":"subagent.completed","agentId":"agent-a","timestamp":"2026-12-13T06:59:28.598Z","data":{"toolCallId":"cancelled","cancelled":true}}
            {"type":"subagent.failed","agentId":"agent-c","data":{"toolCallId":"failed","error":"native error"}}
            {"type":"subagent.completed","agentId":"agent-d","data":{"toolCallId":"done"}}
            {"type":"session.shutdown","timestamp":"2026-12-13T06:59:28.678Z","data":{"shutdownType":"routine"}}
            """);
        var ids = new[] { "cancelled", "interrupted", "failed", "done", "missing" };
        var runs = await SubagentRecovery.ReadAsync(source, "original", ids.ToDictionary(id => id));

        Assert.Equal("Stopped", runs["cancelled"].Status);
        Assert.Equal("agent-a", runs["cancelled"].AgentId);
        Assert.Equal("original", runs["cancelled"].SessionId);
        Assert.Equal(DateTimeOffset.Parse("2026-12-13T06:59:28.598Z"), runs["cancelled"].EndedAt);
        Assert.Equal("Interrupted", runs["interrupted"].Status);
        Assert.Equal("native error", runs["failed"].Error);
        Assert.Equal("Failed", runs["failed"].Status);
        Assert.Equal("Completed", runs["done"].Status);
        Assert.DoesNotContain("missing", runs.Keys);
    }

    [Fact]
    public async Task ATruncatedLogCannotProveAnUnfinishedAgentStopped()
    {
        using var source = new StringReader("""
            {"type":"subagent.started","agentId":"agent-a","data":{"toolCallId":"root"}}
            {"type":"session.shutdown","agentId":"agent-a","data":{}}
            {"type":"subagent.completed","data":{"toolCallId":"root"
            """);
        var runs = await SubagentRecovery.ReadAsync(source, "session", new Dictionary<string, string> { ["root"] = "root" });

        Assert.Equal("agent-a", runs["root"].AgentId);
        Assert.Null(runs["root"].Status);
        Assert.Null(runs["root"].EndedAt);
    }

    [Fact]
    public async Task FindsAFastReplacementByAgentIdWhenItsNativeCallIdWasNotSaved()
    {
        var sessionId = Guid.NewGuid().ToString();
        var directory = Directory.CreateDirectory(Path.Combine(DataStore.CopilotConfigDir, "session-state", sessionId));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "events.jsonl"), """
            {"type":"subagent.completed","agentId":"old","data":{"toolCallId":"card","cancelled":true}}
            {"type":"subagent.completed","agentId":"replacement","data":{"toolCallId":"replacement-call"}}
            """);
        var card = new ChatMessage
        {
            ToolCallId = "card",
            ToolStatus = "Interrupted",
            Content = new SubagentRunReference(sessionId, "replacement", WasResumed: true).InPayload("{}"),
        };
        var run = Assert.Single(await SubagentRecovery.FindAsync([card], sessionId)).Value;
        Assert.Equal("Completed", run.Status);
        Assert.Equal("replacement", run.AgentId);
    }

    [Fact]
    public async Task ABlockedLegacyLookupDoesNotReadAnotherSessionsLog()
    {
        var call = Guid.NewGuid().ToString();
        var savedSession = Guid.NewGuid().ToString();
        var otherSession = Guid.NewGuid().ToString();
        var directory = Directory.CreateDirectory(Path.Combine(DataStore.CopilotConfigDir, "session-state", otherSession));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "events.jsonl"),
            $$$"""{"type":"subagent.completed","agentId":"fixture","data":{"toolCallId":"{{{call}}}"}}""");
        var legacy = new ChatMessage { ToolStatus = "InProgress", ToolCallId = call };
        var owned = new ChatMessage
        {
            ToolStatus = "InProgress", ToolCallId = call,
            Content = new SubagentRunReference(otherSession, "fixture", call).InPayload("{}"),
        };

        Assert.Empty(await SubagentRecovery.FindAsync([legacy], savedSession));
        Assert.Equal("Completed", (await SubagentRecovery.FindAsync([owned], savedSession))[call].Status);
    }

    [Fact]
    public async Task ReopeningAnInterruptedRunReusesAnUnchangedLogButReadsLateCompletion()
    {
        var sessionId = Guid.NewGuid().ToString();
        var directory = Directory.CreateDirectory(Path.Combine(DataStore.CopilotConfigDir, "session-state", sessionId));
        var log = Path.Combine(directory.FullName, "events.jsonl");
        var chat = new Chat { CopilotSessionId = sessionId };
        var attempt = new SubagentRunReference(sessionId, "first", "native-first");
        var card = new ChatMessage { ToolCallId = "card", ToolStatus = "Interrupted", Content = attempt.InPayload("{}") };
        await File.WriteAllTextAsync(log, """
            {"type":"subagent.started","agentId":"first","data":{"toolCallId":"native-first"}}
            """ + "\n");

        var original = Assert.Single(await SubagentRecovery.FindOnOpenAsync(chat, [card], sessionId)).Value;
        Assert.Null(original.Status);
        Assert.Same(original, Assert.Single(await SubagentRecovery.FindOnOpenAsync(chat, [card], sessionId)).Value);
        Assert.NotSame(original, Assert.Single(await SubagentRecovery.FindAsync([card], sessionId)).Value);

        // The card survived a replacement, but the cached replay belongs to the first native attempt.
        card.Content = new SubagentRunReference(sessionId, "second", "native-second").InPayload("{}");
        Assert.Empty(await SubagentRecovery.FindOnOpenAsync(chat, [card], sessionId));
        await File.AppendAllTextAsync(log, """
            {"type":"subagent.completed","agentId":"second","data":{"toolCallId":"native-second"}}
            """ + "\n");

        var updated = Assert.Single(await SubagentRecovery.FindOnOpenAsync(chat, [card], sessionId)).Value;
        Assert.Equal("second", updated.AgentId);
        Assert.Equal("Completed", updated.Status);
    }

    [Fact]
    public void ReplacementGetsTheAssignmentAndRecordedOutcomesWithoutPrivateReasoning()
    {
        var entries = SubagentRunLog.Serialize(
        [
            new(SubagentRunEntryKind.Reasoning, "reasoning trace", DateTimeOffset.UnixEpoch),
            new(SubagentRunEntryKind.Assistant, "Deployment finished", DateTimeOffset.UnixEpoch),
        ]);
        var prompt = ChatViewModel.BuildSubagentContinuationPrompt(
            SubagentPayload.Empty with { Prompt = "Deploy and validate the fixture.", EntriesJson = entries },
            [new ChatMessage
            {
                ToolName = "powershell", Author = "Validate fixture", ParentToolCallId = "root",
                ToolStatus = "Stopped", ToolOutput = "Validation was not recorded",
            }]);

        Assert.Contains("Deploy and validate the fixture.", prompt);
        Assert.Contains("Deployment finished", prompt);
        Assert.Contains("Validate fixture [Stopped]: Validation was not recorded", prompt);
        Assert.Contains("Verify outcomes against the current state before repeating any action", prompt);
        Assert.DoesNotContain("reasoning trace", prompt);
    }
}
