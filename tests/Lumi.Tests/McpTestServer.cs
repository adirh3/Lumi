using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Lumi.Services.Remote;

namespace Lumi.Tests;

/// <summary>
/// A remote connector on this computer, with a tool that adds, one that draws, and one that is only for its own app.
/// Unless it is open it wants the sign-in that Notion, Linear and others do, and gives it to whoever opens its page.
/// </summary>
internal sealed class McpTestServer : IDisposable
{
    private readonly RemoteHttpListener _listener;
    private readonly bool _isOpen;
    public ConcurrentQueue<string> Calls { get; } = [];
    public string Url => Base + "/mcp";
    private string Base => $"http://127.0.0.1:{_listener.Port}";

    /// <summary>Keeps it from starting until it is done.</summary>
    public Task Ready { get; init; } = Task.CompletedTask;

    public McpTestServer(bool isOpen = true)
    {
        _isOpen = isOpen;
        _listener = new RemoteHttpListener(HandleAsync);
        _listener.Start(0, loopbackOnly: true);
    }

    private async Task HandleAsync(RemoteHttpContext context, CancellationToken ct)
    {
        var request = context.Request;
        JsonObject? page = request.Path switch
        {
            "/register" => JsonNode.Parse(request.Body)!.AsObject(),
            "/token" => new() { ["access_token"] = "secret", ["token_type"] = "Bearer", ["expires_in"] = 3600 },
            _ when request.Path.StartsWith("/.well-known/oauth-protected-resource", StringComparison.Ordinal) =>
                new() { ["resource"] = Url, ["authorization_servers"] = new JsonArray(Base) },
            _ when request.Path.StartsWith("/.well-known/", StringComparison.Ordinal) => new()
            {
                ["issuer"] = Base, ["authorization_endpoint"] = Base + "/authorize", ["token_endpoint"] = Base + "/token", ["registration_endpoint"] = Base + "/register",
                ["response_types_supported"] = new JsonArray("code"), ["grant_types_supported"] = new JsonArray("authorization_code"),
                ["code_challenge_methods_supported"] = new JsonArray("S256"), ["token_endpoint_auth_methods_supported"] = new JsonArray("none")
            },
            _ => null
        };
        if (page is not null)
        {
            page["client_id"] = "lumi-test";
            await context.WriteJsonAsync(page.ToJsonString(), ct, request.Path == "/register" ? 201 : 200);
        }
        else if (request.Path == "/authorize")
            await context.WriteEmptyAsync(302, new Dictionary<string, string>
            {
                ["Location"] = $"{request.QueryValue("redirect_uri")}?code=abc&state={Uri.EscapeDataString(request.QueryValue("state") ?? "")}"
            }, ct);
        else if (!_isOpen && request.Header("Authorization") != "Bearer secret")
            await context.WriteEmptyAsync(401, new Dictionary<string, string>
            {
                ["WWW-Authenticate"] = $"Bearer resource_metadata=\"{Base}/.well-known/oauth-protected-resource\""
            }, ct);
        else if (request.Method != "POST")
            await context.WriteEmptyAsync(405, new Dictionary<string, string>(), ct);
        else if (JsonNode.Parse(request.Body)! is var message && message["id"] is null)
            await context.WriteEmptyAsync(202, new Dictionary<string, string>(), ct);
        else
        {
            await Ready.WaitAsync(ct);
            await context.WriteJsonAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = Answer(message) }.ToJsonString(), ct);
        }
    }

    private JsonObject Answer(JsonNode message)
    {
        switch ((string?)message["method"])
        {
            case "initialize":
                return new()
                {
                    ["protocolVersion"] = "2025-06-18", ["serverInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }
                };
            case "tools/list":
                var (add, refresh) = (Tool("add", isReadOnly: true), Tool("refresh", isReadOnly: true));
                add["title"] = "Add numbers";
                refresh["_meta"] = new JsonObject { ["ui"] = new JsonObject { ["visibility"] = new JsonArray("app") } };
                return new() { ["tools"] = new JsonArray(add, Tool("draw", isReadOnly: false), refresh) };
            case "tools/call":
                var (name, arguments) = ((string)message["params"]!["name"]!, message["params"]!["arguments"]!);
                Calls.Enqueue($"{name} {arguments.ToJsonString()}");
                return new()
                {
                    ["content"] = name == "add" ? new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"{(int)arguments["a"]! + (int)arguments["b"]!}" })
                        : new JsonArray(new JsonObject { ["type"] = "image", ["data"] = "AAAA", ["mimeType"] = "image/png" })
                };
            default:
                return [];
        }

        static JsonObject Tool(string name, bool isReadOnly) => new()
        {
            ["name"] = name, ["description"] = $"Can {name}", ["annotations"] = new JsonObject { ["readOnlyHint"] = isReadOnly },
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["a"] = new JsonObject { ["type"] = "integer" }, ["b"] = new JsonObject { ["type"] = "integer" } } }
        };
    }

    public void Dispose() => _listener.Dispose();
}
