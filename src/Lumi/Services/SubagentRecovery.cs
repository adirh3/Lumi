using System.Diagnostics;
using System.Text.Json;
using Lumi.Models;

namespace Lumi.Services;

internal static class SubagentRecovery
{
    internal sealed record Run(string SessionId, string? AgentId, string? Status, DateTimeOffset? EndedAt, string? Error = null);

    internal static async Task<Dictionary<string, Run>> FindAsync(
        IEnumerable<ChatMessage> messages, string? currentSessionId, CancellationToken ct = default)
    {
        var pending = messages
            .Where(message => message.ToolStatus is "InProgress" or "Stopped" or "Interrupted" or "Idle"
                && message.ToolCallId is { Length: > 0 })
            .GroupBy(message => message.ToolCallId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => SubagentPayload.Parse(group.First().Content, withDetail: false).Run, StringComparer.Ordinal);
        var found = new Dictionary<string, Run>(StringComparer.Ordinal);
        if (pending.Count == 0)
            return found;

        var ownerIds = pending.Values.Select(run => run?.SessionId)
            .Append(currentSessionId).OfType<string>().Distinct(StringComparer.Ordinal);
        var searched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ownerIds)
        {
            if (!Guid.TryParse(id, out _))
                continue;
            searched.Add(id);
            await SearchAsync(Path.Combine(DataStore.CopilotConfigDir, "session-state", id, "events.jsonl"), id)
                .ConfigureAwait(false);
        }

        // Older cards stored only their tool-call ID. A chat may have since switched sessions,
        // so look for an exact, globally unique call ID in its original local event log.
        if (HasUnlocatedLegacyRun())
        {
            var root = Path.Combine(DataStore.CopilotConfigDir, "session-state");
            try
            {
                if (Directory.Exists(root))
                {
                    foreach (var path in Directory.EnumerateFiles(root, "events.jsonl", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        var id = Path.GetFileName(Path.GetDirectoryName(path));
                        if (id is null || !Guid.TryParse(id, out _) || !searched.Add(id))
                            continue;
                        await SearchAsync(path, id).ConfigureAwait(false);
                        if (!HasUnlocatedLegacyRun())
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("[Agents] Could not enumerate older session logs: {0}", ex.Message);
            }
        }

        return found;

        bool HasUnlocatedLegacyRun() => pending.Any(pair => pair.Value is null && !found.ContainsKey(pair.Key));

        async Task SearchAsync(string path, string id)
        {
            if (!File.Exists(path))
                return;
            var candidates = pending
                .Where(pair => !found.ContainsKey(pair.Key) &&
                    (pair.Value is null || pair.Value.SessionId == id))
                .ToArray();
            if (candidates.Length == 0)
                return;
            var cardsByCall = candidates
                .Where(pair => pair.Value?.AgentId is null || pair.Value.ToolCallId is not null)
                .ToDictionary(pair => pair.Value?.ToolCallId ?? pair.Key, pair => pair.Key, StringComparer.Ordinal);
            var cardsByAgent = candidates.Where(pair => pair.Value?.AgentId is not null)
                .ToDictionary(pair => pair.Value!.AgentId!, pair => pair.Key, StringComparer.Ordinal);

            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var reader = new StreamReader(stream);
                var runs = await ReadAsync(reader, id, cardsByCall, ct, cardsByAgent)
                    .ConfigureAwait(false);
                foreach (var (key, run) in runs)
                    found[key] = run;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("[Agents] Could not read session {0}: {1}", id, ex.Message);
            }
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
