using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lumi.Localization;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Services.Acp;

/// <summary>
/// A tool call as an ACP agent reports it, in the words Copilot uses for the same work. The transcript, its file
/// changes and the approval cards then need to know only one vocabulary.
/// </summary>
internal sealed record AcpToolCall(string Name, JsonObject Arguments, string? Title = null)
{
    public static string Shell { get; } = OperatingSystem.IsWindows() ? "powershell" : "bash";

    /// <summary>A tool of the agent's own that Lumi has one for. The agent is turned away and uses that one, so the user isn't told of this.</summary>
    public bool IsReplaced { get; init; }

    /// <summary>The MCP server a tool belongs to, the server's own name for it, and how a connector is reached.</summary>
    public string? Server { get; init; }
    public string? ServerTool { get; init; }
    public McpServerTransport? Transport { get; init; }

    /// <summary>Its connector says it changes nothing.</summary>
    public bool IsReadOnly { get; init; }

    /// <summary>A read that can include files below the path it names.</summary>
    public bool MayReadFolder { get; init; } = Name is "grep" or "glob";

    /// <summary>A file it changes in a way Lumi has no words for, so that the rules for that file still hold.</summary>
    public string? ChangedPath { get; init; }

    /// <summary>
    /// The agent's own words, when it doesn't say what exactly the call does. No rule can tell then, and allowing it says nothing
    /// of the next one.
    /// </summary>
    public string? Unclear { get; init; }

    public static AcpToolCall Hosted(string server, string tool, JsonObject arguments, string? title = null) =>
        new(server == AcpToolServer.Name ? tool : $"{server}-{tool}", arguments, title) { Server = server, ServerTool = tool };

    /// <summary>An argument as text. A model can get its type wrong, and what it asked for must still be seen.</summary>
    public static string? Text(JsonNode? argument) =>
        argument is JsonValue value && value.TryGetValue<string>(out var text) ? text : argument?.ToJsonString();

    /// <param name="servers">The MCP servers the session was given.</param>
    /// <param name="readOwn">Reads the vendor's own tools, whose names and arguments ACP doesn't define.</param>
    public static AcpToolCall Read(JsonObject call, IEnumerable<string> servers, Func<string, JsonObject, AcpToolCall?>? readOwn)
    {
        var name = (string?)call["name"] ?? "";
        var title = (string?)call["title"];
        var input = (call["rawInput"] as JsonObject)?.DeepClone().AsObject() ?? [];
        if (readOwn?.Invoke(name, input) is { } own)
            return own with { Title = own.Title ?? title };

        // Agents join a server and its tool in their own way: mcp_lumi_react, mcp__lumi__react, lumi/react. The
        // longest server name goes first, so "lumi" doesn't claim the tools of "lumi-mcp". ACP has no field for the name.
        // The title can hold it, but that of a command or an edit can be "lumi/build.cmd", which nobody allowed.
        var tool = name.Length > 0 || (string?)call["kind"] is not (null or "other") ? name : title ?? "";
        foreach (var server in servers.OrderByDescending(static server => server.Length))
        {
            var match = Regex.Match(tool,
                $@"^(?:mcp[_\-.]+{Regex.Escape(server)}[_\-./:]+|{Regex.Escape(server)}[\-./:]+)(\S+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success)
                return Hosted(server, match.Groups[1].Value, input, title);
        }

        // A patch has a diff for each of its parts. Not every agent shows an edit as one.
        var diffs = (call["content"] as JsonArray ?? []).OfType<JsonObject>().Where(static item => (string?)item["type"] == "diff").ToArray();
        var path = (string?)diffs.FirstOrDefault()?["path"] ?? (string?)(call["locations"] as JsonArray)?.FirstOrDefault()?["path"]
            ?? Argument(input, "path", "filepath", "file");
        var (before, after) = diffs is [var diff, ..] ? ((string?)diff["oldText"], (string?)diff["newText"])
            : (Argument(input, "oldstring", "oldtext", "oldstr"), Argument(input, "newstring", "newtext", "newstr"));
        // What wasn't there before is a new file.
        var whole = diffs.Length == 0 ? Argument(input, "content", "contents", "filetext") : before is null ? after : null;
        // Not every agent says what kind of call it is. What it changes or runs tells.
        var command = CommandIn(input);
        var kind = (string?)call["kind"];
        if (kind is null or "other")
            kind = diffs.Length > 0 ? "edit" : command is not null ? "execute" : null;
        var changes = kind is "edit" or "delete" or "move";
        return kind switch
        {
            "execute" => new(Shell, new() { ["command"] = command ?? title }, title) { Unclear = command is null ? TextOf(call) ?? "" : null },
            "read" when path is not null => new("view", new() { ["path"] = path }, title),
            "edit" when diffs.Length > 1 => new("multi_replace_string_in_file", new()
            {
                ["replacements"] = new JsonArray([.. diffs.Select(static part => new JsonObject
                {
                    ["path"] = (string?)part["path"], ["oldString"] = (string?)part["oldText"], ["newString"] = (string?)part["newText"]
                })])
            }, title),
            "edit" when path is not null && whole is not null => new("create", new() { ["path"] = path, ["file_text"] = whole }, title),
            "edit" when path is not null && after is not null =>
                new("edit", new() { ["path"] = path, ["old_str"] = before, ["new_str"] = after }, title),
            _ => new("acp:" + (name.Length > 0 ? name : kind ?? "tool"), input, title)
            {
                ChangedPath = changes ? path : null,
                Unclear = kind is not null && !(changes && path is null) ? null : input.Count > 0 ? "" : TextOf(call) ?? ""
            }
        };
    }

    /// <summary>What a call has in text, or null when it has none.</summary>
    public static string? TextOf(JsonObject call) => (call["content"] as JsonArray ?? [])
        .Select(static item => (string?)item?["content"]?["text"]).OfType<string>().ToArray() is { Length: > 0 } texts ? string.Join('\n', texts) : null;

    /// <summary>The command among a call's arguments.</summary>
    public static string? CommandIn(JsonObject input) => Argument(input, "command", "commandline", "cmd");

    // Each agent spells them its own way: filePath, file_path.
    private static string? Argument(JsonObject input, params string[] names) =>
        Text(input.FirstOrDefault(field => names.Contains(field.Key.Replace("_", "", StringComparison.Ordinal), StringComparer.OrdinalIgnoreCase)).Value);

    /// <summary>What the agent asks permission for, as Copilot's runtime would ask: once, or for each file of a patch.</summary>
    /// <param name="agent">Stands for the server of a tool of the agent's own that Lumi has no words for.</param>
    public IReadOnlyList<PermissionRequest> ToPermissionRequests(string callId, string agent)
    {
        string? Text(string key) => Arguments[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        if (Name == Shell)
        {
            var command = Text("command") ?? "";
            return [new PermissionRequestShell
            {
                ToolCallId = callId, FullCommandText = command, Intention = Text("description") ?? Unclear ?? "",
                Commands = [], PossiblePaths = [], PossibleUrls = [], HasWriteFileRedirection = false,
                CanOfferSessionApproval = Unclear is null && AcpApprovals.CommandName(command) is not null
            }];
        }
        if (Server is null && Name is "view" or "glob" or "grep")
            return [new PermissionRequestRead { ToolCallId = callId, Path = Text("path") ?? "", Intention = Text("pattern") ?? "" }];
        if (Server is null && ToolDisplayHelper.IsFileEditTool(Name)
            && ToolDisplayHelper.ExtractAllDiffs(Name, Arguments.ToJsonString()) is { Count: > 0 } edits)
        {
            var creates = ToolDisplayHelper.IsFileCreateTool(Name);
            return [.. edits.GroupBy(static edit => edit.FilePath).Select(file => new PermissionRequestWrite
            {
                ToolCallId = callId, FileName = file.Key, Intention = "", CanOfferSessionApproval = true,
                NewFileContents = creates ? file.First().NewText : null,
                Diff = creates ? "" : string.Concat(file.Select(static edit => Lines('-', edit.OldText) + Lines('+', edit.NewText)))
            })];
        }
        if (ChangedPath is { } changed)
            return [new PermissionRequestWrite { ToolCallId = callId, FileName = changed, Intention = Title ?? "", Diff = "", CanOfferSessionApproval = true }];
        return [new PermissionRequestMcp
        {
            ToolCallId = callId, ServerName = Server ?? agent,
            ToolName = ServerTool ?? (Unclear is null ? null : Title) ?? Name.Replace("acp:", "", StringComparison.Ordinal),
            ToolTitle = Title ?? ServerTool ?? Name, ReadOnly = IsReadOnly,
            Args = ToElement(Unclear is { Length: > 0 } words ? new JsonObject { ["details"] = words } : Arguments)
        }];

        static string Lines(char sign, string? text) => string.IsNullOrEmpty(text) ? ""
            : string.Concat(text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Select(line => $"{sign}{line}\n"));
    }

    [return: NotNullIfNotNull(nameof(node))]
    public static JsonElement? ToElement(JsonNode? node)
    {
        if (node is null)
            return null;
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}

/// <summary>
/// One turn of an ACP agent, told in the events Copilot tells its own in. ACP sends patches: a call is started
/// once it is known, and what was said before it ends as commentary, not as another final reply.
/// The session keeps calls to it in order.
/// </summary>
internal sealed class AcpTurn(Action<SessionEvent> emit, Func<JsonObject, AcpToolCall> read)
{
    private sealed class Call
    {
        public JsonObject Reported { get; } = [];
        public AcpToolCall? Started { get; set; }
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public bool Finished { get; set; }
    }

    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, Call> _calls = [];
    private readonly Dictionary<string, SemaphoreSlim> _announced = [];
    private readonly System.Text.StringBuilder _text = new();
    private readonly System.Text.StringBuilder _thought = new();
    private bool _spoke;
    private int _piece;
    private readonly Queue<UserMessageEvent> _taken = [];
    private long _heardAt = Environment.TickCount64;
    private bool _stepEnded;
    private string? _message;

    public void Start() => emit(new AssistantTurnStartEvent { Data = new() { TurnId = _id } });

    public void Update(JsonNode update)
    {
        var kind = (string?)update["sessionUpdate"];
        // Another id starts another message, such as the answer to a steer or what the agent makes of a command that ended.
        if (kind is "agent_message_chunk" or "agent_thought_chunk" && (string?)update["messageId"] is { } message && message != _message)
        {
            if (_message is not null)
                FinishText(AssistantProgress.FinalAnswerPhase);
            _message = message;
        }
        switch (kind)
        {
            case "agent_message_chunk" when ((string?)update["content"]?["text"]) is { } text:
                FinishThought();
                _text.Append(text);
                // A model that has nothing to say can send characters nobody sees.
                if (!_spoke && (_spoke = text.Any(IsVisible)))
                    text = _text.ToString();
                if (_spoke)
                    emit(new AssistantMessageDeltaEvent { Data = new() { MessageId = $"{_id}:{_piece}", DeltaContent = text } });
                break;
            case "agent_thought_chunk" when ((string?)update["content"]?["text"]) is { } thought:
                _thought.Append(thought);
                emit(new AssistantReasoningDeltaEvent { Data = new() { ReasoningId = $"{_id}:{_piece}", DeltaContent = thought } });
                break;
            case "tool_call" or "tool_call_update":
                Report(update);
                break;
            case "plan" when update["entries"] is JsonArray entries:
                // ACP has a plan of its own, where Copilot's agent calls a tool to write one.
                var plan = $"{_id}:plan:{Guid.NewGuid():N}";
                StartTool(plan, new("update_todo", new()
                {
                    ["todos"] = new JsonArray([.. entries.Select(static entry => new JsonObject
                    {
                        ["title"] = (string?)entry?["content"], ["status"] = (string?)entry?["status"]
                    })])
                }));
                FinishTool(plan, true, "");
                break;
            case "usage_update" when update["used"] is { } used && update["size"] is { } size:
                emit(new SessionUsageInfoEvent
                {
                    Data = new() { CurrentTokens = (long)used, TokenLimit = (long)size, MessagesLength = 0 }
                });
                break;
            default:
                return;
        }
        _heardAt = Environment.TickCount64;
        _stepEnded = kind == "usage_update";
    }

    /// <summary>
    /// The agent seems done, which ACP says only of work a prompt asked for. Usage is the last it reports of a step, and
    /// the next one follows at once. Without that, only a long silence tells, with nothing running but what is meant to go on.
    /// </summary>
    /// <param name="quiet">How long a silence means it after a step.</param>
    /// <param name="refused">The agent was refused something, after which it may just stop.</param>
    public bool IsOver(TimeSpan quiet, bool refused) => _calls.Values.All(static call => call.Finished || GoesOn(call))
        && Environment.TickCount64 - _heardAt > quiet.TotalMilliseconds * (_stepEnded ? 1 : refused ? 5 : 30);

    public bool IsRunning => _calls.Values.Any(static call => !call.Finished);

    private static bool GoesOn(Call call) => call.Started?.Name == AcpToolCall.Shell && (string?)call.Reported["status"] == "in_progress"
        && AcpToolCall.Text(call.Started.Arguments["mode"]) == "async";

    /// <summary>
    /// Settles the commands that go on after the turn, such as a server the agent started, and returns them by the
    /// agent's own ids. Like Copilot's, their calls are done once they run in the background.
    /// </summary>
    public IReadOnlyDictionary<string, TaskInfoShell> LeaveRunning()
    {
        var left = new Dictionary<string, TaskInfoShell>();
        foreach (var (id, call) in _calls)
        {
            if (call.Finished || call.Started is not { } command || command.Name != AcpToolCall.Shell
                || (string?)call.Reported["status"] != "in_progress")
                continue;
            call.Finished = true;
            FinishTool(id, true, "");
            left[(string)call.Reported["toolCallId"]!] = Describe(id, call, command);
        }
        return left;
    }

    /// <summary>The command behind one of the agent's calls, by the agent's own id.</summary>
    public TaskInfoShell? CommandOf(string reported) =>
        _calls.TryGetValue($"{_id}:{reported}", out var call) && call.Started is { } command && command.Name == AcpToolCall.Shell
            ? Describe($"{_id}:{reported}", call, command) : null;

    private static TaskInfoShell Describe(string id, Call call, AcpToolCall command) => new()
    {
        Id = id, Command = AcpToolCall.Text(command.Arguments["command"]) ?? "", Description = AcpToolCall.Text(command.Arguments["description"]) ?? "",
        StartedAt = call.StartedAt, Status = Microsoft.Copilot.Rpc.TaskStatus.Running,
        ExecutionMode = TaskExecutionMode.Background, AttachmentMode = TaskShellInfoAttachmentMode.Attached
    };

    /// <summary>Takes in what the agent says about one of its calls, and returns the call once it is known.</summary>
    /// <param name="settled">Nothing more will come before Lumi acts on it, such as when the agent asks permission.</param>
    public (string Id, AcpToolCall? Call) Report(JsonNode update, bool settled = false)
    {
        var reported = (string?)update["toolCallId"] ?? throw new InvalidDataException(Loc.Get("AgentRuntime_Incompatible"));
        var id = $"{_id}:{reported}";
        if (!_calls.TryGetValue(id, out var call))
            _calls.Add(id, call = new());
        foreach (var (key, value) in update.AsObject())
            if (value is not null)
                call.Reported[key] = value.DeepClone();

        // It is pending while its arguments come in. Not every agent tells when they all have, and a command without its text says nothing.
        var status = (string?)call.Reported["status"];
        if (call.Started is null && (settled || status is not (null or "pending") && !IsBeingWritten(call.Reported)
            || call.Reported["rawInput"] is JsonObject { Count: > 0 } input && ((string?)call.Reported["kind"] != "execute" || AcpToolCall.CommandIn(input) is not null)))
        {
            call.Started = read(call.Reported);
            if (IsUntold(call))
            {
                FinishText(AssistantProgress.CommentaryPhase);
                Announcement(call.Started.Name).Release();
            }
            else
                StartTool(id, call.Started);
        }
        if (status is "completed" or "failed" && !call.Finished)
        {
            call.Finished = true;
            if (!IsUntold(call))
                FinishTool(id, status == "completed", Output(call.Reported, call.Started?.Name == AcpToolCall.Shell));
        }
        // Copilot's CLI can shorten a qualified name to just the tool when asking. Keep the
        // server it already named for this call; the bridge checks the arguments at invocation.
        if (settled && call.Started is { ServerTool: { } tool } hosted
            && (string?)update["kind"] is null or "other" && ((string?)update["name"] ?? (string?)update["title"]) == tool)
            return (id, hosted);
        // It can say more when it asks than when it started.
        return (id, settled ? read(call.Reported) : call.Started);
    }

    /// <summary>
    /// Some agents write the arguments as text while they come in, when to them the call is already in progress.
    /// They are all there once that is JSON.
    /// </summary>
    private static bool IsBeingWritten(JsonObject reported)
    {
        if (reported["rawInput"] is not null || (string?)reported["status"] != "in_progress"
            || AcpToolCall.TextOf(reported) is not { } text || text is not ("" or ['{', ..]))
            return false;
        try
        {
            reported["rawInput"] = text.EndsWith('}') ? JsonNode.Parse(text) : null;
        }
        catch (JsonException)
        {
            // It ends in the middle of them.
        }
        return reported["rawInput"] is null;
    }

    /// <summary>A refused call is over, whatever the agent still says of it.</summary>
    public void Refuse(string id, string reason)
    {
        if (_calls[id] is not { Finished: false } call)
            return;
        call.Finished = true;
        // The agent only hears of it now, however long the user took.
        (_heardAt, _stepEnded) = (Environment.TickCount64, false);
        FinishTool(id, false, reason);
    }

    // Lumi runs its own tools, so it knows more about them than the agent does, and tells of them itself.
    private static bool IsUntold(Call call) => call.Started is { Server: AcpToolServer.Name } or { IsReplaced: true };

    /// <summary>
    /// The agent announces a call on one pipe and makes it on another. Waiting a moment for the announcement
    /// keeps what it said before the call above it.
    /// </summary>
    public SemaphoreSlim Announcement(string tool) =>
        _announced.TryGetValue(tool, out var known) ? known : _announced[tool] = new(0);

    public void StartTool(string id, AcpToolCall tool)
    {
        FinishText(AssistantProgress.CommentaryPhase);
        var connector = tool.Server is not (null or AcpToolServer.Name);
        emit(new ToolExecutionStartEvent
        {
            Data = new()
            {
                ToolCallId = id, ToolName = tool.Name, ToolTitle = tool.Title, Arguments = AcpToolCall.ToElement(tool.Arguments),
                McpServerName = connector ? tool.Server : null, McpToolName = connector ? tool.ServerTool : null, McpTransport = tool.Transport
            }
        });
    }

    public void FinishTool(string id, bool succeeded, string output) => emit(new ToolExecutionCompleteEvent
    {
        Data = new()
        {
            ToolCallId = id, Success = succeeded,
            Result = succeeded ? new() { Content = output } : null, Error = succeeded ? null : new() { Message = output }
        }
    });

    public static string Output(JsonObject call, bool isCommand)
    {
        var text = AcpToolCall.TextOf(call) ?? "";
        // Some agents put it in a code block, which it has no use for in a terminal.
        if (isCommand && text.StartsWith("```", StringComparison.Ordinal) && text.TrimEnd().EndsWith("\n```", StringComparison.Ordinal))
        {
            var (start, end) = (text.IndexOf('\n') + 1, text.LastIndexOf("\n```", StringComparison.Ordinal));
            return end > start ? text[start..end] : "";
        }
        return text.Length > 0 ? text : call["rawOutput"] switch
        {
            null => "",
            JsonValue value when value.TryGetValue<string>(out var plain) => plain,
            var raw => (raw as JsonObject)?["output"]?.ToString() ?? raw.ToJsonString()
        };
    }

    private void FinishThought()
    {
        if (_thought.Length == 0)
            return;
        emit(new AssistantReasoningEvent { Data = new() { ReasoningId = $"{_id}:{_piece}", Content = _thought.ToString() } });
        _thought.Clear();
    }

    /// <summary>The agent has said nothing since its last tool call.</summary>
    public bool IsSilent => !_spoke;

    private static bool IsVisible(char character) =>
        !char.IsWhiteSpace(character) && char.GetUnicodeCategory(character) is not (UnicodeCategory.Format or UnicodeCategory.Control);

    /// <summary>The last the agent said.</summary>
    public string LastWords { get; private set; } = "";

    /// <summary>More follows what the agent has said so far.</summary>
    public void Continue() => FinishText(AssistantProgress.CommentaryPhase);

    /// <summary>
    /// The agent has a message to take into its work. It gets to it once it has said what it is saying or about to say,
    /// or at once when it is waiting for a call. If its turn is stopped or fails before that, it never did.
    /// </summary>
    public void TakeIn(UserMessageEvent message)
    {
        _taken.Enqueue(message);
        if (!_spoke && _thought.Length == 0 && _calls.Values.Any(static call => !call.Finished && !GoesOn(call)))
            FinishText(AssistantProgress.CommentaryPhase);
    }

    private void FinishText(string phase)
    {
        FinishThought();
        if (_spoke)
            emit(new AssistantMessageEvent
            {
                Data = new() { MessageId = $"{_id}:{_piece}", Content = LastWords = _text.ToString(), Phase = phase }
            });
        _text.Clear();
        _spoke = false;
        _piece++;
        _message = null;
        while (_taken.TryDequeue(out var message))
            emit(message);
    }

    public void Finish()
    {
        FinishText(AssistantProgress.FinalAnswerPhase);
        emit(new AssistantTurnEndEvent { Data = new() { TurnId = _id } });
        emit(new AssistantIdleEvent { Data = new() });
    }

    public void Stop() => emit(new AbortEvent { Data = new() { Reason = AbortReason.UserInitiated } });

    /// <param name="cut">The agent ended a reply part way, so what it said is still the answer.</param>
    public void Fail(string message, bool cut)
    {
        if (!cut)
            _taken.Clear();
        FinishText(cut ? AssistantProgress.FinalAnswerPhase : AssistantProgress.CommentaryPhase);
        emit(new SessionErrorEvent { Data = new() { ErrorType = "agent", Message = message } });
    }
}
