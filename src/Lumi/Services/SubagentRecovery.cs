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
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var found = new Dictionary<string, Run>(StringComparer.Ordinal);
        if (pending.Count == 0)
            return found;

        var ownerIds = pending.Values.Select(message => message.SubagentRun?.SessionId)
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
        if (pending.Any(pair => !found.ContainsKey(pair.Key) && pair.Value.SubagentRun is null))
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
                        if (!pending.Any(pair => !found.ContainsKey(pair.Key) && pair.Value.SubagentRun is null))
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

        async Task SearchAsync(string path, string id)
        {
            if (!File.Exists(path))
                return;
            var candidates = pending
                .Where(pair => !found.ContainsKey(pair.Key) &&
                    (pair.Value.SubagentRun is null || pair.Value.SubagentRun.SessionId == id))
                .ToDictionary(pair => pair.Value.SubagentRun?.ToolCallId ?? pair.Key,
                    pair => pair.Key, StringComparer.Ordinal);
            if (candidates.Count == 0)
                return;

            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var reader = new StreamReader(stream);
                var runs = await ReadAsync(reader, id, candidates.Keys.ToHashSet(StringComparer.Ordinal), ct)
                    .ConfigureAwait(false);
                foreach (var (key, run) in runs)
                    found[candidates[key]] = run;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("[Agents] Could not read session {0}: {1}", id, ex.Message);
            }
        }
    }

    internal static async Task<Dictionary<string, Run>> ReadAsync(
        TextReader reader, string sessionId, IReadOnlySet<string> toolCallIds, CancellationToken ct = default)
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
                    entry.TryGetProperty("data", out var data) && Text(data, "toolCallId") is { } call &&
                    toolCallIds.Contains(call))
                {
                    var agentId = Text(entry, "agentId") ?? runs.GetValueOrDefault(call)?.AgentId;
                    var status = type switch
                    {
                        "subagent.failed" => "Failed",
                        "subagent.completed" => data.TryGetProperty("cancelled", out var cancelled)
                            && cancelled.ValueKind == JsonValueKind.True ? "Stopped" : "Completed",
                        _ => null,
                    };
                    runs[call] = new Run(sessionId, agentId, status, status is null ? null : time, Text(data, "error"));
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
