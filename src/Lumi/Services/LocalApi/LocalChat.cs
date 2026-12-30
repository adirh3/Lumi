using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Lumi.Models;

namespace Lumi.Services.LocalApi;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LocalChatRequest(
    string? Message = null, Guid? SessionId = null, string? Project = null, string? Agent = null,
    string? Cwd = null, LocalConnector[]? McpServers = null, bool WaitForInput = false)
{
    public LocalConfigChange[]? ConfigOptions { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LocalSessionRequest(Guid? SessionId = null, string? Cwd = null, string? Cursor = null,
    string? Title = null, string? ConfigId = null, string? Value = null);

internal sealed record LocalSessionInfo(Guid SessionId, string Cwd, string Title, DateTimeOffset UpdatedAt);
internal sealed record LocalSessionResult(Guid? SessionId = null, LocalSessionInfo[]? Sessions = null,
    string? NextCursor = null, string? Title = null, LocalConfigOption[]? ConfigOptions = null);

internal sealed record LocalConfigChange(string ConfigId, string Value);
internal sealed record LocalConfigChoice(string Value, string Name);
internal sealed record LocalConfigOption(string Id, string Name, string Category, string CurrentValue, LocalConfigChoice[] Options)
{
    public string Type => "select";
}

internal sealed record LocalConnector(string Name, string Command, string[] Args, LocalVariable[] Env, string? Type)
{
    public static void Validate(LocalChatRequest request, LumiAgent? agent)
    {
        if (request.McpServers is not { Length: > 0 } servers)
            return;
        if (!request.WaitForInput || agent is { McpServerIds.Count: > 0 })
            throw new LocalApiException(403, "connector_not_allowed",
                "Client connectors require interactive approval in Lumi and an agent without a connector allowlist.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in servers)
        {
            if (server is not { Type: null or "stdio", Args: not null, Env: not null }
                || string.IsNullOrWhiteSpace(server.Name) || !names.Add(server.Name)
                || string.IsNullOrWhiteSpace(server.Command) || !Path.IsPathFullyQualified(server.Command)
                || server.Command.Contains('\0') || server.Args.Any(arg => arg is null || arg.Contains('\0'))
                || server.Env.Any(e => e is null || string.IsNullOrWhiteSpace(e.Name) || e.Name.Contains('=')
                    || e.Name.Contains('\0') || e.Value is null || e.Value.Contains('\0'))
                || server.Env.DistinctBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Count() != server.Env.Length)
                throw new LocalApiException(400, "invalid_connector", "Expected a named stdio server with an absolute command, args and env.");
        }
    }
}
internal sealed record LocalVariable(string Name, string Value);
internal sealed record LocalChatReply(Guid SessionId, string Text, string StopReason)
{
    public string AsResultEvent() => LocalChatJson.ResultEvent(this, LocalChatJson.Default.LocalChatReply);
}

internal sealed record LocalChatUpdate(string Type, Guid SessionId, Guid? TurnId = null, string? Text = null,
    Guid? MessageId = null, string? ToolCallId = null, string? Name = null, string? Status = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LocalChatRequest))]
[JsonSerializable(typeof(LocalSessionRequest))]
[JsonSerializable(typeof(LocalSessionResult))]
[JsonSerializable(typeof(LocalChatReply))]
[JsonSerializable(typeof(LocalChatUpdate))]
[JsonSerializable(typeof(AcpAccessRequest))]
[JsonSerializable(typeof(AcpAccessReply))]
internal partial class LocalChatJson : JsonSerializerContext
{
    public static string ResultEvent<T>(T value, JsonTypeInfo<T> type)
    {
        var result = JsonSerializer.SerializeToNode(value, type)!.AsObject();
        result["type"] = "result";
        return result.ToJsonString();
    }
}

internal sealed class LocalApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>One external request, not the lifetime of the desktop chat or its provider session.</summary>
internal sealed class LocalChatTurn(Chat chat, LocalChatRequest request, bool stream, CancellationToken lifetime) : IDisposable
{
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    private readonly TaskCompletionSource<LocalChatReply?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<LocalChatUpdate>? _updates = stream ? Channel.CreateBounded<LocalChatUpdate>(256) : null;
    private readonly Dictionary<string, string> _tools = [];
    private Guid _promptId;
    private Guid _streamingId;
    private int _sent;

    public Guid Id { get; } = Guid.NewGuid();
    public Chat Chat => chat;
    public bool WaitForInput => request.WaitForInput;
    public LocalConnector[] Connectors => request.McpServers ?? [];
    public long Sequence { get; private set; }
    public bool AwaitingReply { get; set; }
    public CancellationToken Token => _stop.Token;
    public Task<LocalChatReply?> Completion => _completion.Task;
    public ChannelReader<LocalChatUpdate>? Updates => _updates?.Reader;
    public LocalApiException? Interruption { get; private set; }

    public static LocalApiException Busy() =>
        new(409, "session_busy", "This chat is busy or paused. Finish its current turn first.");

    public void Start(long sequence)
    {
        Sequence = sequence;
        _promptId = chat.Messages[^1].Id;
        Publish(new("started", chat.Id, TurnId: Id));
    }

    public void Text(ChatMessage message)
    {
        if (_updates is null || _completion.Task.IsCompleted)
            return;
        if (_streamingId != message.Id)
        {
            _streamingId = message.Id;
            _sent = 0;
        }
        if (message.Content.Length > _sent)
        {
            Publish(new("text", chat.Id, Text: message.Content[_sent..], MessageId: message.Id));
            _sent = message.Content.Length;
        }
    }

    public void ToolStarted(string id, string name)
    {
        if (_updates is not null && _tools.TryAdd(id, name))
            Publish(new("tool", chat.Id, ToolCallId: id, Name: name, Status: "in_progress"));
    }

    public void ToolFinished(string id, bool success)
    {
        if (_tools.Remove(id, out var name))
            Publish(new("tool", chat.Id, ToolCallId: id, Name: name, Status: success ? "completed" : "failed"));
    }

    public void NeedsInput(ChatAttention attention)
    {
        if (WaitForInput)
            Publish(new("input", chat.Id, Text: attention.Kind == ChatAttentionKind.Approval ? "Approval required" : attention.Text,
                Name: attention.Kind.ToString().ToLowerInvariant()));
        else
            Cancel(new(409, "interaction_required", "This turn was stopped. Use --wait or waitForInput to answer in Lumi."));
    }

    public void Finish(bool cancelled)
    {
        if (_completion.Task.IsCompleted)
            return;
        if (cancelled)
        {
            _completion.TrySetResult(new(chat.Id, "", "cancelled"));
            return;
        }

        // The current exchange is still live here, before the tail rolls into storage. Never
        // substitute a prior answer, progress alongside a tool call, or a subagent's text.
        var first = chat.Messages.FindLastIndex(m => m.Id == _promptId);
        var answers = chat.Messages.Skip(first + 1).Where(m =>
            m is { Role: "assistant", ParentToolCallId: null, IsProgress: not true, IsInterrupted: false }
            && !string.IsNullOrWhiteSpace(m.Content));
        var reply = first < 0 ? null : answers.LastOrDefault();
        if (reply is not null)
            Text(reply);
        // Reasoning can split one model call into several answer messages. Without a call
        // id there's no evidence that an earlier message belongs to the same answer.
        var text = reply?.ApiCallId is { Length: > 0 } callId
            ? string.Join("\n\n", answers.Where(m => m.ApiCallId == callId).Select(m => m.Content))
            : reply?.Content ?? "";
        _completion.TrySetResult(new(chat.Id, text, "end_turn"));
    }

    public void Fail() => _completion.TrySetResult(null);

    public void Cancel(LocalApiException? reason = null)
    {
        if (_stop.IsCancellationRequested || _completion.Task.IsCompleted)
            return;
        Interruption = reason;
        _stop.Cancel();
    }

    private void Publish(LocalChatUpdate update)
    {
        if (_updates is not null && !_completion.Task.IsCompleted && !_updates.Writer.TryWrite(update))
            Cancel(new(503, "slow_client", "The client could not keep up with the response."));
    }

    public void CompleteUpdates() => _updates?.Writer.TryComplete();
    public void Dispose() => _stop.Dispose();
}
