using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lumi.Services.LocalApi;

/// <summary>ACP v1 over newline-delimited JSON-RPC. Only explicitly opened sessions belong to this connection.</summary>
internal sealed class AcpAgent(LocalChatClient client, TextWriter output)
{
    private const string AuthMethod = "lumi";

    private sealed class Session(LocalConnector[] servers)
    {
        public LocalConnector[] Servers { get; } = servers;
        public JsonElement PromptId { get; set; }
        public Task Pending { get; set; } = Task.CompletedTask;
        public TaskCompletionSource? Cancel { get; set; }
    }

    private readonly Dictionary<Guid, Session> _sessions = [];
    private readonly TextWriter _output = TextWriter.Synchronized(output);
    private AcpAccessRequest _clientInfo = new(null, null, false);
    private Task _signIn = Task.CompletedTask;
    private Task _signInReply = Task.CompletedTask;
    private CancellationTokenSource? _signInCancellation;
    private JsonElement _signInId;
    private bool _initialized;

    public async Task RunAsync(TextReader input, CancellationToken ct)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (await input.ReadLineAsync(ct) is { } line)
            {
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException)
                {
                    _output.WriteLine(JsonRpc.Error(null, -32700, "Parse error"));
                    continue;
                }
                using (document)
                    await ReceiveAsync(document.RootElement, connection.Token);
            }
        }
        finally
        {
            await connection.CancelAsync();
            await Task.WhenAll(_sessions.Values.Select(session => session.Pending).Append(_signInReply));
            _signInCancellation?.Dispose();
        }
    }

    private async Task ReceiveAsync(JsonElement request, CancellationToken ct)
    {
        if (request.ValueKind != JsonValueKind.Object || String(request, "jsonrpc") != "2.0"
            || String(request, "method") is not { } method)
        {
            _output.WriteLine(JsonRpc.Error(null, -32600, "Invalid request"));
            return;
        }
        var parameters = request.TryGetProperty("params", out var value) ? value : default;
        if (!request.TryGetProperty("id", out var id))
        {
            if (method == "session/cancel" && Guid.TryParse(String(parameters, "sessionId"), out var sessionId)
                && _sessions.TryGetValue(sessionId, out var session))
                session.Cancel?.TrySetResult();
            else if (method == "$/cancel_request" && parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("requestId", out var requestId))
            {
                if (!_signIn.IsCompleted && JsonElement.DeepEquals(_signInId, requestId))
                    _signInCancellation?.Cancel();
                else
                    _sessions.Values.FirstOrDefault(s => !s.Pending.IsCompleted && JsonElement.DeepEquals(s.PromptId, requestId))
                        ?.Cancel?.TrySetResult();
            }
            return;
        }
        if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
        {
            _output.WriteLine(JsonRpc.Error(null, -32600, "Invalid request id"));
            return;
        }

        try
        {
            if (!_initialized && method != "initialize")
            {
                _output.WriteLine(JsonRpc.Error(id, -32600, "Initialize first."));
                return;
            }
            switch (method)
            {
                case "initialize":
                    if (_initialized || parameters.ValueKind != JsonValueKind.Object
                        || !parameters.TryGetProperty("protocolVersion", out var version)
                        || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number < 1)
                        throw new JsonException();
                    _initialized = true;
                    if (parameters.TryGetProperty("clientInfo", out var info))
                        _clientInfo = new(String(info, "name"), String(info, "title"), false);
                    Reply(id, new()
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "lumi", ["title"] = "Lumi",
                            ["version"] = typeof(Program).Assembly.GetName().Version?.ToString(3) },
                        ["agentCapabilities"] = new JsonObject
                        {
                            ["sessionCapabilities"] = new JsonObject { ["resume"] = new JsonObject() }
                        },
                        ["authMethods"] = new JsonArray(new JsonObject
                        {
                            ["id"] = AuthMethod, ["type"] = "agent", ["name"] = "Connect to Lumi",
                            ["description"] = "Approve access and choose a project in Lumi Desktop."
                        })
                    });
                    break;
                case "authenticate":
                    if (String(parameters, "methodId") != AuthMethod)
                        throw new JsonException();
                    if (!_signIn.IsCompleted || _sessions.Values.Any(s => !s.Pending.IsCompleted))
                        throw LocalChatTurn.Busy();
                    _signInCancellation?.Dispose();
                    _signInCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _signInId = id.Clone();
                    // A client can start a session as soon as it reads the reply, even
                    // before WriteLine returns. Only the authorization gates admission.
                    _signIn = client.ConnectAgentAsync(_clientInfo with { Interactive = true }, _signInCancellation.Token);
                    _signInReply = ReplyToSignInAsync(_signInId, _signIn, _signInCancellation.Token, ct);
                    break;
                case "session/new":
                case "session/resume":
                    Guid? resume = method == "session/resume" ? SessionId(parameters) : null;
                    var cwd = String(parameters, "cwd");
                    if (!Path.IsPathFullyQualified(cwd ?? ""))
                        throw new JsonException();
                    if (resume is { } known && _sessions.TryGetValue(known, out var active) && !active.Pending.IsCompleted)
                        throw LocalChatTurn.Busy();
                    var servers = resume.HasValue && !parameters.TryGetProperty("mcpServers", out _)
                        ? []
                        : Array(parameters, "mcpServers").Deserialize(LocalChatJson.Default.LocalConnectorArray)!;
                    if (!_signIn.IsCompleted)
                        throw new LocalApiException(401, "auth_required", "Finish connecting in Lumi Desktop.");
                    await client.ConnectAgentAsync(_clientInfo, ct);
                    var opened = await client.OpenAsync(new(SessionId: resume, Cwd: cwd, McpServers: servers, WaitForInput: true), ct);
                    _sessions[opened] = new Session(servers);
                    Reply(id, resume is null ? new() { ["sessionId"] = opened } : new());
                    break;
                case "session/prompt":
                    var target = SessionId(parameters);
                    if (!_sessions.TryGetValue(target, out var current))
                        throw UnknownSession();
                    if (!current.Pending.IsCompleted)
                        throw LocalChatTurn.Busy();
                    var prompt = string.Concat(Array(parameters, "prompt").EnumerateArray().Select(Content));
                    if (string.IsNullOrWhiteSpace(prompt))
                        throw new JsonException();

                    // Keep reading stdin while the turn runs: cancellation is a notification
                    // on this very same connection, not a second request/response exchange.
                    current.Cancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    current.PromptId = id.Clone();
                    current.Pending = PromptAsync(current.PromptId,
                        new(prompt, target, McpServers: current.Servers, WaitForInput: true), current.Cancel.Task, ct);
                    break;
                default:
                    _output.WriteLine(JsonRpc.Error(id, -32601, "Method not found"));
                    break;
            }
        }
        catch (JsonException)
        {
            _output.WriteLine(JsonRpc.Error(id, -32602, "Invalid parameters or unsupported content."));
        }
        catch (Exception error) when (error is LocalApiException or HttpRequestException or IOException)
        {
            ReportError(id, error, String(parameters, "sessionId"));
        }
    }

    // Keep reading stdin while the user decides, so a cancelled login or a closed
    // editor also dismisses its request in the desktop app.
    private async Task ReplyToSignInAsync(JsonElement id, Task signIn, CancellationToken ct, CancellationToken connection)
    {
        try
        {
            await signIn;
            Reply(id, new());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!connection.IsCancellationRequested)
                _output.WriteLine(JsonRpc.Error(id, -32800, "Request cancelled"));
        }
        catch (Exception error) when (error is LocalApiException or IOException or JsonException)
        {
            ReportError(id, error, null);
        }
    }

    private async Task PromptAsync(JsonElement id, LocalChatRequest request, Task cancel, CancellationToken ct)
    {
        try
        {
            var reply = await client.AskAsync(request, Update, ct, cancel);
            Reply(id, new() { ["stopReason"] = reply.StopReason });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is LocalApiException or HttpRequestException or IOException or JsonException)
        {
            ReportError(id, error, request.SessionId.ToString());
        }
    }

    private void Update(LocalChatUpdate item)
    {
        JsonObject update;
        if (item.Type == "tool")
        {
            update = new()
            {
                ["sessionUpdate"] = item.Status == "in_progress" ? "tool_call" : "tool_call_update",
                ["toolCallId"] = item.ToolCallId, ["title"] = item.Name, ["status"] = item.Status
            };
        }
        else if (item.Type is "text" or "input")
        {
            var text = item.Type == "input" ? $"\nOpen Lumi to respond: {item.Text}\n" : item.Text;
            update = new()
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
            };
            if (item.MessageId is { } messageId)
                update["messageId"] = messageId;
        }
        else
            return;
        _output.WriteLine(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "session/update",
            ["params"] = new JsonObject { ["sessionId"] = item.SessionId, ["update"] = update }
        }.ToJsonString());
    }

    private void Reply(JsonElement id, JsonObject result, string field = "result") => _output.WriteLine(new JsonObject
    {
        ["jsonrpc"] = "2.0", ["id"] = JsonValue.Create(id), [field] = result
    }.ToJsonString());

    private void ReportError(JsonElement id, Exception error, string? sessionId)
    {
        var code = error switch
        {
            LocalApiException { Status: 401 } => -32000,
            LocalApiException { Status: 404 } => -32002,
            LocalApiException { Status: 400 or 403 } => -32602,
            _ => -32603
        };
        var message = error is LocalApiException api
            ? $"{api.Code}: {api.Message}" : "Lost connection to Lumi. Check Programmatic access in Settings.";
        var details = new JsonObject { ["code"] = code, ["message"] = message };
        if (code == -32002)
            details["data"] = new JsonObject { ["sessionId"] = sessionId };
        Reply(id, details, "error");
    }

    private static string? String(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var field)
        && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static JsonElement Array(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var field)
        && field.ValueKind == JsonValueKind.Array ? field : throw new JsonException();

    private static Guid SessionId(JsonElement parameters)
    {
        var value = String(parameters, "sessionId") ?? throw new JsonException();
        return Guid.TryParse(value, out var id) && id.ToString() == value ? id : throw UnknownSession();
    }

    private static LocalApiException UnknownSession() => new(404, "session_not_found", "Create or resume this session first.");

    private static string Content(JsonElement block) => String(block, "type") switch
    {
        "text" => String(block, "text") ?? throw new JsonException(),
        // A reference is context, not permission to read a file or fetch a URL.
        "resource_link" when Uri.TryCreate(String(block, "uri"), UriKind.Absolute, out var uri)
            => $"\n[Resource: {String(block, "name")}] {uri.AbsoluteUri}\n",
        _ => throw new JsonException()
    };
}
