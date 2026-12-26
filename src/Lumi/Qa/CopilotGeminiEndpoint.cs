#if DEBUG
using System.Text;
using System.Text.Json.Nodes;
using Lumi.Services;
using Lumi.Services.Remote;
using Microsoft.Copilot;

namespace Lumi.Qa;

/// <summary>Has a Copilot model answer the Antigravity CLI, which speaks Gemini's API.</summary>
internal sealed class CopilotGeminiEndpoint : CopilotModelEndpoint
{
    private readonly string _settings = Path.Combine(DataStore.AppDirectory, "antigravity", "antigravity-cli", "settings.json");

    public CopilotGeminiEndpoint(CopilotService copilot, string model) : base(copilot, model)
    {
        // The CLI inherits these, and uses them only with the setting.
        Environment.SetEnvironmentVariable("GOOGLE_GEMINI_BASE_URL", Address);
        Environment.SetEnvironmentVariable("GEMINI_API_KEY", "none");
        DataStore.WriteAllTextAtomic(_settings, """{"modelProvider":"gemini"}""");
    }

    public override void Dispose()
    {
        base.Dispose();
        File.Delete(_settings);
    }

    protected override async Task AnswerAsync(RemoteHttpContext context, CancellationToken ct)
    {
        if (!context.Request.Path.EndsWith(":streamGenerateContent", StringComparison.Ordinal))
        {
            await context.WriteJsonAsync("""{"error":{"code":404,"message":"Not supported"}}""", ct, 404);
            return;
        }
        var stream = await context.BeginEventStreamAsync(ct);
        try
        {
            var request = JsonNode.Parse(context.Request.Body)!;
            var instructions = string.Join('\n', Parts(request["systemInstruction"]).Select(static part => (string?)part["text"]));
            var tools = (request["tools"] as JsonArray ?? []).SelectMany(static group => group?["functionDeclarations"] as JsonArray ?? [])
                .Select(static tool => Declare((string)tool!["name"]!, (string?)tool["description"], tool["parametersJsonSchema"] ?? tool["parameters"]));
            await foreach (var piece in ReplyAsync(instructions, [.. tools], Read(request), ct))
                await WriteAsync(piece switch
                {
                    { CallId: { } call } => new()
                    {
                        ["functionCall"] = new JsonObject { ["id"] = call, ["name"] = piece.CallName, ["args"] = JsonNode.Parse(piece.Text) }
                    },
                    { IsThought: true } => new() { ["text"] = piece.Text, ["thought"] = true },
                    _ => new() { ["text"] = piece.Text }
                });
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or IOException))
        {
            await WriteAsync(new() { ["text"] = $"[Copilot couldn't answer: {ex.Message}]" });
        }
        await WriteAsync(new() { ["text"] = "" }, "STOP");
        await context.CompleteEventStreamAsync(stream);

        async Task WriteAsync(JsonObject part, string? finish = null)
        {
            var candidate = new JsonObject { ["index"] = 0, ["content"] = new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(part) } };
            if (finish is not null)
                candidate["finishReason"] = finish;
            var tokens = context.Request.Body.Length / 4;
            var chunk = new JsonObject
            {
                ["candidates"] = new JsonArray(candidate), ["modelVersion"] = Model,
                ["usageMetadata"] = new JsonObject { ["promptTokenCount"] = tokens, ["candidatesTokenCount"] = 1, ["totalTokenCount"] = tokens + 1 }
            };
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"data: {chunk.ToJsonString()}\r\n\r\n"), ct);
            await stream.FlushAsync(ct);
        }
    }

    private static IEnumerable<JsonObject> Parts(JsonNode? content) => (content?["parts"] as JsonArray ?? []).OfType<JsonObject>();

    private static List<Message> Read(JsonNode request)
    {
        var messages = new List<Message>();
        foreach (var content in request["contents"]!.AsArray())
        {
            var isModel = (string?)content!["role"] == "model";
            if (messages.Count == 0 || messages[^1].IsModel != isModel)
                messages.Add(new(isModel));
            foreach (var part in Parts(content).Where(static part => (bool?)part["thought"] != true))
            {
                TakePictures(part, messages[^1]);
                if (part["functionCall"] is { } call)
                    messages[^1].Call((string)call["name"]!, call["args"]?.ToJsonString());
                else if (part["functionResponse"] is { } result)
                    messages[^1].Give((string?)result["id"], (string?)result["name"], result["response"]?.ToJsonString() ?? "");
                else if ((string?)part["text"] is { Length: > 0 } words)
                    messages[^1].Say(words);
            }
        }
        return messages;
    }

    // A tool's result can hold pictures as well.
    private static void TakePictures(JsonNode? node, Message message)
    {
        if (node is JsonObject item && item["inlineData"] is JsonObject picture)
        {
            message.Show((string)picture["mimeType"]!, (string)picture["data"]!);
            item.Remove("inlineData");
        }
        foreach (var child in node switch { JsonObject fields => fields.Select(static field => field.Value), JsonArray items => items, _ => [] })
            TakePictures(child, message);
    }
}
#endif
