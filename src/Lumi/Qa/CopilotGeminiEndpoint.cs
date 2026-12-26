#if DEBUG
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Lumi.Services;
using Lumi.Services.Remote;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;

namespace Lumi.Qa;

/// <summary>
/// Runs the real Antigravity CLI without a Google account or its quota. The CLI can send its model requests to any address
/// that speaks Gemini's API; this one has a Copilot model answer them, through the SDK and Lumi's own sign-in, which the
/// CLI never sees. For testing only, and never part of a shipping build.
/// </summary>
internal sealed class CopilotGeminiEndpoint : IDisposable
{
    private readonly CopilotService _copilot;
    private readonly string _model;
    private readonly string _settings = Path.Combine(DataStore.AppDirectory, "antigravity", "antigravity-cli", "settings.json");
    private readonly RemoteHttpListener _listener;

    public CopilotGeminiEndpoint(CopilotService copilot, string model)
    {
        if (!DataStore.UsesIsolatedProfile)
            throw new InvalidOperationException("Use a profile of its own (LUMI_APPDATA_DIR): this changes the profile's Antigravity settings.");
        (_copilot, _model) = (copilot, model);
        _listener = new(AnswerAsync, static (_, _, _) => RemoteHttpPreflightResult.Allow(100 << 20));
        _listener.Start(0, loopbackOnly: true);
        // The CLI inherits these, and uses them only with the setting.
        Environment.SetEnvironmentVariable("GOOGLE_GEMINI_BASE_URL", $"http://127.0.0.1:{_listener.Port}");
        Environment.SetEnvironmentVariable("GEMINI_API_KEY", "none");
        DataStore.WriteAllTextAtomic(_settings, """{"modelProvider":"gemini"}""");
    }

    public void Dispose()
    {
        _listener.Dispose();
        File.Delete(_settings);
    }

    private async Task AnswerAsync(RemoteHttpContext context, CancellationToken ct)
    {
        if (!context.Request.Path.EndsWith(":streamGenerateContent", StringComparison.Ordinal))
        {
            await context.WriteJsonAsync("""{"error":{"code":404,"message":"Not supported"}}""", ct, 404);
            return;
        }
        var stream = await context.BeginEventStreamAsync(ct);
        try
        {
            await foreach (var part in ReplyAsync(JsonNode.Parse(context.Request.Body)!, ct))
                await WriteAsync(part);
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
                ["candidates"] = new JsonArray(candidate), ["modelVersion"] = _model,
                ["usageMetadata"] = new JsonObject { ["promptTokenCount"] = tokens, ["candidatesTokenCount"] = 1, ["totalTokenCount"] = tokens + 1 }
            };
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"data: {chunk.ToJsonString()}\r\n\r\n"), ct);
            await stream.FlushAsync(ct);
        }
    }

    private async IAsyncEnumerable<JsonObject> ReplyAsync(JsonNode request, [EnumeratorCancellation] CancellationToken ct)
    {
        await _copilot.ConnectAsync(ct);
        var config = await _copilot.BuildLightweightSessionConfigAsync(new()
        {
            SystemPrompt = string.Join('\n', Parts(request["systemInstruction"]).Select(static part => (string?)part["text"])), Model = _model, Streaming = true
        }, ct);
        AIFunctionDeclaration[] tools = [.. (request["tools"] as JsonArray ?? []).SelectMany(static group => group?["functionDeclarations"] as JsonArray ?? []).Select(Declare)];
        if (tools.Length > 0)
        {
            config.Tools.Definitions = tools;
            config.Tools.AvailableTools = [.. tools.Select(static tool => tool.Name)];
            config.Tools.ExcludedTools = null;
            config.Tools.Search = new() { Enabled = false };
        }

        var session = await _copilot.CreateSessionAsync(config, ct);
        try
        {
            var reply = Channel.CreateUnbounded<JsonObject>();
            var spoke = false;
            using var events = session.On<SessionEvent>(evt =>
            {
                switch (evt)
                {
                    case AssistantReasoningDeltaEvent thought:
                        reply.Writer.TryWrite(new() { ["text"] = thought.Data.DeltaContent, ["thought"] = true });
                        break;
                    case AssistantMessageDeltaEvent words:
                        spoke = true;
                        reply.Writer.TryWrite(new() { ["text"] = words.Data.DeltaContent });
                        break;
                    case AssistantMessageEvent message:
                        if (!spoke && message.Data.Content is { Length: > 0 } whole)
                            reply.Writer.TryWrite(new() { ["text"] = whole });
                        // The CLI runs its tools itself: a call ends this reply, and its result comes with the next request.
                        if (message.Data.ToolRequests is not { Length: > 0 } calls)
                            break;
                        foreach (var call in calls)
                            reply.Writer.TryWrite(new()
                            {
                                ["functionCall"] = new JsonObject
                                {
                                    ["id"] = call.ToolCallId, ["name"] = call.Name, ["args"] = JsonNode.Parse(call.Arguments?.GetRawText() ?? "{}")
                                }
                            });
                        reply.Writer.TryComplete();
                        break;
                    case AssistantTurnEndEvent or SessionIdleEvent:
                        reply.Writer.TryComplete();
                        break;
                    case SessionErrorEvent error:
                        reply.Writer.TryComplete(new InvalidOperationException(error.Data.Message));
                        break;
                }
            });
            await session.SendAsync(Conversation(request), ct);
            await foreach (var part in reply.Reader.ReadAllAsync(ct))
                yield return part;
        }
        finally
        {
            await _copilot.DisposeAndDeleteSessionAsync(session);
        }
    }

    private static IEnumerable<JsonObject> Parts(JsonNode? content) => (content?["parts"] as JsonArray ?? []).OfType<JsonObject>();

    private static AIFunctionDeclaration Declare(JsonNode? tool) => AIFunctionFactory.CreateDeclaration((string)tool!["name"]!, (string?)tool["description"],
        JsonDocument.Parse((tool["parametersJsonSchema"] ?? tool["parameters"] ?? new JsonObject { ["type"] = "object" }).ToJsonString()).RootElement);

    // The CLI sends the whole conversation with every request, so each is answered by a session of its own.
    private static MessageOptions Conversation(JsonNode request)
    {
        var pictures = new List<Attachment>();
        var contents = request["contents"]!.AsArray();
        string Read(JsonNode? content) => string.Join('\n', Parts(content).Where(static part => (bool?)part["thought"] != true).Select(part =>
        {
            TakePictures(part, pictures);
            return part["functionCall"] is { } call ? $"<tool_call name=\"{call["name"]}\">{call["args"]?.ToJsonString()}</tool_call>"
                : part["functionResponse"] is { } result ? $"<tool_result name=\"{result["name"]}\">{result.ToJsonString()}</tool_result>"
                : (string?)part["text"] ?? "[picture]";
        }));
        return new()
        {
            Prompt = contents.Count == 1 ? Read(contents[0])
                : "This is your conversation so far, oldest first. Go on from its end: answer, or call your tools.\n\n"
                    + string.Join("\n\n", contents.Select(content => (string?)content!["role"] == "model" ? $"<you>\n{Read(content)}\n</you>" : $"<user>\n{Read(content)}\n</user>")),
            Attachments = pictures
        };
    }

    // A tool's result can hold pictures as well.
    private static void TakePictures(JsonNode? node, List<Attachment> pictures)
    {
        if (node is JsonObject item && item["inlineData"] is JsonObject picture)
        {
            pictures.Add(new AttachmentBlob { MimeType = (string)picture["mimeType"]!, Data = (string)picture["data"]! });
            item.Remove("inlineData");
        }
        foreach (var child in node switch { JsonObject fields => fields.Select(static field => field.Value), JsonArray items => items, _ => [] })
            TakePictures(child, pictures);
    }
}
#endif
