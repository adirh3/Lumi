using System.Diagnostics;
using System.Text.Json;
using Lumi.Models;

namespace Lumi.Services;

internal static class SubagentRecovery
{
    internal sealed record Run(string SessionId, string? AgentId, string? Status, DateTimeOffset? EndedAt, string? Error = null);

    internal static async Task<Dictionary<string, Run>> FindOnOpenAsync(
        IEnumerable<ChatMessage> messages, string? currentSessionId, CancellationToken ct = default)
    {
        var pending = messages
            .Where(message => message.ToolStatus is "InProgress" or "Interrupted" or "Idle" or "Unknown"
                && message.ToolCallId is { Length: > 0 })
            .GroupBy(message => message.ToolCallId!, StringComparer.Ordinal)
            .Select(group => group.First())
            .Select(message => (CallId: message.ToolCallId!,
                Reference: SubagentPayload.Parse(message.Content, withDetail: false).Run))
            .ToArray();
        var found = new Dictionary<string, Run>(StringComparer.Ordinal);

        // A legacy card without an owner can only be checked against this chat's session.
        // Missing evidence is not a reason to search every other chat's logs.
        foreach (var group in pending.GroupBy(candidate => candidate.Reference?.SessionId ?? currentSessionId))
        {
            ct.ThrowIfCancellationRequested();
            if (group.Key is not { } id || !Guid.TryParse(id, out _))
                continue;

            var path = Path.Combine(DataStore.CopilotConfigDir, "session-state", id, "events.jsonl");
            var attempts = group.ToDictionary(candidate => candidate.CallId, candidate => candidate.Reference,
                StringComparer.Ordinal);
            var runs = await FindInLogAsync(path, id, attempts, ct).ConfigureAwait(false);
            if (runs is not null)
                foreach (var (key, run) in runs)
                    found[key] = run;
        }

        return found;
    }

    private static async Task<Dictionary<string, Run>?> FindInLogAsync(string path, string id,
        Dictionary<string, SubagentRunReference?> attempts, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var cardsByCall = attempts.Where(pair => pair.Value?.AgentId is null || pair.Value.ToolCallId is not null)
                .ToDictionary(pair => pair.Value?.ToolCallId ?? pair.Key, pair => pair.Key, StringComparer.Ordinal);
            var cardsByAgent = attempts.Where(pair => pair.Value?.AgentId is not null)
                .ToDictionary(pair => pair.Value!.AgentId!, pair => pair.Key, StringComparer.Ordinal);

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream);
            var runs = await ReadAsync(reader, id, cardsByCall, ct, cardsByAgent).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return runs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Agents] Could not read session {0}: {1}", id, ex.Message);
            return null;
        }
    }

    internal static async Task<Dictionary<string, Run>> ReadAsync(
        TextReader reader, string sessionId, IReadOnlyDictionary<string, string> cardsByCall,
        CancellationToken ct = default, IReadOnlyDictionary<string, string>? cardsByAgent = null)
    {
        var runs = new Dictionary<string, Run>(StringComparer.Ordinal);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!line.Contains("subagent.", StringComparison.Ordinal) &&
                !line.Contains("session.shutdown", StringComparison.Ordinal))
                continue;

            try
            {
                using var json = JsonDocument.Parse(line);
                var entry = json.RootElement;
                var type = Text(entry, "type");
                var time = DateTimeOffset.TryParse(Text(entry, "timestamp"), out var stamp) ? stamp : (DateTimeOffset?)null;
                if (type == "session.shutdown" && Text(entry, "agentId") is null)
                {
                    foreach (var (key, run) in runs.ToArray())
                    {
                        if (run.Status is null)
                            runs[key] = run with { Status = "Interrupted", EndedAt = time };
                    }
                }
                else if ((type is "subagent.started" or "subagent.completed" or "subagent.failed") &&
                    entry.TryGetProperty("data", out var data))
                {
                    var agentId = Text(entry, "agentId");
                    var card = (agentId is null ? null : cardsByAgent?.GetValueOrDefault(agentId))
                        ?? (Text(data, "toolCallId") is { } call ? cardsByCall.GetValueOrDefault(call) : null);
                    if (card is null)
                        continue;
                    var status = type switch
                    {
                        "subagent.failed" => "Failed",
                        "subagent.completed" => data.TryGetProperty("cancelled", out var cancelled)
                            && cancelled.ValueKind == JsonValueKind.True ? "Stopped" : "Completed",
                        _ => null,
                    };
                    runs[card] = new Run(sessionId, agentId ?? runs.GetValueOrDefault(card)?.AgentId,
                        status, status is null ? null : time, Text(data, "error"));
                }
            }
            catch (JsonException)
            {
                // A crash can leave a partial final record; it does not establish an outcome.
            }
        }

        return runs;
    }

    private static string? Text(JsonElement element, string key)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
