using System.Text.Json;
using System.Text.Json.Nodes;
using Lumi.Services.Remote;
using Microsoft.Extensions.AI;

namespace Lumi.Services.Acp;

/// <summary>An MCP server as an agent sees it.</summary>
/// <param name="List">Its tools, as MCP lists them.</param>
/// <param name="Call">Runs a tool and answers with an MCP <c>CallToolResult</c>.</param>
internal sealed record AcpMcpServer(string Name, Func<CancellationToken, Task<JsonArray>> List, Func<string, JsonObject, Task<JsonObject>> Call);

/// <summary>
/// Private, stateless Streamable HTTP MCP servers that give one agent session the chat's Lumi tools and its connectors.
/// ACP has no tool calls back to its client; every agent speaks MCP.
/// </summary>
internal sealed class AcpToolServer(IEnumerable<AcpMcpServer> servers) : IDisposable
{
    public const string Name = "lumi";
    private readonly Dictionary<string, AcpMcpServer> _servers = servers.ToDictionary(static server => "/" + Uri.EscapeDataString(server.Name), StringComparer.Ordinal);
    private readonly string _authorization = $"Bearer {Guid.NewGuid():N}";
    private RemoteHttpListener? _listener;

    /// <summary>Starts listening, on this computer only, and returns the ACP <c>mcpServers</c> entries.</summary>
    public JsonArray Start()
    {
        _listener = new RemoteHttpListener(HandleAsync);
        _listener.Start(0, loopbackOnly: true);
        return [.. _servers.Select(server => new JsonObject
        {
            ["type"] = "http", ["name"] = server.Value.Name, ["url"] = $"http://127.0.0.1:{_listener.Port}{server.Key}",
            ["headers"] = new JsonArray(new JsonObject { ["name"] = "Authorization", ["value"] = _authorization })
        })];
    }

    public static AcpMcpServer ForTools(IEnumerable<AIFunction> tools, Func<AIFunction, JsonObject, Task<JsonObject>> call)
    {
        var byName = tools.ToDictionary(static tool => tool.Name, StringComparer.Ordinal);
        return new(Name, _ => Task.FromResult<JsonArray>([.. byName.Values.Select(static tool => new JsonObject
            {
                ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = JsonNode.Parse(tool.JsonSchema.GetRawText()),
                // Claude Code looks up the tools of others when it needs them, but these belong in front of its model.
                ["_meta"] = new JsonObject { ["anthropic/alwaysLoad"] = true }
            })]),
            (name, arguments) => call(byName.GetValueOrDefault(name) ?? throw new ArgumentException("Unknown tool."), arguments));
    }

    public static JsonObject Result(string text, bool failed = false) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["isError"] = failed
    };

    private async Task HandleAsync(RemoteHttpContext context, CancellationToken ct)
    {
        var request = context.Request;
        if (!_servers.TryGetValue(request.Path, out var server) || request.Header("Origin") is not null || request.Header("Authorization") != _authorization)
        {
            await context.WriteEmptyAsync(403, new Dictionary<string, string>(), ct);
            return;
        }
        if (request.Method != "POST")
        {
            await context.WriteEmptyAsync(405, new Dictionary<string, string> { ["Allow"] = "POST" }, ct);
            return;
        }

        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null };
        try
        {
            var message = JsonNode.Parse(request.Body);
            if (message?["id"] is null)
            {
                await context.WriteEmptyAsync(202, new Dictionary<string, string>(), ct);
                return;
            }
            reply["id"] = message["id"]!.DeepClone();
            JsonObject? result = (string?)message["method"] switch
            {
                "initialize" => new()
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["serverInfo"] = new JsonObject { ["name"] = server.Name, ["version"] = "1" },
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }
                },
                "ping" => [],
                "tools/list" => new() { ["tools"] = await server.List(ct).ConfigureAwait(false) },
                "tools/call" => await server.Call((string?)message["params"]?["name"] ?? "", message["params"]?["arguments"] as JsonObject ?? []).ConfigureAwait(false),
                _ => null
            };
            if (result is not null)
                reply["result"] = result;
            else
                reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not supported" };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            reply["error"] = new JsonObject { ["code"] = -32602, ["message"] = ex.Message };
        }
        await context.WriteJsonAsync(reply.ToJsonString(), ct);
    }

    public void Dispose() => _listener?.Dispose();
}
