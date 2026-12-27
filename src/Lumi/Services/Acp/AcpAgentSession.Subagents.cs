using System.ComponentModel;
using System.Text.RegularExpressions;
using Lumi.Models;
using Lumi.Services.Capabilities;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using TaskStatus = Microsoft.Copilot.Rpc.TaskStatus;

namespace Lumi.Services.Acp;

// Copilot's runtime runs sub-agents through its `task` tool, and an ACP agent gets the same tool from Lumi. Each sub-agent
// is a session of its own with the same CLI, so the chat knows what each of them does and says, and when it is done.
internal sealed partial class AcpAgentSession
{
    private const string GeneralPurpose = "general-purpose";

    /// <param name="Stopping">Ends it. One in the background outlives the turn that started it.</param>
    private sealed record Subagent(TaskInfoAgent Info, AcpAgentSession Session, CancellationTokenSource Stopping);

    private readonly AcpAgentSession? _lead;
    // They stay until the agent has their report.
    private readonly Dictionary<string, Subagent> _subagents = [];
    private string? _agentId;

    /// <summary>The chat follows only its own agent's turns. Of a sub-agent it is told what that says and does.</summary>
    private void EmitForLead(SessionEvent evt)
    {
        if (evt is not (AssistantMessageDeltaEvent or AssistantMessageEvent or AssistantReasoningDeltaEvent or AssistantReasoningEvent
            or ToolExecutionStartEvent or ToolExecutionProgressEvent or ToolExecutionCompleteEvent
            or PermissionRequestedEvent or PermissionCompletedEvent or SkillInvokedEvent or AssistantUsageEvent))
            return;
        evt.AgentId = _agentId;
        _lead!.Emit(evt);
    }

    private AIFunction CreateTaskTool()
    {
        // Nothing keeps an agent's own tools from it, so one written to have only some of them isn't offered.
        var personas = (_options.Agents?.Definitions ?? []).Where(static agent => agent.Tools is null).ToArray();
        return AIFunctionFactory.Create(DelegateAsync, new AIFunctionFactoryOptions
        {
            Name = "task",
            Description = "Hand work to a sub-agent. It works by itself in the same folder, with the same tools and approvals as you, knows nothing of this "
                + "conversation, and ends with one report that only you see. Agents:\n- general-purpose: any work\n"
                + string.Join('\n', personas.Select(static agent => $"- {agent.Name}: {agent.Description}")),
            SerializerOptions = AppDataJsonContext.Default.Options,
            AdditionalProperties = new Dictionary<string, object?> { ["skip_permission"] = true }
        });

        async Task<string> DelegateAsync(AIFunctionArguments arguments,
            [Description("What it is for, in three to five words. The user sees it.")] string description,
            [Description("The whole task, with everything the agent needs to know and what its report should say.")] string prompt,
            [Description("The agent to use")] string agent_type = GeneralPurpose,
            [Description("sync waits for the report. background returns at once, to run several agents at a time or to go on yourself, and the report reaches you as a message.")]
            string mode = "sync",
            [Description("Another model for it, by its exact id. It uses yours when this is left out.")] string? model = null,
            CancellationToken ct = default)
        {
            var persona = personas.FirstOrDefault(agent => CapabilitySnapshot.Slugify(agent.Name) == CapabilitySnapshot.Slugify(agent_type));
            if (persona is null && agent_type != GeneralPurpose)
                throw new ArgumentException($"There is no agent called \"{agent_type}\". Available: {string.Join(", ", personas.Select(static agent => agent.Name).Prepend(GeneralPurpose))}.");
            var isBackground = mode == "background";
            var info = new TaskInfoAgent
            {
                Id = Guid.NewGuid().ToString("N"), ToolCallId = ((ToolInvocation)arguments.Context![typeof(ToolInvocation)]!).ToolCallId,
                AgentType = persona?.Name ?? GeneralPurpose, DisplayName = persona is null ? "General-purpose agent" : persona.DisplayName ?? persona.Name,
                Description = description, Prompt = prompt, StartedAt = DateTimeOffset.UtcNow, Status = TaskStatus.Running,
                ExecutionMode = isBackground ? TaskExecutionMode.Background : TaskExecutionMode.Sync
            };
            var subagent = new Subagent(info, new(_owner, SubagentOptions(persona, model), this) { _agentId = info.Id },
                CancellationTokenSource.CreateLinkedTokenSource(isBackground ? CancellationToken.None : ct));
            lock (_gate)
            {
                // Stopping the chat ended the agents it had by then.
                if (_stopped || _unusable)
                    throw new OperationCanceledException();
                _subagents.Add(info.Id, subagent);
                Emit(new SubagentStartedEvent
                {
                    AgentId = info.Id,
                    Data = new()
                    {
                        ToolCallId = info.ToolCallId, AgentName = info.AgentType, AgentDisplayName = info.DisplayName, AgentDescription = persona?.Description ?? ""
                    }
                });
            }

            var work = WorkAsync(subagent);
            if (isBackground)
            {
                _ = ReportAsync(subagent, work);
                // Some CLIs take a turn without a word for a mistake, and have their model try again.
                return "It is at work. Lumi sends you its report as a message as soon as there is one, so don't wait for it or ask about it. "
                    + "If nothing else is left to do, tell the user in a few words what is under way, and end your turn.";
            }
            try
            {
                return await work.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException("The user stopped this agent.");
            }
            finally
            {
                lock (_gate)
                {
                    _subagents.Remove(info.Id);
                    TellIfIdle();
                }
            }
        }
    }

    private CreateSessionOptions SubagentOptions(CustomAgentConfig? persona, string? model)
    {
        var models = _model?.Choices ?? [];
        // Lumi writes a model's id as its picker does. A CLI can tell its model only what it is called, as "Gemini 4 Hydrogen (Low)",
        // or the maker's own id for it: "claude-haiku-5-5", which is Haiku 5.5 here.
        model = AgentRuntimeRegistry.ModelId(model);
        if (model is not null && !models.ContainsKey(model))
        {
            var name = "-" + CapabilitySnapshot.Slugify(Regex.Replace(model, @"\s*\([^()]*\)$", ""));
            model = models.FirstOrDefault(choice => name.EndsWith("-" + CapabilitySnapshot.Slugify(choice.Value), StringComparison.Ordinal)).Key
                ?? throw new ArgumentException($"There is no model called \"{model}\". Leave it out to use yours, or take one of these: {string.Join(", ", models.Keys)}.");
        }
        // One an agent was written for may be Copilot's alone.
        model ??= persona?.Model is { } own && models.ContainsKey(own) ? own : null;
        var isOther = model is not null && model != _model?.Current;
        return new()
        {
            WorkingDirectory = _options.WorkingDirectory, EnableConfigDiscovery = _options.EnableConfigDiscovery,
            Model = isOther ? model : _model?.Current,
            Inference = new() { ReasoningEffort = isOther ? null : _thoughtLevel?.Current },
            SystemMessage = new()
            {
                Content = """
                    You are a sub-agent: another agent, which leads a conversation with the user, handed you one piece of its work. Do it by yourself, and ask the user only what you can't go on without.
                    The last thing you say is your report, and all that agent gets from you. Put your findings and results in it, not a promise to tell more.
                    What you leave running ends with you, so if a server or another command has to stay, say so in the report instead of starting it.
                    """
            },
            Agents = new() { Definitions = _options.Agents?.Definitions, Selected = persona?.Name },
            Tools = _options.Tools, Skills = _options.Skills, Plugins = _options.Plugins, Hooks = _options.Hooks, Mcp = _options.Mcp,
            Permissions = _options.Permissions, Policy = _options.Policy
        };
    }

    /// <summary>Has a sub-agent do its work, tells the chat how that ended, and returns its report.</summary>
    private async Task<string> WorkAsync(Subagent subagent)
    {
        var (info, session, stopping) = subagent;
        try
        {
            await using (session.ConfigureAwait(false))
            {
                await session.OpenAsync(null, stopping.Token).ConfigureAwait(false);
                var (_, turn) = await session.SubmitAsync(new() { Prompt = info.Prompt }, stopping.Token).ConfigureAwait(false);
                await turn.Ended.Task.WaitAsync(stopping.Token).ConfigureAwait(false);
                if (turn.Error is { } error)
                    throw session.Explain(error);
                info.Status = TaskStatus.Completed;
                var report = turn.Story.LastWords is { Length: > 0 } words ? words : "It ended without a report.";
                return turn.Outcome == "end_turn" ? report : $"{report}\n\n(It was cut short: {turn.Outcome}.)";
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            info.Status = TaskStatus.Cancelled;
            throw;
        }
        catch (Exception ex)
        {
            info.Status = TaskStatus.Failed;
            info.Error = ex.Message;
            throw;
        }
        finally
        {
            lock (_gate)
                Emit(info.Error is { } error
                    ? new SubagentFailedEvent
                    {
                        AgentId = info.Id, Data = new() { ToolCallId = info.ToolCallId, AgentName = info.AgentType, AgentDisplayName = info.DisplayName!, Error = error }
                    }
                    : new SubagentCompletedEvent
                    {
                        AgentId = info.Id, Data = new()
                        {
                            ToolCallId = info.ToolCallId, AgentName = info.AgentType, AgentDisplayName = info.DisplayName!, Cancelled = info.Status == TaskStatus.Cancelled
                        }
                    });
        }
    }

    /// <summary>Gives the agent the report of a sub-agent it didn't wait for.</summary>
    private async Task ReportAsync(Subagent subagent, Task<string> work)
    {
        await ((Task)work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var info = subagent.Info;
        Turn? turn;
        int more;
        lock (_gate)
        {
            // One can be done just as the user stops it.
            turn = subagent.Stopping.IsCancellationRequested ? null : TakeTurnToTell();
            _subagents.Remove(info.Id);
            more = _subagents.Values.Count(static other => other.Info.Status == TaskStatus.Running);
            TellIfIdle();
        }
        if (turn is not null)
            await TellAsync(turn, $"[Lumi] The agent you started for \"{info.Description}\" "
                + (info.Error is { } error ? $"failed: {error}" : $"is done. Its report:\n\n{work.Result}")
                + (more == 0 ? "" : $"\n\nYour agents still at work: {more}. If you need their reports too, only say in a few words that you are waiting for them, and end your turn."))
                .ConfigureAwait(false);
    }

    private void StopSubagents()
    {
        foreach (var subagent in _subagents.Values)
            _ = subagent.Stopping.CancelAsync();
    }

    private TaskInfoAgent[] Subagents()
    {
        lock (_gate)
            return [.. _subagents.Values.Select(static subagent => subagent.Info)];
    }

    public async Task<bool> CancelTaskAsync(string id)
    {
        Subagent? subagent;
        lock (_gate)
            subagent = _subagents.GetValueOrDefault(id);
        if (subagent is null)
            return false;
        await subagent.Stopping.CancelAsync().ConfigureAwait(false);
        return true;
    }
}
