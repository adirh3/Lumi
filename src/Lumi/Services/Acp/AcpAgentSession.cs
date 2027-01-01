using System.Text.Json.Nodes;
using Lumi.Localization;
using Lumi.Models;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;

namespace Lumi.Services.Acp;

/// <summary>
/// A chat's session with an ACP agent, behind the contract Copilot's session has: a send returns once the agent has
/// it, everything after that is an event, and what Copilot's runtime does with the session's configuration
/// (instructions, tools, skills, connectors, sub-agents, approvals) is done here for the agent.
/// </summary>
internal sealed partial class AcpAgentSession : IAgentSession
{
    private sealed record Selection(string Id, string? Current, Dictionary<string, string> Choices);

    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(45);

    private readonly AcpAgentService _owner;
    private readonly AcpLaunch? _helper;
    private readonly SessionOptionsBase _options;
    private readonly AcpApprovals _approvals;
    private readonly AcpSkills _skills;
    private readonly AcpConnectors _connectors;
    private readonly HashSet<string> _modes = [];
    private HashSet<string> _ownTools = [];
    // Commands that go on by themselves, by the agent's own ids for their calls or for them.
    private readonly Dictionary<string, TaskInfoShell> _commands = [];
    // Keeps events in order and the turn whole: they come from the agent, from Lumi's tools and from approvals.
    private readonly Lock _gate;
    private readonly Dictionary<string, Question> _questions;
    private readonly SemaphoreSlim _starting = new(1, 1);
    private event Action<SessionEvent>? Raised;
    private AcpConnection? _connection;
    private AcpToolServer? _tools;
    private JsonArray _servers = [];
    private string _instructions = "";
    private Turn? _turn;
    private int _turnNumber;
    private Selection? _model;
    private Selection? _thoughtLevel;
    // The agent may not have the model and effort above any more, so the next message sets both.
    private volatile bool _unsureOfModel;
    private string? _mode;
    private string? _unsentInstructions;
    // Something was said in it. An agent may not keep a session before that, so until then there is none to go on with.
    private bool _hasConversation;
    // The agent takes a message into its work through a request made for that. To another, a prompt during a prompt does it.
    private bool _steersByRequest;
    // The agent says when a command in the background ends, and when it starts and ends work by itself.
    private bool _tellsOfTasks;
    private bool _reviews;
    private bool _asksAboutEverything;
    private bool _stopped;
    private volatile bool _unusable;
    // The agent's process is over, but not the conversation. The next work starts it again.
    private volatile bool _isResting;

    /// <param name="lead">The session a sub-agent works for. The two share the chat's approvals and connectors.</param>
    public AcpAgentSession(AcpAgentService owner, SessionOptionsBase options, AcpAgentSession? lead = null, AcpLaunch? helper = null)
    {
        _owner = owner;
        _helper = helper;
        _options = options;
        _lead = lead;
        _gate = lead?._gate ?? new();
        _approvals = lead?._approvals ?? new(options.Policy?.ManagedSettings, options.WorkingDirectory);
        _questions = lead?._questions ?? [];
        _connectors = lead?._connectors ?? new(owner.ConnectorHost, options.Mcp, options.WorkingDirectory, OnConnectorEvent);
        _skills = new(options);
        _reviews = lead?._reviews ?? CanReview(options.Permissions.Mode);
        Capabilities = owner.Capabilities;
    }

    public IAgentService Service => _owner;
    public string SessionId { get; private set; } = "";
    public bool IsConnected => !_unusable && (_isResting || _connection is { IsOpen: true });
    public AgentCapabilities Capabilities { get; private set; }
    public AgentModelOptions? ModelOptions { get; private set; }

    public Task ValidateAsync(CancellationToken ct) => IsConnected ? Task.CompletedTask : Task.FromException(Closed());

    public async Task ApplyTurnOptionsAsync(CancellationToken ct)
    {
        await ValidateAsync(ct).ConfigureAwait(false);
        await TakeInConnectorsAsync(ct).ConfigureAwait(false);
        await PrepareAsync(ct).ConfigureAwait(false);
    }

    // ACP keeps no receipt of what an agent took, so a lost send can't be reconciled.
    public Task<int?> GetExpectedUserMessageCountAsync(int fallback, bool verifyWithLiveEvents, CancellationToken ct) =>
        Task.FromResult<int?>(null);

    public async ValueTask DisposeAsync()
    {
        Raised = null;
        _unusable = true;
        Turn? turn;
        lock (_gate)
        {
            turn = _turn;
            StopSubagents();
        }
        turn?.Stop();
        _tools?.Dispose();
        // Release the connectors and the agent in parallel.
        var connectors = _lead is null ? _connectors.DisposeAsync().AsTask() : Task.CompletedTask;
        if (_connection is { } connection)
            await connection.DisposeAsync().ConfigureAwait(false);
        await connectors.ConfigureAwait(false);
    }

    // ── Opening ─────────────────────────────────────────

    public async Task OpenAsync(string? id, CancellationToken ct)
    {
        _hasConversation = id is not null;
        List<AIFunction> tools = [.. (_options.Tools?.Definitions ?? []).OfType<AIFunction>()];
        if (_options.Skills?.Enabled == true)
        {
            await _skills.LoadAsync(ct).ConfigureAwait(false);
            tools.Add(_skills.CreateTool(OnSkillLoaded));
        }
        if (_lead is null && _helper is null)
            tools.Add(CreateTaskTool());
        _ownTools = [.. tools.Select(static tool => tool.Name)];
        if (_helper is null || tools.Count > 0)
        {
            _tools = new([AcpToolServer.ForTools(tools, CallToolAsync), .. _connectors.Names.Select(Lend)]);
            _servers = _tools.Start();
        }
        _instructions = _helper is not null ? _options.SystemMessage!.Content!
            : await AcpSetup.InstructionsAsync(_options, _skills, _owner, canDelegate: _lead is null, ct).ConfigureAwait(false);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(StartLimit);
        // The agent is told of the connectors' tools once its process is up, so both start now.
        var connectors = _connectors.Names.Count == 0 ? Task.CompletedTask : _connectors.OpenAsync(limit.Token);
        try
        {
            await StartAsync(id, limit.Token).ConfigureAwait(false);
            await SetModelAsync(_options.Model, new() { ReasoningEffort = _options.Inference?.ReasoningEffort }, limit.Token).ConfigureAwait(false);
            await connectors.ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.Get("Discover_TimedOut"), ex);
        }
    }

    private async Task StartAsync(string? id, CancellationToken ct)
    {
        _asksAboutEverything = ShouldAskAboutEverything;
        var launch = _helper ?? _owner.PrepareLaunch?.Invoke(_options, _asksAboutEverything);
        _connection = new(_owner.Start(_options.WorkingDirectory, _asksAboutEverything, launch?.Arguments), OnNotified, OnRequestedAsync, OnExited);
        var agent = await RequestAsync("initialize", new()
        {
            ["protocolVersion"] = 1, ["clientCapabilities"] = _owner.ClientCapabilities(),
            ["clientInfo"] = new JsonObject { ["name"] = "lumi", ["version"] = "1" }
        }, ct).ConfigureAwait(false);
        var supports = agent["agentCapabilities"];
        // Lumi's tools reach the agent over HTTP MCP. It wouldn't be Lumi without them, so don't quietly go on.
        if ((int?)agent["protocolVersion"] != 1 || (bool?)supports?["mcpCapabilities"]?["http"] != true)
            throw new InvalidDataException(Loc.Get("AgentRuntime_Incompatible"));
        var resumes = supports["sessionCapabilities"]?["resume"] is JsonObject;
        var loads = (bool?)supports["loadSession"] == true;
        _steersByRequest = (bool?)agent["_meta"]?["steering"]?["supported"] == true;
        _tellsOfTasks = (agent["_meta"]?["jetbrains"]?["air"]?["capabilities"] as JsonArray)?.Any(static name => (string?)name == "asyncTasks") == true;
        Capabilities = _owner.Capabilities with
        {
            CanSteer = _owner.Capabilities.CanSteer || _steersByRequest,
            CanResume = resumes || loads, HasBackgroundTasks = true,
            SupportsImages = (bool?)supports["promptCapabilities"]?["image"] == true
        };
        if (id is not null && !Capabilities.CanResume)
            throw new AcpResumeUnsupportedException();

        var setup = new JsonObject { ["cwd"] = _options.WorkingDirectory, ["mcpServers"] = await LendAsync(ct).ConfigureAwait(false) };
        if (id is not null)
            setup["sessionId"] = id;
        var systemPrompt = supports["sessionCapabilities"]?["systemPrompt"];
        var takesInstructions = systemPrompt is JsonObject;
        if (takesInstructions)
            setup["systemPrompt"] = new JsonObject
            {
                ["mode"] = _helper is not null && systemPrompt?["mode"]?["override"] is JsonObject ? "override" : "append",
                ["content"] = new JsonArray(Text(_instructions))
            };
        var meta = launch?.Metadata ?? _owner.DescribeSession?.Invoke(supports, _instructions, _asksAboutEverything);
        if (meta is not null)
            setup["_meta"] = meta;
        // Unlike DescribeSession, launch metadata only sets restrictions, not instructions.
        if (!takesInstructions && (meta is null || launch?.Metadata is not null) && !_isResting)
            _unsentInstructions = _instructions; // One that rested has them in its conversation.

        // An agent can report usage before it answers, even before we know a new session's id.
        lock (_gate)
            _openingUsage = [];
        JsonNode opened;
        try
        {
            opened = await RequestAsync(id is null ? "session/new" : resumes ? "session/resume" : "session/load", setup, ct).ConfigureAwait(false);
        }
        catch (AcpException) when (id is not null && resumes && loads)
        {
            // Loading can read a session that resuming can't, and it tells when there is none.
            lock (_gate)
                _openingUsage.Clear();
            opened = await RequestAsync("session/load", setup.DeepClone().AsObject(), ct).ConfigureAwait(false);
        }
        lock (_gate)
        {
            SessionId = id ?? (string?)opened["sessionId"] ?? throw new InvalidDataException(Loc.Get("AgentRuntime_Incompatible"));
            if (!_isResting)
                PublishOpeningUsage();
        }
        ReadConfiguration(opened, answered: true);
        _mode = (string?)opened["modes"]?["currentModeId"];
        foreach (var mode in opened["modes"]?["availableModes"] as JsonArray ?? [])
            if ((string?)mode?["id"] is { } known)
                _modes.Add(known);
        if (_helper is null)
            _owner.LacksReviewer = _owner.ReviewMode is { } review && !_modes.Contains(review);
        else if (!Asks)
            throw new NotSupportedException(Loc.Get("AgentRuntime_Incompatible"));

        // An agent may start in a mode that acts without asking. In a chat, that is Lumi's to decide.
        await SetModeAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the agent's process, which has nothing left to do. The next work starts it again, as the chat wants it by then, and
    /// goes on with the same conversation. For an agent that can't, the chat opens another session. Called under the gate.
    /// </summary>
    private void Rest()
    {
        _isResting = !_hasConversation || Capabilities.CanResume;
        // Before the first prompt the next process starts a new session, even if it reuses the id.
        if (!_hasConversation && _usage is not null)
        {
            _usage = null;
            Emit(new SessionContextClearedEvent { Data = new() { MessagesCleared = 0 } });
        }
        _ = _connection!.DisposeAsync().AsTask();
    }

    /// <summary>Gets the agent ready for work: its process runs, in the mode the chat has, which the agent can have left.</summary>
    private async Task PrepareAsync(CancellationToken ct)
    {
        await EnsureStartedAsync(ct).ConfigureAwait(false);
        await SetModeAsync(ct).ConfigureAwait(false);
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        if (!_isResting)
            return;
        await _starting.WaitAsync(ct).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(StartLimit);
        try
        {
            var (model, effort) = (_model?.Current, _thoughtLevel?.Current);
            while (_isResting)
            {
                // A conversation is open in one process at a time.
                await _connection!.DisposeAsync().ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(_unusable, this);
                await StartAsync(_hasConversation ? SessionId : null, limit.Token).ConfigureAwait(false);
                await ChooseModelAsync(model, new() { ReasoningEffort = effort }, limit.Token).ConfigureAwait(false);
                // The user can pick other approvals while it starts.
                lock (_gate)
                {
                    _isResting = _asksAboutEverything != ShouldAskAboutEverything;
                    if (!_isResting)
                        PublishOpeningUsage();
                }
            }
            await SetModeAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The chat opens the session again, which can also replace one that is gone, and says what is wrong.
            _unusable = true;
            throw Closed(ex);
        }
        finally
        {
            // It was stopped, failed, or was closed meanwhile.
            if (_isResting || _unusable)
                await _connection!.DisposeAsync().ConfigureAwait(false);
            _starting.Release();
        }
    }

    private async Task<JsonNode> RequestAsync(string method, JsonObject parameters, CancellationToken ct, Action<JsonNode>? answered = null)
    {
        try
        {
            return await _connection!.RequestAsync(method, parameters, ct, answered).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Explain(ex);
        }
    }

    private Exception Explain(Exception error) => error switch
    {
        AcpException { Code: AcpException.SignInRequired } => new InvalidOperationException(Loc.Get("AgentRuntime_SignIn", _owner.Name), error),
        IOException => Closed(error),
        _ => error
    };

    private AcpClosedException Closed(Exception? cause = null) => new(Loc.Get("AgentRuntime_Stopped", _owner.Name), cause);

    // ── Model and mode ──────────────────────────────────

    /// <param name="answered">It answers what Lumi asked, rather than coming by itself.</param>
    private void ReadConfiguration(JsonNode source, bool answered)
    {
        if (source["configOptions"] is not JsonArray config)
            return;
        var (model, thoughtLevel) = (ReadSelection(config, "model"), ReadSelection(config, "thought_level"));
        // Agents also repeat each change, and a repeat can come behind the answer to a newer one. Between turns only Lumi
        // makes changes, so there its last answer stands. In a turn this can be the agent's own change instead.
        var differs = model?.Current != _model?.Current || thoughtLevel?.Current != _thoughtLevel?.Current;
        _unsureOfModel = !answered && (differs || _unsureOfModel);
        if (differs && !answered && _turn is null)
            return;
        (_model, _thoughtLevel) = (model, thoughtLevel);
        ModelOptions = new(_model?.Current, _model?.Choices,
            new AgentEfforts(_thoughtLevel?.Current, _thoughtLevel is null ? [] : [.. _thoughtLevel.Choices.Keys]));
    }

    private static Selection? ReadSelection(JsonArray config, string category)
    {
        var option = config.FirstOrDefault(item => ((string?)item?["category"] ?? (string?)item?["id"]) == category);
        if ((string?)option?["id"] is not { Length: > 0 } id || option["options"] is not JsonArray choices)
            return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in choices.SelectMany(static choice => choice?["options"] as IEnumerable<JsonNode?> ?? [choice]))
            if ((string?)entry?["value"] is { Length: > 0 } value)
                values[value] = (string?)entry["name"] ?? value;
        return new(id, (string?)option["currentValue"], values);
    }

    public async Task SetModelAsync(string? model, SetModelOptions options, CancellationToken cancellationToken = default)
    {
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        await ChooseModelAsync(model, options, cancellationToken).ConfigureAwait(false);
    }

    private async Task ChooseModelAsync(string? model, SetModelOptions options, CancellationToken cancellationToken)
    {
        if (model is not null && (_unsureOfModel || model != _model?.Current))
        {
            await SetOptionAsync(_model, model, cancellationToken).ConfigureAwait(false);
            if (model != _model?.Current)
                throw new InvalidOperationException(Loc.Get("ModelSwitch_CannotUse", model));
        }

        // A model switch returns the complete, possibly different set of thought levels.
        if (options.ReasoningEffort is { } effort && (_unsureOfModel || effort != _thoughtLevel?.Current))
        {
            await SetOptionAsync(_thoughtLevel, effort, cancellationToken).ConfigureAwait(false);
            if (effort != _thoughtLevel?.Current || model is not null && model != _model?.Current)
                throw new InvalidOperationException(Loc.Get("ModelSwitch_CannotUse", effort));
        }
    }

    private async Task SetOptionAsync(Selection? option, string value, CancellationToken ct)
    {
        if (option is null || !option.Choices.ContainsKey(value))
            throw new InvalidOperationException(Loc.Get("ModelSwitch_CannotUse", value));
        await RequestAsync("session/set_config_option", new()
        {
            ["sessionId"] = SessionId, ["configId"] = option.Id, ["value"] = value
        }, ct, answer => ReadConfiguration(answer, answered: true)).ConfigureAwait(false);
    }

    private async Task SetModeAsync(CancellationToken ct)
    {
        // Without its reviewer it asks. Left alone it would stay in the mode it starts in, which can be one that asks nothing.
        var mode = _reviews && _owner.ReviewMode is { } review && _modes.Contains(review) ? review : _owner.AskMode;
        if (mode is null || mode == _mode || !_modes.Contains(mode))
            return;
        await RequestAsync("session/set_mode", new() { ["sessionId"] = SessionId, ["modeId"] = mode }, ct).ConfigureAwait(false);
        _mode = mode;
    }
}
