using System.Diagnostics;
using System.Text.Json.Nodes;
using Lumi.Localization;
using Lumi.Remote.Protocol;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Services.Acp;

internal sealed partial class AcpAgentSession
{
    /// <summary>
    /// Everything between a message and the agent being done with it. Each prompt that is still followed, and each
    /// Lumi tool that outlasted the agent's patience, keeps the turn open.
    /// </summary>
    private sealed class Turn(AcpTurn story)
    {
        private readonly CancellationTokenSource _stop = new();
        public AcpTurn Story => story;
        public int Open { get; set; }
        /// <summary>The agent is at work in it, so the chat has to hear how it ends.</summary>
        public bool IsUnderWay { get; set; }
        /// <summary>Prompts the agent hasn't answered yet. Between them it is free, and a message isn't a steer.</summary>
        public int Unanswered { get; set; }
        public HashSet<string>? Autonomous { get; set; }
        public bool Watching { get; set; }
        public Queue<UserMessageEvent> Steers { get; } = [];
        public List<string> Refusals { get; } = [];
        /// <summary>What the agent was refused before it ended its turn without a word.</summary>
        public string? Unheard { get; set; }
        public SemaphoreSlim Floor { get; } = new(1, 1);
        public string? Outcome { get; set; }
        public Exception? Error { get; set; }
        public CancellationToken Stopping => _stop.Token;
        /// <summary>Its stop leaves alone what earlier replies left running.</summary>
        public bool StopsAlone { get; set; }
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Stop() => _stop.Cancel();
    }

    private sealed record Usage(SessionUsageInfoEvent Context, SessionCost? Cost);

    private Dictionary<string, Usage>? _openingUsage;
    private Usage? _usage;
    public SessionCost? SessionCost => _usage?.Cost;

    public IDisposable On<T>(Action<T> handler) where T : SessionEvent
    {
        void Dispatch(SessionEvent evt)
        {
            if (evt is T value)
                handler(value);
        }

        // Subscribe and replay under the same gate so a newer report can never be overtaken by the replay.
        lock (_gate)
        {
            if (_usage is { } usage)
                Dispatch(usage.Context);
            Raised += Dispatch;
        }
        return new ActionDisposable(() => Raised -= Dispatch);
    }

    private void Emit(SessionEvent evt)
    {
        if (_lead is not null)
        {
            EmitForLead(evt);
            return;
        }
        try
        {
            Raised?.Invoke(evt);
        }
        catch (Exception ex)
        {
            // A listener's mistake must not end the agent's connection.
            Trace.TraceError("[ACP] A listener failed on {0}: {1}", evt.Type, ex);
        }
    }

    private void OnNotified(string method, JsonNode? args)
    {
        if (method != "session/update" || args?["update"] is not { } update || (string?)args["sessionId"] is not { Length: > 0 } id)
            return;
        if ((string?)update["sessionUpdate"] == "usage_update")
        {
            lock (_gate)
            {
                if (_openingUsage is { } opening)
                    opening[id] = ReadUsage(update);
                else if (!_isResting && id == SessionId)
                {
                    PublishUsage(ReadUsage(update));
                    _turn?.Story.Update(update);
                }
            }
            return;
        }

        // Loading a saved session replays its transcript before the session has its id, or before it is at work again.
        // SQLite already holds it.
        if (_isResting || id != SessionId)
            return;
        switch ((string?)update["sessionUpdate"])
        {
            case "config_option_update":
                ReadConfiguration(update, answered: false);
                break;
            case "current_mode_update":
                _mode = (string?)update["currentModeId"];
                break;
            case "async_task_spawned" or "async_task_state_update":
                lock (_gate)
                    HearTask(update);
                break;
            default:
                lock (_gate)
                    if (!HearCommand(update))
                        (_turn ?? (!_tellsOfTasks && (string?)update["sessionUpdate"] is "agent_message_chunk" or "agent_thought_chunk" or "tool_call" ? Wake() : null))
                            ?.Story.Update(update);
                break;
        }
    }

    private static Usage ReadUsage(JsonNode update)
    {
        if ((long?)update["used"] is not (>= 0 and var used) || (long?)update["size"] is not (>= 0 and var size))
            throw new InvalidDataException("Invalid ACP context usage.");

        SessionCost? cost = null;
        if (update["cost"] is { } reported)
        {
            if (reported is JsonObject && reported["amount"] is JsonValue value && value.TryGetValue<decimal>(out var amount)
                && amount >= 0 && reported["currency"] is JsonValue unit && unit.TryGetValue<string>(out var currency)
                && !string.IsNullOrWhiteSpace(currency))
                cost = new(amount, currency);
            else
                Trace.TraceWarning("[ACP] Ignored an invalid session cost.");
        }
        return new(new SessionUsageInfoEvent { Data = new() { CurrentTokens = used, TokenLimit = size, MessagesLength = 0 } }, cost);
    }

    private void PublishOpeningUsage()
    {
        if (_openingUsage?.GetValueOrDefault(SessionId) is { } usage)
            PublishUsage(usage);
        _openingUsage = null;
    }

    private void PublishUsage(Usage usage)
    {
        _usage = usage;
        Emit(usage.Context);
    }

    private Turn Begin()
    {
        _turnNumber++;
        _stopped = false;
        return _turn = new(new(Emit, ReadCall));
    }

    private AcpToolCall ReadCall(JsonObject reported)
    {
        var call = AcpToolCall.Read(reported, [AcpToolServer.Name, .. _connectors.Names], _owner.ReadTool);
        if (call.Server is not { } server)
            return call;
        if (server == AcpToolServer.Name)
            // Lumi settles its own when they reach it. Another server's tool can only look like one of them.
            return _ownTools.Contains(call.ServerTool!) ? call : new("acp:" + call.ServerTool, call.Arguments, call.Title);
        return DescribeConnectorCall(call, LentTool(server, call.ServerTool!));
    }

    public async Task<string> SendAsync(MessageOptions options, CancellationToken cancellationToken = default) =>
        (await SubmitAsync(options, cancellationToken).ConfigureAwait(false)).MessageId;

    internal async Task<string> AskAsync(string prompt, LightweightSessionOptions options, CancellationToken ct)
    {
        using var deltas = options.OnChunk is { } chunk ? On<AssistantMessageDeltaEvent>(e => chunk(e.Data.DeltaContent)) : null;
        using var usage = options.OnUsage is { } report ? On(report) : null;
        var (_, turn) = await SubmitAsync(new() { Prompt = prompt }, ct).ConfigureAwait(false);
        await turn.Ended.Task.WaitAsync(ct).ConfigureAwait(false);
        if (turn.Error is { } error)
            throw Explain(error);
        if (turn.Outcome != "end_turn")
            throw new InvalidOperationException(Loc.Get("Acp_TurnEnded", turn.Outcome ?? "?"));
        return turn.Story.LastWords;
    }

    private async Task<(string MessageId, Turn Turn)> SubmitAsync(MessageOptions options, CancellationToken cancellationToken)
    {
        var prompt = await DescribeAsync(options, cancellationToken).ConfigureAwait(false);
        var echo = new UserMessageEvent { Id = Guid.NewGuid(), Data = new() { Content = options.Prompt } };
        Turn turn;
        var steers = false;
        lock (_gate)
        {
            if (!IsConnected)
                throw Closed();
            if (_turn is null)
            {
                turn = Begin();
                Emit(echo);
                turn.Story.Start();
            }
            else if (!Capabilities.CanSteer)
                throw new InvalidOperationException(Loc.Remote_ChatAlreadyStartingTurn);
            else if ((turn = _turn).Unanswered > 0)
            {
                steers = _steersByRequest;
                if (!steers)
                    turn.Steers.Enqueue(echo);
            }
            else if (turn.Outcome is null)
                turn.Story.TakeIn(echo); // It is at work by itself.
            else
            {
                turn.Story.Continue();
                Emit(echo);
            }
            turn.Open++;
            turn.Unanswered++;
        }

        Task<JsonNode> reply;
        try
        {
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, turn.Stopping);
            await EnsureStartedAsync(stopping.Token).ConfigureAwait(false);
            if (steers && await SteerAsync(turn, echo, prompt, stopping.Token).ConfigureAwait(false))
                return (echo.Id.ToString(), turn);
            reply = await PromptAsync(turn, prompt, stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The agent never got it, so the sender hears why. Without another message there is no turn to tell of.
            lock (_gate)
                LetGo(turn);
            throw Explain(ex);
        }
        _ = HoldOpenAsync(turn, () => FollowAsync(turn, reply));
        return (echo.Id.ToString(), turn);
    }

    /// <summary>
    /// Gives the agent a message to take into the work it does, which its answer to that work then covers. False when it was
    /// done just then, and the message is a prompt like any other.
    /// </summary>
    private async Task<bool> SteerAsync(Turn turn, UserMessageEvent message, JsonArray prompt, CancellationToken ct)
    {
        var isTaken = false;
        await RequestAsync("_session/steering", new()
        {
            ["sessionId"] = SessionId, ["prompt"] = prompt.DeepClone(),
            ["_meta"] = new JsonObject { ["steering"] = new JsonObject { ["idleBehavior"] = "promptRequired" } }
        }, ct, answer =>
        {
            lock (_gate)
            {
                if (isTaken = (string?)answer["outcome"] == "injected")
                {
                    turn.Unanswered--;
                    turn.Story.TakeIn(message);
                    return;
                }
                turn.Story.Continue();
                Emit(message);
            }
        }).ConfigureAwait(false);
        if (isTaken)
            lock (_gate)
                LetGo(turn);
        return isTaken;
    }

    /// <summary>
    /// The turn in which the agent hears something the user didn't say: the one it is in, or else one of its own. Null when
    /// it can't hear. Taken under the gate, and held open until the agent was told.
    /// </summary>
    private Turn? TakeTurnToTell()
    {
        RestIfOutdated();
        if (!IsConnected)
            return null;
        var turn = _turn;
        if (turn is null)
        {
            turn = Begin();
            turn.Story.Start();
        }
        else if (turn is { Unanswered: 0, Outcome: not null })
            turn.Story.Continue();
        turn.Open++;
        turn.Unanswered++;
        return turn;
    }

    private Task TellAsync(Turn turn, string text) => HoldOpenAsync(turn, async () =>
    {
        await PrepareAsync(turn.Stopping).ConfigureAwait(false);
        await FollowAsync(turn, await PromptAsync(turn, new JsonArray(Text(text)), turn.Stopping).ConfigureAwait(false)).ConfigureAwait(false);
    });

    private async Task<JsonArray> DescribeAsync(MessageOptions message, CancellationToken ct)
    {
        var prompt = new JsonArray();
        if (_unsentInstructions is { Length: > 0 } instructions)
            prompt.Add((JsonNode)Text(instructions + "\n\n"));
        prompt.Add((JsonNode)Text(message.Prompt));
        foreach (var attachment in message.Attachments ?? [])
            switch (attachment)
            {
                case AttachmentFile file:
                    // A link only tells the agent where the file is. Its model sees a picture that comes with the message.
                    if (Capabilities.SupportsImages && await ReadPictureAsync(file.Path, ct).ConfigureAwait(false) is { } picture)
                        prompt.Add((JsonNode)picture);
                    prompt.Add((JsonNode)new JsonObject
                    {
                        ["type"] = "resource_link", ["uri"] = new Uri(Path.GetFullPath(file.Path)).AbsoluteUri,
                        ["name"] = file.DisplayName ?? Path.GetFileName(file.Path)
                    });
                    break;
                case AttachmentBlob { Data: { } data } blob when Capabilities.SupportsImages && blob.MimeType.StartsWith("image/", StringComparison.Ordinal):
                    prompt.Add((JsonNode)Image(data, blob.MimeType));
                    break;
                default:
                    throw new NotSupportedException(Loc.Get("AgentRuntime_Incompatible"));
            }
        return prompt;
    }

    /// <summary>A picture file as the agent's model takes it, or null for any other file.</summary>
    private static async Task<JsonObject?> ReadPictureAsync(string path, CancellationToken ct)
    {
        const int limit = 20 << 20;
        try
        {
            await using var file = File.OpenRead(path);
            if (file.Length > limit)
                return null;
            // Agents refuse the whole message over a picture that isn't what it is said to be, so its name doesn't decide.
            var start = new byte[12];
            await file.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            var type = start.AsSpan() switch
            {
                [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => "image/png",
                [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
                [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P'] => "image/webp",
                _ => null
            };
            if (type is null)
                return null;
            var bytes = new byte[file.Length];
            file.Position = 0;
            await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            return Image(Convert.ToBase64String(bytes), type);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };
    private static JsonObject Image(string data, string mimeType) => new() { ["type"] = "image", ["data"] = data, ["mimeType"] = mimeType };

    private async Task<Task<JsonNode>> PromptAsync(Turn turn, JsonArray prompt, CancellationToken ct)
    {
        // An agent that can't be steered gets one prompt at a time.
        if (!Capabilities.CanSteer)
            await turn.Floor.WaitAsync(ct).ConfigureAwait(false);
        _hasConversation = true;
        return await _connection!.SendAsync("session/prompt", new() { ["sessionId"] = SessionId, ["prompt"] = prompt }, ct,
            answer => OnAnswered(turn, answer)).ConfigureAwait(false);
    }

    // The agent's next words can come right behind its answer, so this runs before they do.
    private void OnAnswered(Turn turn, JsonNode answer)
    {
        lock (_gate)
        {
            if (turn.Stopping.IsCancellationRequested)
                return;
            turn.Unanswered--;
            _unsentInstructions = null;
            turn.Outcome = (string?)answer["stopReason"];
            if (answer["usage"] is { } usage)
            {
                long Tokens(string kind) => (long?)usage[kind] ?? 0;
                Emit(new AssistantUsageEvent
                {
                    Data = new()
                    {
                        Model = _model?.Current ?? "", OutputTokens = Tokens("outputTokens"), CacheReadTokens = Tokens("cachedReadTokens"),
                        InputTokens = Tokens("inputTokens") + Tokens("cachedReadTokens") + Tokens("cachedWriteTokens")
                    }
                });
            }
            else if (answer["_meta"] is JsonObject meta && _owner.ReadUsageMetadata?.Invoke(meta, _model?.Current ?? "") is { } reported)
                Emit(new AssistantUsageEvent { Data = reported });
            // A steered agent answers the earlier prompt at once, and goes on with the newer message.
            if (turn.Steers.TryDequeue(out var steer))
                turn.Story.TakeIn(steer);
            else
                NoteRefusals(turn);
            turn.Refusals.Clear();
        }
    }

    // Some agents just end their turn when they are refused something. Copilot's hears why, and goes on without it.
    private static void NoteRefusals(Turn turn)
    {
        if (turn.Refusals.Count > 0 && turn.Story.IsSilent && turn.Outcome == "end_turn")
            turn.Unheard = string.Join('\n', turn.Refusals);
    }

    private async Task FollowAsync(Turn turn, Task<JsonNode> reply)
    {
        try
        {
            await reply.WaitAsync(turn.Stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (turn.Stopping.IsCancellationRequested)
        {
            await CancelAsync(reply, commands: !turn.StopsAlone).ConfigureAwait(false);
            return;
        }

        if (!Capabilities.CanSteer)
            turn.Floor.Release();
        await ExplainRefusalAsync(turn).ConfigureAwait(false);
    }

    private async Task ExplainRefusalAsync(Turn turn)
    {
        string? refused;
        lock (_gate)
        {
            (refused, turn.Unheard) = (turn.Unheard, null);
            if (refused is not null)
                turn.Unanswered++;
        }
        if (refused is not null)
            await FollowAsync(turn, await PromptAsync(turn, new JsonArray(Text($"[Lumi] This wasn't allowed, so it didn't run:\n{refused}\n"
                + "Don't try the same thing another way. Go on without it, or tell the user what you need.")), turn.Stopping).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>Stops the agent, and with it the commands it left running.</summary>
    /// <param name="reply">The prompt it is working on, whose answer acknowledges the stop.</param>
    /// <param name="unasked">Or the work it started by itself, whose calls end instead.</param>
    /// <param name="commands">False leaves the commands running, if the agent's own stop does.</param>
    private async Task CancelAsync(Task? reply = null, AcpTurn? unasked = null, bool commands = true)
    {
        async Task AcknowledgedAsync()
        {
            if (reply is not null)
                await reply.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            while (StillRuns())
                await Task.Delay(50).ConfigureAwait(false);
        }

        bool StillRuns()
        {
            lock (_gate)
                return _connection!.IsOpen && (commands && _commands.Count > 0 || unasked?.IsRunning == true);
        }

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _connection!.NotifyAsync("session/cancel", new() { ["sessionId"] = SessionId }, limit.Token).ConfigureAwait(false);
            string[] running;
            lock (_gate)
                running = commands && _tellsOfTasks ? [.. _commands.Keys] : [];
            // Its cancel only ends the turn.
            foreach (var command in running)
                await RequestAsync("_session/async_task/stop", new() { ["sessionId"] = SessionId, ["asyncTaskId"] = command }, limit.Token).ConfigureAwait(false);
            await AcknowledgedAsync().WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // It could still be working, so stopping it means ending it. The next message starts it again.
            Trace.TraceWarning("[ACP] The agent didn't acknowledge a stop: {0}", ex.Message);
            lock (_gate)
            {
                if (_commands.Count > 0)
                {
                    _commands.Clear();
                    TellIfIdle();
                }
                Rest();
            }
            await _connection!.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ── Work without a message ──────────────────────────

    /// <summary>
    /// A turn nobody asked for, such as the one that follows when a command the agent left running ends. Trailing words
    /// of work that was stopped or failed are not one.
    /// </summary>
    private Turn? Wake(string? autonomousId = null)
    {
        if (_stopped || _isResting || !IsConnected)
            return null;
        var turn = _turn;
        if (turn is null)
        {
            turn = Begin();
            turn.Story.Start();
        }
        // An autonomous turn can be announced before the preceding prompt's continuation lets go.
        if (autonomousId is not null)
            (turn.Autonomous ??= []).Add(autonomousId);
        if (!turn.Watching)
        {
            turn.Watching = true;
            turn.Open++;
            _ = HoldOpenAsync(turn, () => WatchAsync(turn));
        }
        return turn;
    }

    private async Task WatchAsync(Turn turn)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_owner.Quiet / 4, turn.Stopping).ConfigureAwait(false);
                if (!_connection!.IsOpen)
                    throw new EndOfStreamException();
                lock (_gate)
                {
                    // A message sent meanwhile is answered when all of the work is done.
                    if (turn.Autonomous is { Count: > 0 } || (turn.Outcome is null
                            ? _tellsOfTasks || !turn.Story.IsOver(_owner.Quiet, turn.Refusals.Count > 0)
                            : turn.Unanswered > 0))
                        continue;
                    turn.Watching = false;
                    turn.Outcome ??= "end_turn";
                    NoteRefusals(turn);
                    turn.Refusals.Clear();
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            await CancelAsync(unasked: turn.Story, commands: !turn.StopsAlone).ConfigureAwait(false);
            return;
        }
        await ExplainRefusalAsync(turn).ConfigureAwait(false);
    }

    /// <summary>Takes in what is said of a command that went on after its turn, whose output comes when it ends.</summary>
    private bool HearCommand(JsonNode update)
    {
        if ((string?)update["toolCallId"] is not { } id || !_commands.TryGetValue(id, out var command))
            return false;
        if ((string?)update["status"] is "completed" or "failed")
        {
            _commands.Remove(id);
            if (AcpTurn.Output(update.AsObject(), isCommand: true) is { Length: > 0 } output)
                Emit(new ToolExecutionProgressEvent { Data = new() { ToolCallId = command.Id, ProgressMessage = output } });
            // The agent is told as well, and goes to work on it once it has thought about it.
            if (_turn is null && Wake() is null)
                TellIfIdle();
        }
        return true;
    }

    /// <summary>Takes in what an agent says of work that goes on by itself: a command in the background, or a turn nobody asked for.</summary>
    private void HearTask(JsonNode update)
    {
        var id = (string?)update["asyncTaskId"] ?? "";
        var isOver = (string?)update["state"] is "completed" or "failed" or "stopped";
        if (id.StartsWith("autonomous-turn-", StringComparison.Ordinal))
        {
            if (!isOver)
                Wake(id);
            else if (_turn is { } turn)
            {
                turn.Autonomous?.Remove(id);
                if (turn.Unanswered == 0)
                    turn.Outcome ??= "end_turn";
            }
        }
        else if (!isOver)
        {
            // Its call is over once it runs.
            if ((string?)update["toolCallId"] is { } call && _turn?.Story.CommandOf(call) is { } command)
                _commands[id] = command;
        }
        else if (_commands.Remove(id, out var ended))
        {
            if ((string?)update["summary"] is { Length: > 0 } summary)
                Emit(new ToolExecutionProgressEvent { Data = new() { ToolCallId = ended.Id, ProgressMessage = summary } });
            TellIfIdle(afterTask: true);
        }
    }

    public IReadOnlyCollection<string> KeptCommandIds => [.. Commands().Select(static command => command.Id)];

    public Task<IList<TaskInfo>> ListTasksAsync(CancellationToken ct = default) => Task.FromResult<IList<TaskInfo>>([.. Commands(), .. Subagents()]);

    // Agents tell nothing of a command until it ends.
    public Task<TaskProgress?> GetTaskProgressAsync(string id) => Task.FromResult<TaskProgress?>(null);

    // The commands run in the agent's process and end with it.
    private TaskInfoShell[] Commands()
    {
        lock (_gate)
            return IsConnected ? [.. _commands.Values] : [];
    }

    // ── Turn ends ───────────────────────────────────────

    /// <summary>Does one piece of a turn's work.</summary>
    private async Task HoldOpenAsync(Turn turn, Func<Task> work)
    {
        turn.IsUnderWay = true;
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (!turn.Stopping.IsCancellationRequested)
        {
            turn.Error = ex;
            turn.Stop();
        }
        catch (Exception)
        {
            // It was stopped.
        }

        lock (_gate)
            LetGo(turn);
    }

    /// <summary>One piece of a turn's work is over, and the turn ends with the last of them. Called under the gate.</summary>
    private void LetGo(Turn turn)
    {
        if (--turn.Open > 0)
            return;
        _turn = null;
        if (turn.IsUnderWay)
            TellEnd(turn);
        RestIfOutdated();
        turn.Ended.TrySetResult();
    }

    private void TellEnd(Turn turn)
    {
        _stopped = turn.Error is null && (_stopped || turn.Stopping.IsCancellationRequested || turn.Outcome == "cancelled");
        if (!_stopped && _connection!.IsOpen)
            foreach (var (call, command) in turn.Story.LeaveRunning())
                _commands[call] = command;
        if (_stopped)
            turn.Story.Stop();
        else if (turn is { Error: null, Outcome: "end_turn" })
            turn.Story.Finish();
        else
        {
            // What its sub-agents find is for an answer that won't come.
            StopSubagents();
            // What the agent makes of its failure is unknown. A new process resumes the session from what it saved,
            // but isn't worth ending a command for.
            _unusable |= turn.Error is not null && _commands.Count == 0;
            turn.Story.Fail(turn.Error is { } error ? Explain(error).Message : Loc.Get("Acp_TurnEnded", turn.Outcome ?? "?"), cut: turn.Error is null);
        }
        TellIfIdle();
    }

    /// <summary>Only the assistant is ready while a command or a sub-agent is still at work. Called under the gate.</summary>
    private void TellIfIdle(bool afterTask = false)
    {
        if (_turn is not null || _subagents.Count > 0 || _commands.Count > 0)
            return;
        if (afterTask && !_stopped)
        {
            _ = WaitForFollowUpAsync(_turnNumber);
            return;
        }
        Emit(new SessionIdleEvent { Data = new() { Aborted = _stopped ? true : null } });
    }

    // The agent announces an autonomous turn just after the task's end, if it has something to say.
    // A turn that started meanwhile owns the next idle, even if it has already finished.
    private async Task WaitForFollowUpAsync(int turnNumber)
    {
        await Task.Delay(_owner.Quiet).ConfigureAwait(false);
        lock (_gate)
            if (turnNumber == _turnNumber)
                TellIfIdle();
    }

    /// <summary>Stops the reply alone.</summary>
    public async Task<bool> InterruptMainTurnAsync()
    {
        Turn? turn;
        lock (_gate)
            turn = _turn;
        if (turn is null)
            return false;
        turn.StopsAlone = true;
        turn.Stop();
        await turn.Ended.Task.ConfigureAwait(false);
        return true;
    }

    public async Task AbortAsync(CancellationToken cancellationToken = default)
    {
        Turn? turn;
        bool prompted;
        lock (_gate)
        {
            (turn, prompted) = (_turn, _turn is { Unanswered: > 0 });
            _stopped = true;
            StopSubagents();
        }
        if (turn is not null)
        {
            turn.Stop();
            await turn.Ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        // Without a prompt to stop, the commands the agent started haven't heard of it yet.
        if (IsConnected && !_isResting && (turn is not null && !prompted || KeptCommandIds.Count > 0))
            await CancelAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
