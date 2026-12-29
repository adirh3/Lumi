using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;

namespace Lumi.Services.Acp;

internal sealed partial class AcpAgentSession
{
    private Task<JsonObject> CallToolAsync(AIFunction tool, JsonObject arguments)
    {
        Turn turn;
        lock (_gate)
            turn = _turn ?? throw new InvalidOperationException("Lumi's tools only run during a turn.");
        return AwaitToolAsync(turn, tool.Name, RunToolAsync(turn, tool, arguments));
    }

    private Task<JsonObject> CallConnectorAsync(string server, string tool, JsonObject arguments, JsonNode definition)
    {
        Turn turn;
        lock (_gate)
            turn = _turn ?? throw new InvalidOperationException("Connector tools only run during a turn.");
        return AwaitToolAsync(turn, tool, RunAsync());

        async Task<JsonObject> RunAsync()
        {
            var call = DescribeConnectorCall(AcpToolCall.Hosted(server, tool, arguments), definition);
            var decision = await DecideAsync(turn, Guid.NewGuid().ToString("N"), call).ConfigureAwait(false);
            if (!Allows(decision))
                return AcpToolServer.Result(Reason(decision), failed: true);
            turn.Stopping.ThrowIfCancellationRequested();
            return await _connectors.CallToolAsync(server, tool, arguments, turn.Stopping).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject> AwaitToolAsync(Turn turn, string name, Task<JsonObject> running)
    {
        if (await Task.WhenAny(running, Task.Delay(_owner.ToolPatience, turn.Stopping)).ConfigureAwait(false) == running)
            return await running.ConfigureAwait(false);

        // An agent gives up on a call after a while, but a question can wait for its answer much longer.
        lock (_gate)
        {
            if (_turn != turn || turn.Stopping.IsCancellationRequested)
                throw new OperationCanceledException();
            turn.Open++;
        }
        _ = HoldOpenAsync(turn, async () =>
        {
            var content = (JsonArray)(await running.WaitAsync(turn.Stopping).ConfigureAwait(false))["content"]!;
            lock (_gate)
            {
                // An agent that went on to other work finishes what it is saying first.
                if (turn is { Unanswered: 0, Outcome: not null })
                    turn.Story.Continue();
                turn.Unanswered++;
            }
            var prompt = new JsonArray([Text($"[Lumi] This is the result of `{name}`, which you called earlier. Go on from here."),
                .. content.Select(static block => block!.DeepClone())]);
            await FollowAsync(turn, await PromptAsync(turn, prompt, turn.Stopping).ConfigureAwait(false)).ConfigureAwait(false);
        });
        return AcpToolServer.Result($"`{name}` is still running. Lumi will send you its result as a new message as soon as there is one. "
            + "Don't call it again, and don't guess the result. If nothing else is left to do, end your turn without telling the user about this.");
    }

    private async Task<JsonObject> RunToolAsync(Turn turn, AIFunction tool, JsonObject arguments)
    {
        SemaphoreSlim announced;
        lock (_gate)
            announced = turn.Story.Announcement(tool.Name);
        await announced.WaitAsync(TimeSpan.FromSeconds(1), turn.Stopping).ConfigureAwait(false);

        var id = Guid.NewGuid().ToString("N");
        lock (_gate)
            turn.Story.StartTool(id, AcpToolCall.Hosted(AcpToolServer.Name, tool.Name, arguments));
        ToolResultObject result;
        string? guidance = null;
        try
        {
            (result, guidance) = await InvokeAsync(turn, tool, id, arguments).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = new() { ResultType = "failure", TextResultForLlm = ex.Message };
        }
        // A stopped tool is left as it is: the chat settles it with the rest of the turn.
        turn.Stopping.ThrowIfCancellationRequested();

        var failed = result.ResultType is not (null or "success");
        var text = result.TextResultForLlm;
        lock (_gate)
            turn.Story.FinishTool(id, !failed, text);
        var answer = AcpToolServer.Result(text, failed);
        var content = (JsonArray)answer["content"]!;
        foreach (var image in (result.BinaryResultsForLlm ?? []).Where(static binary => binary.Type == ToolBinaryResultType.Image))
            content.Add((JsonNode)Image(image.Data, image.MimeType));
        if (guidance is { Length: > 0 })
            content.Add((JsonNode)Text(guidance));
        return answer;
    }

    private async Task<(ToolResultObject Result, string? Guidance)> InvokeAsync(Turn turn, AIFunction tool, string id, JsonObject arguments)
    {
        var args = AcpToolCall.ToElement(arguments);
        var decision = await DecideAsync(turn, new PermissionRequestCustomTool
        {
            ToolCallId = id, ToolName = tool.Name, ToolDescription = tool.Description, Args = args,
            SkipPermission = tool.AdditionalProperties.GetValueOrDefault("skip_permission") is true
        }).ConfigureAwait(false);
        if (!Allows(decision))
            return (new() { ResultType = "denied", TextResultForLlm = Reason(decision) }, null);

        var input = new AIFunctionArguments
        {
            Context = new Dictionary<object, object?>
            {
                [typeof(ToolInvocation)] = new ToolInvocation { SessionId = SessionId, ToolCallId = id, ToolName = tool.Name, Arguments = args }
            }
        };
        foreach (var (key, value) in arguments)
            input[key] = AcpToolCall.ToElement(value);
        var result = await tool.InvokeAsync(input, turn.Stopping).ConfigureAwait(false) switch
        {
            ToolResultAIContent content => content.Result,
            JsonElement { ValueKind: JsonValueKind.String } text => new() { TextResultForLlm = text.GetString()! },
            var value => new ToolResultObject { TextResultForLlm = value?.ToString() ?? "" }
        };
        if (_options.Hooks?.Handlers?.OnPostToolUse is not { } hook)
            return (result, null);
        var after = await hook(new()
        {
            SessionId = SessionId, ToolCallId = id, ToolName = tool.Name, ToolArgs = args, Timestamp = DateTimeOffset.UtcNow,
            WorkingDirectory = _options.WorkingDirectory ?? "",
            ToolResult = AcpToolCall.ToElement(new JsonObject { ["textResultForLlm"] = result.TextResultForLlm, ["resultType"] = result.ResultType })
        }, new() { SessionId = SessionId }).ConfigureAwait(false);
        return (result, after?.AdditionalContext);
    }

    // ── Skills ──────────────────────────────────────────

    private void OnSkillLoaded(SkillInvokedData skill)
    {
        lock (_gate)
            Emit(new SkillInvokedEvent { Data = skill });
    }

    public async Task<CommandList> ListCommandsAsync(CancellationToken ct)
    {
        await _skills.LoadAsync(ct).ConfigureAwait(false);
        return new() { Commands = [.. _skills.Catalog.Select(static skill => new SlashCommandInfo
        {
            Name = skill.Name, SkillName = skill.Name, Description = skill.Description, Kind = SlashCommandKind.Skill
        })] };
    }

    /// <summary>The user picked a skill for their message: its instructions go along with it.</summary>
    public async Task<SlashCommandInvocationResult> InvokeCommandAsync(string command, string input, CancellationToken ct)
    {
        if (await _skills.ReadAsync(command, ct).ConfigureAwait(false) is not { } skill)
            throw new InvalidOperationException($"There is no skill called \"{command}\".");
        OnSkillLoaded(skill);
        return new SlashCommandInvocationResultAgentPrompt
        {
            DisplayPrompt = command, Prompt = $"<skill name=\"{skill.Name}\">\n{skill.Content}\n</skill>\n{input}"
        };
    }

    public async Task<SkillsLoadDiagnostics> ReloadSkillsAsync()
    {
        await _skills.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        return new() { Errors = [], Warnings = [] };
    }
}
