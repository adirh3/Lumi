using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lumi.Models;

namespace Lumi.Services;

/// <summary>
/// Every field Lumi reads from a sub-agent tool message's content, in a single parse.
/// <para>
/// Covers both shapes that content takes: the raw <c>task</c>-tool arguments captured at tool start
/// (<c>description</c>, <c>agent_type</c>, <c>prompt</c>) and the richer payload written once
/// <c>subagent.started</c> arrives.
/// </para>
/// <para>
/// A streaming sub-agent rewrites and re-reads this content on every flush (~20×/s), and it grows
/// with the run. Reading fields one at a time through
/// <see cref="ToolDisplayHelper.ExtractJsonField"/> costs a full <see cref="JsonDocument"/> parse
/// each, so a flush used to re-parse the whole accumulating document about a dozen times. Parsing
/// once and reading off the result keeps that cost flat.
/// </para>
/// <para>
/// Values are the raw strings as stored, so each field reads exactly as
/// <see cref="ToolDisplayHelper.ExtractJsonField"/> would have returned it — null when absent.
/// </para>
/// </summary>
public readonly record struct SubagentPayload(
    string? Description,
    string? AgentType,
    string? AgentName,
    string? AgentDisplayName,
    string? AgentDescription,
    string? Mode,
    string? Model,
    string? Prompt,
    string? Transcript,
    string? Reasoning,
    string? EntriesJson)
{
    public static SubagentPayload Empty { get; } = default;
    internal SubagentRunReference? Run { get; init; }

    /// <summary>
    /// Reads the whole payload in one pass. Malformed input yields <see cref="Empty"/>. Without
    /// <paramref name="withDetail"/>, what only a run's page shows — its task, transcript, reasoning
    /// and log — is skipped rather than copied out.
    /// </summary>
    public static SubagentPayload Parse(string? json, bool withDetail = true)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Empty;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Empty;

            return new SubagentPayload(
                Description: ReadString(root, "description"),
                AgentType: ReadString(root, "agent_type"),
                AgentName: ReadString(root, "agentName"),
                AgentDisplayName: ReadString(root, "agentDisplayName"),
                AgentDescription: ReadString(root, "agentDescription"),
                Mode: ReadString(root, "mode"),
                Model: ReadString(root, "model"),
                Prompt: withDetail ? ReadString(root, "prompt") : null,
                Transcript: withDetail ? ReadString(root, "transcript") : null,
                Reasoning: withDetail ? ReadString(root, "reasoning") : null,
                EntriesJson: withDetail
                    && root.TryGetProperty("entries", out var entries)
                    && entries.ValueKind == JsonValueKind.Array
                        ? entries.GetRawText()
                        : null)
            {
                Run = root.TryGetProperty("recovery", out var recovery) && recovery.ValueKind == JsonValueKind.Object
                    ? recovery.Deserialize(AppDataJsonContext.Default.SubagentRunReference)
                    : null,
            };
        }
        catch (JsonException)
        {
            return Empty;
        }
    }

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

internal sealed record SubagentRunReference(string? SessionId = null, string? AgentId = null, string? ToolCallId = null,
    bool WasResumed = false, Guid? RuntimeInstance = null, bool IsHistoricalCopy = false)
{
    internal string InPayload(string content)
    {
        try
        {
            if (JsonNode.Parse(content) is JsonObject payload)
            {
                payload["recovery"] = JsonSerializer.SerializeToNode(this, AppDataJsonContext.Default.SubagentRunReference);
                return payload.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // A malformed legacy payload has no recoverable assignment.
        }
        return content;
    }
}
