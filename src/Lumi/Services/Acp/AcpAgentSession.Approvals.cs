using System.Text.Json.Nodes;
using Lumi.Localization;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Services.Acp;

internal sealed partial class AcpAgentSession
{
    private sealed record Question(PermissionPromptRequest Prompt, string? ToolCallId, TaskCompletionSource<PermissionDecision> Answer);

    private bool Asks => _owner.AskMode is { } mode && _modes.Contains(mode);

    private bool CanReview(PermissionMode? mode) => mode == PermissionMode.Assisted && _owner is { ReviewMode: not null, LacksReviewer: false };

    private bool ShouldAskAboutEverything => _owner.AskAboutEverything is not null && !_reviews;

    private void OnExited()
    {
        lock (_gate)
            RestIfOutdated();
    }

    /// <summary>
    /// The process rests as soon as the agent isn't at work once it can't go on as it is: it ended by itself, or the chat's
    /// approvals need the other way of asking, which can be fixed when it starts.
    /// </summary>
    private void RestIfOutdated()
    {
        if (_helper is not null || _turn is not null || _isResting || _unusable)
            return;
        var hasExited = _connection is { IsOpen: false };
        // The commands it left running end with it, and asking less isn't worth that.
        if (!hasExited && (_asksAboutEverything == ShouldAskAboutEverything || _asksAboutEverything && _commands.Count > 0))
            return;
        var commands = _commands.Values.ToArray();
        _commands.Clear();
        foreach (var command in commands)
            Emit(new ToolExecutionProgressEvent
            {
                Data = new() { ToolCallId = command.Id, ProgressMessage = Loc.Get(hasExited ? "AgentRuntime_Stopped" : "AgentRuntime_EndedForApprovals", _owner.Name) }
            });
        if (commands.Length > 0)
            TellIfIdle();
        Rest();
    }

    /// <summary>The agent's session and those of its sub-agents, which all follow the chat's approvals.</summary>
    private AcpAgentSession[] Sessions()
    {
        lock (_gate)
            return [this, .. _subagents.Values.Where(static subagent => subagent.Info.Status == Microsoft.Copilot.Rpc.TaskStatus.Running)
                .Select(static subagent => subagent.Session)];
    }

    public Task RequirePermissionsAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<PermissionsSetModeResult> SetPermissionModeAsync(PermissionMode mode, CancellationToken ct)
    {
        // Full access asks nothing of the agent: Lumi approves what it still asks about. The other modes need it to ask.
        _reviews = Asks && CanReview(mode);
        foreach (var subagent in Sessions())
            subagent._reviews = _reviews;
        return Task.FromResult(new PermissionsSetModeResult
        {
            Success = Asks || mode == PermissionMode.AllowAll,
            Mode = !Asks ? PermissionMode.AllowAll : mode == PermissionMode.Assisted && !_reviews ? PermissionMode.Manual : mode
        });
    }

    public Task ResetApprovalsAsync(CancellationToken ct)
    {
        lock (_gate)
            _approvals.ForgetSession();
        return Task.CompletedTask;
    }

    public bool TryUpdateAskLayer(ManagedSettings? layer)
    {
        lock (_gate)
            _approvals.SetAskLayer(layer);
        return true;
    }

    public async Task ConfigurePermissionsAsync(bool fullAccess, bool allowReads, PermissionRulesSet rules, CancellationToken ct)
    {
        lock (_gate)
        {
            _approvals.SetRules(rules, allowReads);
            RestIfOutdated();
        }
        if (_approvals.Restricts && !Asks)
            throw new InvalidOperationException(Loc.Get("Approval_PolicyNotApplied"));
        // One that rests, or that the chat has to open again, starts with the approvals the chat has then.
        var running = Sessions().Where(static session => session is { IsConnected: true, _isResting: false }).ToArray();
        if (_approvals.RestrictsFiles(includeWrites: _owner.AskAboutEverything is not null)
            && (_owner.AskAboutEverything is null || running.Any(static session => !session._asksAboutEverything)))
            throw new NotSupportedException(Loc.Get(
                _owner.AskAboutEverything is null ? "AgentRuntime_ReadRules" : "AgentRuntime_EndedForApprovals", _owner.Name));
        foreach (var session in running)
            try
            {
                await session.SetModeAsync(ct).ConfigureAwait(false);
            }
            catch (AcpClosedException)
            {
                // Its work ended meanwhile, and the process with it.
            }
    }

    public Task<PendingPermissionRequestList> PendingPermissionsAsync(CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(new PendingPermissionRequestList
            {
                Items = [.. _questions.Select(static question => new PendingPermissionRequest { RequestId = question.Key, Request = question.Value.Prompt })]
            });
    }

    private static bool Allows(PermissionDecision decision) => decision is PermissionDecisionApproveOnce or PermissionDecisionApproveForSession;

    private async Task<JsonNode?> OnRequestedAsync(string method, JsonNode? args)
    {
        if (method != "session/request_permission" || args?["toolCall"] is not { } reported)
            return null;
        Turn? turn;
        (string Id, AcpToolCall? Call) known = ("", null);
        lock (_gate)
        {
            turn = (string?)args["sessionId"] == SessionId ? _turn ?? Wake() : null;
            if (turn is not null)
                known = turn.Story.Report(reported, settled: true);
        }

        string? option = null;
        if (turn is not null && known.Call is { } call)
        {
            try
            {
                // For tools served by Lumi, decide once, on the arguments that actually reach the bridge.
                var hosted = call.Server == AcpToolServer.Name
                    || call.Server is { } server && LentTool(server, call.ServerTool!) is not null;
                var decision = hosted ? PermissionDecision.ApproveOnce()
                    : await DecideAsync(turn, known.Id, call).ConfigureAwait(false);
                var answer = Allows(decision) ? "allow_once" : "reject_once";
                if (!Allows(decision))
                    lock (_gate)
                    {
                        turn.Refusals.Add($"- {call.Title ?? call.Name}: {Reason(decision)}");
                        turn.Story.Refuse(known.Id, Reason(decision));
                    }
                option = (string?)(args["options"] as JsonArray)?.FirstOrDefault(choice => (string?)choice?["kind"] == answer)?["optionId"];
            }
            catch (OperationCanceledException)
            {
                // The turn was stopped before anyone answered.
            }
        }
        return new JsonObject
        {
            ["outcome"] = option is null ? new JsonObject { ["outcome"] = "cancelled" }
                : new JsonObject { ["outcome"] = "selected", ["optionId"] = option }
        };
    }

    private static string Reason(PermissionDecision decision) =>
        decision is PermissionDecisionReject { Feedback: { Length: > 0 } feedback } ? feedback : "The user isn't there to allow it.";

    private async Task<PermissionDecision> DecideAsync(Turn turn, string id, AcpToolCall call)
    {
        PermissionDecision decision = PermissionDecision.ApproveOnce();
        foreach (var request in call.ToPermissionRequests(id, _owner.Name))
            if (!Allows(decision = await DecideAsync(turn, request, call).ConfigureAwait(false)))
                break;
        return decision;
    }

    /// <summary>Settles a request as Copilot's runtime does: by the rules, else by the chat's mode, else by a person.</summary>
    private async Task<PermissionDecision> DecideAsync(Turn turn, PermissionRequest request, AcpToolCall? call = null)
    {
        // A helper has no user to ask. Its private MCP server knows only this feature's tools.
        if (_helper is not null)
            return request is PermissionRequestCustomTool tool && _ownTools.Contains(tool.ToolName)
                ? PermissionDecision.ApproveOnce() : PermissionDecision.Reject("Only this AI feature's tools are available.");

        var id = Guid.NewGuid().ToString("N");
        AcpApprovals.Verdict verdict;
        lock (_gate)
            verdict = _approvals.Check(request, call);
        switch (verdict)
        {
            case AcpApprovals.Verdict.Allow:
                return PermissionDecision.ApproveOnce();
            case AcpApprovals.Verdict.Deny:
                return PermissionDecision.Reject("The user's rules don't allow this.");
            case AcpApprovals.Verdict.Person:
                request.ManagedApprovalRequired = true;
                break;
            case AcpApprovals.Verdict.Host when _options.Permissions.OnRequest is { } host:
                var decision = await host(request, new() { SessionId = SessionId, RequestId = id }).WaitAsync(turn.Stopping).ConfigureAwait(false);
                if (decision is not PermissionDecisionNoResult)
                    return decision;
                break;
        }

        var prompt = AcpApprovals.Prompt(request);
        var question = new Question(prompt, AcpApprovals.ToolCallId(request), new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            _questions.Add(id, question);
            Emit(new PermissionRequestedEvent { Data = new() { RequestId = id, PermissionRequest = request, PromptRequest = prompt } });
        }
        try
        {
            return await question.Answer.Task.WaitAsync(turn.Stopping).ConfigureAwait(false);
        }
        finally
        {
            Settle(id, new PermissionResultCancelled());
        }
    }

    private Question? Settle(string id, PermissionResult result)
    {
        lock (_gate)
        {
            if (_questions.Remove(id, out var question))
                Emit(new PermissionCompletedEvent { Data = new() { RequestId = id, ToolCallId = question.ToolCallId, Result = result } });
            return question;
        }
    }

    public Task<bool> DecidePermissionAsync(string id, PermissionDecision decision, PermissionDecisionContext context, CancellationToken ct)
    {
        lock (_gate)
        {
            var remembered = (decision as PermissionDecisionApproveForSession)?.Approval;
            if (Settle(id, Allows(decision) ? new PermissionResultApproved() : new PermissionResultDeniedInteractivelyByUser()) is not { } question)
                return Task.FromResult(false);
            _approvals.Remember(remembered);
            question.Answer.TrySetResult(decision);
            return Task.FromResult(true);
        }
    }
}
