#if DEBUG
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Lumi.Services;
using Lumi.Services.Remote;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;

namespace Lumi.Qa;

/// <summary>
/// Runs a real agent CLI without an account at its vendor or its quota. The CLI can send its model requests to any address
/// that speaks its vendor's API; this one has a Copilot model answer them, through the SDK and Lumi's own sign-in, which the
/// CLI never sees. For testing only, and never part of a shipping build.
/// </summary>
internal abstract class CopilotModelEndpoint : IDisposable
{
    /// <summary>A part of a reply: words, a thought, or a call of one of the CLI's tools with its arguments.</summary>
    protected readonly record struct Piece(string Text, bool IsThought = false, string? CallId = null, string CallName = "");

    private readonly CopilotService _copilot;
    private readonly RemoteHttpListener _listener;
    // The CLI sends the whole conversation with every request. A session that was there for it only needs what is new.
    private readonly List<Talk> _talks = [];

    protected CopilotModelEndpoint(CopilotService copilot, string model)
    {
        if (!DataStore.UsesIsolatedProfile)
            throw new InvalidOperationException("Use a profile of its own (LUMI_APPDATA_DIR): this changes how the profile's agents reach their models.");
        (_copilot, Model) = (copilot, model);
        _listener = new(AnswerAsync, static (_, _, _) => RemoteHttpPreflightResult.Allow(100 << 20));
        _listener.Start(0, loopbackOnly: true);
    }

    /// <summary>The tools in front of the model in the CLI's latest request.</summary>
    internal IReadOnlyList<string> Offered { get; private set; } = [];

    protected string Model { get; }
    protected string Address => $"http://127.0.0.1:{_listener.Port}";

    public virtual void Dispose() => _listener.Dispose();

    /// <summary>Answers one request of the CLI, in its vendor's format.</summary>
    protected abstract Task AnswerAsync(RemoteHttpContext context, CancellationToken ct);

    protected static AIFunctionDeclaration Declare(string name, string? description, JsonNode? schema) =>
        new CliTool(name, description, JsonDocument.Parse((schema ?? new JsonObject { ["type"] = "object" }).ToJsonString()).RootElement);

    protected async IAsyncEnumerable<Piece> ReplyAsync(
        string instructions, AIFunctionDeclaration[] tools, List<Message> messages, [EnumeratorCancellation] CancellationToken ct)
    {
        Offered = [.. tools.Select(static tool => tool.Name)];
        var last = messages[^1];
        var before = Words(messages.Take(messages.Count - 1));
        Talk? talk;
        lock (_talks)
        {
            talk = _talks.Find(talk => last.Results.Count > 0 ? talk.Calls.Count > 0 && talk.Calls.IsSubsetOf(last.Results.Keys)
                : talk.Calls.Count == 0 && talk.Instructions == instructions && talk.Words == before);
            if (talk is not null)
                _talks.Remove(talk);
        }

        var isDone = false;
        try
        {
            if (talk is null)
            {
                await _copilot.ConnectAsync(ct);
                var config = await _copilot.BuildLightweightSessionConfigAsync(new() { SystemPrompt = instructions, Model = Model, Streaming = true }, ct);
                config.Tools.Definitions = tools;
                config.Tools.AvailableTools = new ToolSet().AddCustom("*");
                config.Tools.ExcludedTools = null;
                config.Tools.Search = new() { Enabled = false };
                talk = new(await _copilot.CreateSessionAsync(config, ct), instructions, tools);
                await talk.Session.SendAsync(Retell(messages), ct);
            }
            else
                await talk.ContinueAsync(last, tools, ct);

            var said = "";
            await foreach (var piece in talk.Reply.Reader.ReadAllAsync(ct))
            {
                if (piece.CallId is { } call)
                    talk.Calls.Add(call);
                else if (!piece.IsThought)
                    said += piece.Text;
                yield return piece;
            }
            talk.Words = Words([.. messages, new(true) { Words = { said } }]);
            isDone = true;
        }
        finally
        {
            lock (_talks)
            {
                if (isDone)
                    _talks.Add(talk!);
                if (_talks.Count > 16)
                    (talk, _) = (_talks[0], _talks.Remove(_talks[0]));
                else if (isDone)
                    talk = null;
            }
            if (talk is not null)
                await _copilot.DisposeAndDeleteSessionAsync(talk.Session);
        }
    }

    /// <summary>The conversation as text, for a session that wasn't there.</summary>
    private static MessageOptions Retell(List<Message> messages)
    {
        var isAsked = messages[^1] is { IsModel: false, Results.Count: 0 };
        var past = string.Join("\n\n", messages.Take(messages.Count - (isAsked ? 1 : 0))
            .Select(static message => message.IsModel ? $"<you>\n{message.Text}\n</you>" : $"<user>\n{message.Text}\n</user>"));
        return new()
        {
            Prompt = past.Length == 0 ? messages[^1].Text
                : isAsked ? $"Our conversation so far, oldest first:\n\n{past}\n\nMy next message:\n\n{messages[^1].Text}"
                : $"This is your conversation so far, oldest first. Go on from its end: answer, or call your tools.\n\n{past}",
            Attachments = [.. messages.SelectMany(static message => message.Pictures)]
        };
    }

    private static string Words(IEnumerable<Message> messages) => string.Join('\n', messages
        .Select(static message => string.Concat(message.Words.SelectMany(static words => words).Where(static letter => !char.IsWhiteSpace(letter))))
        .Where(static words => words.Length > 0));

    /// <summary>A message of the CLI's conversation, with the results its tools gave for the model's calls.</summary>
    protected sealed class Message(bool isModel)
    {
        private readonly List<string> _parts = [];

        public bool IsModel => isModel;
        public string Text => string.Join('\n', _parts);
        public List<string> Words { get; init; } = [];
        public Dictionary<string, string> Results { get; } = [];
        public List<AttachmentBlob> Pictures { get; } = [];

        public void Say(string words)
        {
            _parts.Add(words);
            Words.Add(words);
        }

        public void Show(string type, string data)
        {
            _parts.Add("[picture]");
            Pictures.Add(new() { MimeType = type, Data = data });
        }

        public void Call(string tool, string? arguments) => _parts.Add($"<tool_call name=\"{tool}\">{arguments}</tool_call>");

        public void Give(string? call, string? tool, string result)
        {
            _parts.Add($"<tool_result name=\"{tool}\">{result}</tool_result>");
            Results[call ?? ""] = result;
        }
    }

    // The CLI asks for approval itself, before it runs one.
    private sealed class CliTool(string name, string? description, JsonElement schema) : AIFunctionDeclaration
    {
        public override string Name => name;
        public override string Description => description ?? "";
        public override JsonElement JsonSchema => schema;
        // Some CLIs call a tool of theirs as Copilot calls one.
        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } = new Dictionary<string, object?> { ["skip_permission"] = true, ["is_override"] = true };
    }

    /// <summary>
    /// A session that follows one conversation. The CLI runs its tools itself: a call ends a reply, and the session waits for
    /// the result, which comes with the next request.
    /// </summary>
    private sealed class Talk
    {
        private readonly Dictionary<string, string> _asked = [];
        private readonly Dictionary<string, ToolResultObject> _given = [];
        private AIFunctionDeclaration[] _tools;

        public Talk(CopilotSession session, string instructions, AIFunctionDeclaration[] tools)
        {
            (Session, Instructions, _tools) = (session, instructions, tools);
            var spoke = false;
            session.On<SessionEvent>(evt =>
            {
                switch (evt)
                {
                    case AssistantReasoningDeltaEvent thought:
                        Reply.Writer.TryWrite(new(thought.Data.DeltaContent, IsThought: true));
                        break;
                    case AssistantMessageDeltaEvent words:
                        spoke = true;
                        Reply.Writer.TryWrite(new(words.Data.DeltaContent));
                        break;
                    case AssistantMessageEvent message:
                        // An empty envelope before the commit mustn't make us send the streamed answer twice.
                        if (message.Data.ToolRequests is not { Length: > 0 }
                            && ViewModels.ChatViewModel.ShouldDeferAssistantMessageEvent(message.Data.Content, message.Data.Phase, message.Ephemeral))
                            break;
                        if (!spoke && message.Data.Content is { Length: > 0 } whole)
                            Reply.Writer.TryWrite(new(whole));
                        spoke = false;
                        if (message.Data.ToolRequests is not { Length: > 0 } calls)
                            break;
                        foreach (var call in calls)
                            Reply.Writer.TryWrite(new(call.Arguments?.GetRawText() ?? "{}", CallId: call.ToolCallId, CallName: call.Name));
                        Reply.Writer.TryComplete();
                        break;
                    case ExternalToolRequestedEvent request:
                        lock (_asked)
                            _asked[request.Data.ToolCallId] = request.Data.RequestId;
                        Answer();
                        break;
                    case SessionIdleEvent:
                        Reply.Writer.TryComplete();
                        break;
                    // The CLI can ask its model to end its turn without a word.
                    case SessionErrorEvent error when error.Data.Message.StartsWith("No response was returned", StringComparison.Ordinal):
                        Reply.Writer.TryComplete();
                        break;
                    case SessionErrorEvent error:
                        Reply.Writer.TryComplete(new InvalidOperationException(error.Data.Message));
                        break;
                }
            });
        }

        public CopilotSession Session { get; }
        public string Instructions { get; }
        public string Words { get; set; } = "";
        public HashSet<string> Calls { get; } = [];
        public Channel<Piece> Reply { get; private set; } = Channel.CreateUnbounded<Piece>();

        public async Task ContinueAsync(Message message, AIFunctionDeclaration[] tools, CancellationToken ct)
        {
            Reply = Channel.CreateUnbounded<Piece>();
            Calls.Clear();
            // A CLI can offer some of its tools only once the model looks for them.
            if (!tools.Select(static tool => tool.Name).SequenceEqual(_tools.Select(static tool => tool.Name)))
            {
                _tools = tools;
                await Session.Rpc.Tools.SetAsync([.. tools.Select(static tool => new ProtocolExternalToolDefinition
                {
                    Name = tool.Name, Description = tool.Description, SkipPermission = true, OverridesBuiltInTool = true,
                    Parameters = tool.JsonSchema.EnumerateObject().ToDictionary(static field => field.Name, static field => field.Value)
                })], ct);
            }
            var words = string.Join('\n', message.Words);
            if (message.Results.Count == 0)
            {
                await Session.SendAsync(new MessageOptions { Prompt = words, Attachments = [.. message.Pictures] }, ct);
                return;
            }
            // What the user said while the tools ran comes with their results.
            if (words.Length > 0)
                await Session.SendAsync(new MessageOptions { Prompt = words, Mode = "immediate" }, ct);
            var pictures = message.Pictures.ConvertAll(static picture => new ToolBinaryResult
            {
                Data = picture.Data ?? throw new InvalidDataException("Missing image data."),
                MimeType = picture.MimeType, Type = ToolBinaryResultType.Image
            });
            lock (_asked)
                foreach (var (call, result) in message.Results)
                    _given[call] = new()
                    {
                        TextResultForLlm = result, ResultType = "success", SkipLargeOutputProcessing = true,
                        BinaryResultsForLlm = call == message.Results.Keys.Last() && pictures.Count > 0 ? pictures : null
                    };
            Answer();
        }

        private void Answer()
        {
            lock (_asked)
                foreach (var call in _given.Keys.Intersect(_asked.Keys).ToArray())
                    if (_asked.Remove(call, out var request) && _given.Remove(call, out var result))
                        _ = Session.Rpc.Tools.HandlePendingToolCallAsync(request, result);
        }
    }
}
#endif
