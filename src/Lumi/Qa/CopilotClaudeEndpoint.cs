#if DEBUG
using System.Text;
using System.Text.Json.Nodes;
using Lumi.Services;
using Lumi.Services.Remote;
using Microsoft.Copilot;

namespace Lumi.Qa;

/// <summary>Has a Copilot model answer Claude Code, which speaks Anthropic's Messages API.</summary>
internal sealed class CopilotClaudeEndpoint : CopilotModelEndpoint
{
    private static readonly string[] Settings = ["ANTHROPIC_BASE_URL", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"];

    public CopilotClaudeEndpoint(CopilotService copilot, string model) : base(copilot, model)
    {
        // The CLI inherits these.
        foreach (var (name, value) in Settings.Zip([Address, "none", "1"]))
            Environment.SetEnvironmentVariable(name, value);
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var name in Settings)
            Environment.SetEnvironmentVariable(name, null);
    }

    protected override async Task AnswerAsync(RemoteHttpContext context, CancellationToken ct)
    {
        var tokens = context.Request.Body.Length / 4;

        if (context.Request.Path.EndsWith("/count_tokens", StringComparison.Ordinal))
        {
            await context.WriteJsonAsync(new JsonObject { ["input_tokens"] = tokens }.ToJsonString(), ct);
            return;
        }
        if (!context.Request.Path.EndsWith("/v1/messages", StringComparison.Ordinal))
        {
            await context.WriteJsonAsync("""{"type":"error","error":{"type":"not_found_error","message":"Not supported"}}""", ct, 404);
            return;
        }

        var request = JsonNode.Parse(context.Request.Body)!;
        var message = new JsonObject
        {
            ["id"] = $"msg_{Guid.NewGuid():N}", ["type"] = "message", ["role"] = "assistant", ["model"] = (string?)request["model"],
            ["content"] = new JsonArray(), ["stop_reason"] = null, ["stop_sequence"] = null,
            ["usage"] = new JsonObject { ["input_tokens"] = tokens, ["output_tokens"] = 1 }
        };
        var stream = (bool?)request["stream"] == true ? await context.BeginEventStreamAsync(ct) : null;
        await TellAsync("message_start", new() { ["message"] = message.DeepClone() });

        var blocks = message["content"]!.AsArray();
        JsonObject? open = null;
        var written = 0;
        try
        {
            await foreach (var piece in ReplyAsync(Instructions(request["system"]), Tools(request), Read(request), ct))
            {
                written += piece.Text.Length;
                if (piece.CallId is { } call)
                {
                    await OpenAsync(new() { ["type"] = "tool_use", ["id"] = call, ["name"] = piece.CallName, ["input"] = new JsonObject() });
                    open!["input"] = JsonNode.Parse(piece.Text);
                    await ChangeAsync(new() { ["type"] = "input_json_delta", ["partial_json"] = piece.Text });
                    continue;
                }
                var kind = piece.IsThought ? "thinking" : "text";
                if ((string?)open?["type"] != kind)
                    await OpenAsync(new() { ["type"] = kind, [kind] = "" });
                open![kind] = (string?)open[kind] + piece.Text;
                await ChangeAsync(new() { ["type"] = kind + "_delta", [kind] = piece.Text });
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or IOException))
        {

            await OpenAsync(new() { ["type"] = "text", ["text"] = "" });
            await ChangeAsync(new() { ["type"] = "text_delta", ["text"] = $"[Copilot couldn't answer: {ex.Message}]" });
        }
        await CloseAsync();

        message["stop_reason"] = blocks.Any(static block => (string?)block!["type"] == "tool_use") ? "tool_use" : "end_turn";
        message["usage"]!["output_tokens"] = written / 4 + 1;
        await TellAsync("message_delta", new()
        {
            ["delta"] = new JsonObject { ["stop_reason"] = (string?)message["stop_reason"], ["stop_sequence"] = null },
            ["usage"] = message["usage"]!.DeepClone()
        });
        await TellAsync("message_stop", []);
        if (stream is null)
            await context.WriteJsonAsync(message.ToJsonString(), ct);
        else
            await context.CompleteEventStreamAsync(stream);

        async Task OpenAsync(JsonObject block)
        {
            await CloseAsync();
            open = block;
            blocks.Add((JsonNode)block);
            await TellAsync("content_block_start", new() { ["index"] = blocks.Count - 1, ["content_block"] = block.DeepClone() });
        }

        Task ChangeAsync(JsonObject delta) => TellAsync("content_block_delta", new() { ["index"] = blocks.Count - 1, ["delta"] = delta });

        async Task CloseAsync()
        {
            if (open is null)
                return;
            // A thought comes back with the next request, and is only taken with its signature.
            if ((string?)open["type"] == "thinking")
                await ChangeAsync(new() { ["type"] = "signature_delta", ["signature"] = "none" });
            open = null;
            await TellAsync("content_block_stop", new() { ["index"] = blocks.Count - 1 });
        }

        async Task TellAsync(string type, JsonObject data)
        {
            if (stream is null)
                return;
            data["type"] = type;
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"event: {type}\ndata: {data.ToJsonString()}\n\n"), ct);
            await stream.FlushAsync(ct);
        }
    }

    // Tools Anthropic runs itself come without a schema, and nobody runs them here.
    private static Microsoft.Extensions.AI.AIFunctionDeclaration[] Tools(JsonNode request) =>
        [.. (request["tools"] as JsonArray ?? []).Where(static tool => tool!["input_schema"] is not null)
            .Select(static tool => Declare((string)tool!["name"]!, (string?)tool["description"], tool["input_schema"]))];

    private static List<Message> Read(JsonNode request)
    {
        var tools = new Dictionary<string, string>();
        var messages = new List<Message>();
        foreach (var said in request["messages"]!.AsArray())
        {
            // Some come in several, or from the system, in the middle of a conversation.
            var isModel = (string?)said!["role"] == "assistant";
            if (messages.Count == 0 || messages[^1].IsModel != isModel)
                messages.Add(new(isModel));
            foreach (var block in Blocks(said["content"]))
                switch ((string?)block["type"])
                {
                    case "text":
                        messages[^1].Say((string)block["text"]!);
                        break;
                    case "image":
                        Show(block);
                        break;
                    case "tool_use":
                        tools[(string)block["id"]!] = (string)block["name"]!;
                        messages[^1].Call((string)block["name"]!, block["input"]?.ToJsonString());
                        break;
                    case "tool_result":
                        var call = (string)block["tool_use_id"]!;
                        messages[^1].Give(call, tools.GetValueOrDefault(call),
                            string.Join('\n', Blocks(block["content"]).Select(static part => (string?)part["text"] ?? $"[{part["type"]}]")));
                        foreach (var picture in Blocks(block["content"]).Where(static part => (string?)part["type"] == "image"))
                            Show(picture);
                        break;
                }
        }
        return messages;

        void Show(JsonNode picture)
        {
            if ((string?)picture["source"]!["type"] == "base64")
                messages[^1].Show((string)picture["source"]!["media_type"]!, (string)picture["source"]!["data"]!);
        }
    }

    private static IEnumerable<JsonObject> Blocks(JsonNode? content) =>
        content is JsonArray blocks ? blocks.OfType<JsonObject>()
            : content is null ? [] : [new JsonObject { ["type"] = "text", ["text"] = (string?)content }];

    private static string Instructions(JsonNode? system) => string.Join('\n', Blocks(system).Select(static block => (string?)block["text"]));
}
#endif
