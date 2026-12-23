using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Services.Remote;

/// <summary>
/// Lumi's work as a phone shows it. The desktop's own <see cref="TranscriptBuilder"/> groups, names and folds
/// each exchange, and this reads the items it made into wire cards. So the two apps can't disagree about
/// what a step is called, which steps belong together or what folds: there is one set of rules.
/// </summary>
internal sealed class RemoteWorkCards(DataStore dataStore)
{
    /// <summary>
    /// Holds a run of work's place among the rows a transcript is projected with, until <see cref="Apply"/>
    /// puts the desktop's cards there.
    /// </summary>
    public static RemoteTranscriptItem PlaceFor(ChatMessage message) => WorkRow(message.Id.ToString("N"), foldId: null);

    /// <summary>
    /// Gives every turn of <paramref name="transcript"/> the desktop's cards in the desktop's order, the rows
    /// they fold behind and the files the turn changed. <paramref name="messages"/> holds the turns' messages whole.
    /// </summary>
    public void Apply(
        RemoteTranscript transcript,
        IReadOnlyList<ChatMessage> messages,
        string? workingDirectory,
        IReadOnlySet<string>? runningBackgroundToolCallIds)
    {
        var positions = new Dictionary<string, int>(messages.Count, StringComparer.Ordinal);
        for (var index = 0; index < messages.Count; index++)
            positions[messages[index].Id.ToString("N")] = index;

        var chatIsWorking = transcript.IsLatestWindow
                            && (transcript.Status.IsBusy || transcript.Status.IsStreaming);
        foreach (var turn in transcript.Turns)
        {
            turn.Folds = [];
            if (FindExchange(turn, messages, positions) is not (var start, var end))
                continue;

            var exchange = new Exchange(messages, start, end);
            var isWorking = chatIsWorking && end == messages.Count;
            Arrange(turn, exchange, Build(exchange, isWorking, runningBackgroundToolCallIds, wholeRuns: false), isWorking);
            if (isWorking)
                continue;

            // As on the desktop, what the turn changed is listed once it ends.
            var changes = RemoteProjector.BuildFileChanges(
                exchange.Where(static message => message.Role == "tool").ToList(), workingDirectory);
            if (changes.Count > 0)
            {
                turn.FileChanges = changes;
                turn.FileChangeCount = changes.Count;
            }
        }
    }

    /// <summary>
    /// What an opened card lists, or a step with all it holds. <paramref name="messages"/> is the
    /// exchange the card belongs to. Null when the exchange has no such card (any more).
    /// </summary>
    public RemoteActivityDetails? BuildDetails(
        Guid chatId,
        IReadOnlyList<ChatMessage> messages,
        string cardId,
        string? stepId,
        bool isWorking,
        IReadOnlySet<string>? runningBackgroundToolCallIds)
    {
        var exchange = new Exchange(messages, 0, messages.Count);
        foreach (var (item, _) in Build(exchange, isWorking, runningBackgroundToolCallIds, wholeRuns: true))
        {
            if (exchange.CardIdOf(item) != cardId)
                continue;

            var details = new RemoteActivityDetails { ChatId = chatId, ActivityId = cardId };
            if (item is ReasoningItem reasoning)
            {
                details.Text = RemoteProtocol.TruncateForMobile(reasoning.Content, RemoteProtocol.MobileReasoningTextLimit);
                return details;
            }

            if (stepId is not null)
            {
                var step = StepsOf(item, exchange, StepDetail.Whole).FirstOrDefault(step => step.Id == stepId);
                details.Steps = step is null ? null : [step];
                return step is null ? null : details;
            }

            // A card of one step opens onto the step itself, so all of it comes at once.
            var steps = StepsOf(item, exchange, IsOneStep(item) ? StepDetail.Whole : StepDetail.Listed);
            if (steps.Count > RemoteProtocol.WorkStepCountLimit)
            {
                var omitted = steps.Count - RemoteProtocol.WorkStepCountLimit + 1;
                steps = [Omitted(omitted), .. steps.Skip(omitted)];
            }

            details.Steps = steps;
            return details;
        }

        return null;
    }

    // ── What the desktop makes of an exchange ───────────────────────────────

    /// <param name="wholeRuns">Agents' runs come with their answers, which only an opened card shows.</param>
    private List<(TranscriptItem Item, TurnSummaryItem? Summary)> Build(
        Exchange exchange,
        bool isWorking,
        IReadOnlySet<string>? runningBackgroundToolCallIds,
        bool wholeRuns)
    {
        var builder = new TranscriptBuilder(
            dataStore,
            showDiffAction: static _ => { },
            submitQuestionAnswerAction: static (_, _) => { },
            beginEditMessageAction: static _ => { },
            resendFromMessageAction: static (_, _) => Task.CompletedTask,
            getSelectedModel: static () => null)
        {
            KeepsRunDetailInStorage = !wholeRuns,
        };
        if (runningBackgroundToolCallIds is { Count: > 0 })
        {
            builder.SetKnownRunningBackgroundShells(exchange
                .Where(message => message.ToolCallId is { } id && runningBackgroundToolCallIds.Contains(id))
                .GroupBy(static message => message.ToolCallId!, StringComparer.Ordinal)
                .ToDictionary(static calls => calls.Key, static calls => calls.First().ToolStartedAt ?? calls.First().Timestamp));
        }

        builder.BeginRebuild(forkOrigin: null, asLive: isWorking);
        var calls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in exchange)
        {
            if (message.ToolCallId is { Length: > 0 } call)
                calls.Add(call);
            // A run an earlier exchange started keeps the steps it took since on its own card there.
            if (message.ParentToolCallId is { Length: > 0 } parent && !calls.Contains(parent))
                continue;
            // Files are rows of their own on the phone, and the builder would look for them on disk.
            if (message.ToolName is "announce_file" or ToolDisplayHelper.WorkspaceFileChangedToolName)
                continue;

            builder.ProcessMessageToTranscript(new ChatMessageViewModel(ForWork(message)));
        }

        var items = new List<(TranscriptItem, TurnSummaryItem?)>();
        foreach (var item in builder.EndRebuild(isWorking).SelectMany(static turn => turn.Items))
        {
            if (item is TurnSummaryItem summary)
                items.AddRange(summary.InnerItems.Select(inner => (inner, (TurnSummaryItem?)summary)));
            else
                items.Add((item, null));
        }

        return items;
    }

    /// <summary>
    /// A message as the work around it needs it. What people and Lumi wrote only marks a place and a time there,
    /// and a step's pictures would be decoded for thumbnails, so neither goes along.
    /// </summary>
    private static ChatMessage ForWork(ChatMessage message)
    {
        if (message.Role is "tool" or "reasoning" or "error")
        {
            if (message.GeneratedImages is null)
                return message;

            var step = message.Clone();
            step.GeneratedImages = null;
            return step;
        }

        return new ChatMessage
        {
            Id = message.Id,
            Role = message.Role == "user" ? "user" : "assistant",
            Content = string.IsNullOrWhiteSpace(message.Content) ? "" : ".",
            Timestamp = message.Timestamp,
            IsProgress = message.IsProgress,
            IsStreaming = message.IsStreaming,
        };
    }

    // ── Rows ────────────────────────────────────────────────────────────────

    private static void Arrange(
        RemoteTranscriptTurn turn,
        Exchange exchange,
        List<(TranscriptItem Item, TurnSummaryItem? Summary)> items,
        bool isWorking)
    {
        var rows = turn.Items.Where(static row => row.Kind != RemoteProtocol.ItemKinds.Activity)
            .ToDictionary(static row => row.Id, StringComparer.Ordinal);
        var arranged = new List<RemoteTranscriptItem>(turn.Items.Count);
        TurnSummaryItem? summary = null;
        RemoteWorkFold? fold = null;
        RemoteTranscriptItem? work = null;
        foreach (var (item, itemSummary) in items)
        {
            var card = ToCard(item, exchange, isFolded: itemSummary is not null, isWorking);
            var rowId = card?.Id ?? exchange.MessageIdOf(item);
            // What else the desktop shows between them, such as a loaded skill's chip, isn't a row here.
            if (rowId is null || card is null && !rows.ContainsKey(rowId))
                continue;

            if (!ReferenceEquals(itemSummary, summary))
            {
                summary = itemSummary;
                // Named after the first row it covers, so it is the same fold as more work joins it.
                fold = summary is null ? null : new RemoteWorkFold
                {
                    Id = $"fold-{rowId[..8]}",
                    Label = Clip(summary.Label) ?? "",
                    HasFailures = summary.HasFailures,
                };
                if (fold is not null)
                    turn.Folds!.Add(fold);
                work = null;
            }

            if (card is null)
            {
                rows.Remove(rowId, out var row);
                row!.FoldId = fold?.Id;
                row.FileChanges = null;
                arranged.Add(row);
                work = null;
                continue;
            }

            if (work is null)
            {
                work = WorkRow(card.Id, fold?.Id);
                arranged.Add(work);
            }

            work.Cards!.Add(card);
            if (card.IsActive)
                work.Status = "InProgress";
        }

        foreach (var row in arranged)
            LimitCards(row);

        // Rows the builder wasn't given (files), after the row they followed.
        RemoteTranscriptItem? previous = null;
        foreach (var row in turn.Items)
        {
            if (row.Kind == RemoteProtocol.ItemKinds.Activity)
                continue;
            if (rows.ContainsKey(row.Id))
                arranged.Insert(previous is null ? 0 : arranged.IndexOf(previous) + 1, row);
            previous = row;
        }

        turn.Items = arranged;
    }

    private const string WorkRowPrefix = "activity-";

    private static RemoteTranscriptItem WorkRow(string firstMessageId, string? foldId) => new()
    {
        Id = WorkRowPrefix + firstMessageId,
        Kind = RemoteProtocol.ItemKinds.Activity,
        Status = "Completed",
        Cards = [],
        FoldId = foldId,
    };

    /// <summary>Keeps the newest cards of a run no phone should have to lay out whole, and says how many it leaves out.</summary>
    private static void LimitCards(RemoteTranscriptItem row)
    {
        if (row.Cards is not { Count: > RemoteProtocol.WorkCardCountLimit } cards)
            return;

        var omitted = cards.Count - RemoteProtocol.WorkCardCountLimit + 1;
        row.Cards =
        [
            new RemoteWorkCard
            {
                Id = $"omitted-{row.Id}",
                Kind = RemoteProtocol.WorkCardKinds.Step,
                Label = Localization.Loc.Get("Remote_ActionsOmitted", omitted),
                Icon = TranscriptIcons.Mixed,
                // It opens onto nothing, rather than asking for steps it doesn't stand for.
                Steps = [new RemoteWorkStep { Id = "omitted" }],
            },
            .. cards.Skip(omitted),
        ];
    }

    // ── Cards ───────────────────────────────────────────────────────────────

    private static RemoteWorkCard? ToCard(TranscriptItem item, Exchange exchange, bool isFolded, bool isWorking)
    {
        if (exchange.CardIdOf(item) is not { } id)
            return null;

        var card = item switch
        {
            ReasoningItem reasoning => new RemoteWorkCard
            {
                Kind = RemoteProtocol.WorkCardKinds.Reasoning,
                // Named by its first line from the start: one still being written is open on the desktop, which hides it.
                Meta = ReasoningItem.SummarizeReasoning(reasoning.Content, fromEnd: false),
                IsActive = reasoning.IsActive,
            },
            SingleToolItem single => new RemoteWorkCard
            {
                Kind = RemoteProtocol.WorkCardKinds.Step,
                Label = single.Label,
                Meta = single.Meta,
                Icon = single.IconKey,
                HasFailures = single.HasError,
                Steps = isFolded ? null : WhatItHolds(StepsOf(single, exchange, StepDetail.Listed)),
            },
            ToolGroupItem { IsSingleTool: true } single => new RemoteWorkCard
            {
                Kind = RemoteProtocol.WorkCardKinds.StepAtWork,
                Label = single.Label,
                Icon = single.IconKey,
                IsActive = single.IsActive,
                HasFailures = single.HasFailures,
                Steps = StepsOf(single, exchange, StepDetail.Listed),
            },
            ToolGroupItem group => new RemoteWorkCard
            {
                Label = group.Label,
                Meta = group.Meta,
                Icon = group.IconKey,
                IsActive = group.IsActive,
                HasFailures = group.HasFailures,
                Progress = group.ProgressValue >= 0 ? Math.Round(group.ProgressValue, 1) : null,
                Steps = AtWork(group),
                MoreRunning = group.AdditionalActivityLabel,
                Plan = group.ActivityPreview.FirstOrDefault(static step => step.HasSteps) is { Steps: { } plan }
                    ? ToPlan(plan)
                    : null,
            },
            SubagentToolCallItem agent => new RemoteWorkCard
            {
                Kind = RemoteProtocol.WorkCardKinds.Step,
                Label = agent.Title,
                Meta = MetaOf(agent),
                Icon = TranscriptIcons.Agent,
                IsActive = agent.IsActive,
                HasFailures = agent.IsFailed,
            },
            SubagentGroupItem agents => new RemoteWorkCard
            {
                Label = agents.HeaderLabel,
                Meta = agents.Meta,
                Icon = TranscriptIcons.Agent,
                IsActive = agents.IsActive,
                HasFailures = agents.HasFailed,
                Progress = agents.HasProgressValue ? Math.Round(agents.ProgressValue, 1) : null,
                Steps = AtWork(agents),
                MoreRunning = agents.RunningCount > AtWorkLimit
                    ? string.Format(Localization.Loc.ToolGroup_MoreRunning, agents.RunningCount - AtWorkLimit)
                    : null,
            },
            _ => null,
        };
        if (card is null)
            return null;

        card.Id = id;
        card.Label = Clip(card.Label);
        card.Meta = Clip(card.Meta);
        // Work left running after its turn goes on changing too.
        if (isWorking || card.IsActive)
            card.DetailVersion = VersionOf(item, exchange);
        return card;
    }

    /// <summary>A finished card's step without what the card says of it already.</summary>
    private static List<RemoteWorkStep> WhatItHolds(List<RemoteWorkStep> steps)
    {
        foreach (var step in steps)
        {
            step.Name = step.Detail = step.Icon = null;
            step.IsCompact = false;
        }

        return steps;
    }

    /// <summary>The steps a live card lists, as the desktop's does.</summary>
    private const int AtWorkLimit = 3;

    private static List<RemoteWorkStep>? AtWork(ToolGroupItem group)
    {
        var steps = group.ActivityPreview.Where(static step => !step.HasSteps).Select((step, index) => new RemoteWorkStep
        {
            Id = $"at-work-{index}",
            Name = Clip(step.Label),
            Detail = Clip(step.Detail),
            Icon = step.IconKey,
            Status = "InProgress",
            StartedAt = step.RunningSince,
        }).ToList();
        return steps.Count > 0 ? steps : null;
    }

    private static List<RemoteWorkStep>? AtWork(SubagentGroupItem agents)
    {
        var steps = agents.Subagents.Where(static agent => agent.IsActive).Take(AtWorkLimit).Select(static agent => new RemoteWorkStep
        {
            Id = agent.StableId,
            Name = Clip(agent.Title),
            Detail = Clip(MetaOf(agent)),
            Icon = TranscriptIcons.Agent,
            Status = "InProgress",
            StartedAt = agent.StartedAt,
        }).ToList();
        return steps.Count > 0 ? steps : null;
    }

    // A run's card on the desktop has room for who works on it and what it does now; a chip shows the one that matters.
    private static string? MetaOf(SubagentToolCallItem agent)
    {
        if (agent.IsActive)
            return agent.LatestActivityText is { Length: > 0 } doing ? doing : agent.AgentSubtitle;

        var parts = new[] { agent.AgentSubtitle, agent.DurationText };
        return string.Join(" · ", parts.Where(static part => !string.IsNullOrWhiteSpace(part)));
    }

    // ── Steps ───────────────────────────────────────────────────────────────

    /// <summary>How much of a step travels: with its card or in the list an opened one shows, or on its own.</summary>
    private enum StepDetail { Listed, Whole }

    private static List<RemoteWorkStep> StepsOf(TranscriptItem item, Exchange exchange, StepDetail detail) => item switch
    {
        SingleToolItem single => [ToStep(single.Inner, detail)],
        ToolGroupItem group => group.ToolCalls.Select(call => ToStep(call, detail)).ToList(),
        SubagentToolCallItem agent => [ToStep(agent, exchange, detail)],
        SubagentGroupItem agents => agents.Subagents.Select(agent => ToStep(agent, exchange, detail)).ToList(),
        _ => [],
    };

    private static bool IsOneStep(TranscriptItem item) =>
        item is SingleToolItem or SubagentToolCallItem or ToolGroupItem { IsSingleTool: true };

    private static RemoteWorkStep ToStep(ToolCallItemBase call, StepDetail detail)
    {
        var step = new RemoteWorkStep { Id = call.StableId, Icon = call.IconKey };
        switch (call)
        {
            case ToolCallItem tool:
                step.Name = tool.ToolName;
                step.Detail = Clip(tool.LiveDetail);
                step.IsCompact = tool.IsCompact;
                SetProgress(step, tool.Status, tool.DurationMs, tool.RunningSince);
                step.Parameters = Take(step, tool.InputParameters, detail);
                step.Result = Take(step, tool.ResultText, detail);
                break;

            case TerminalPreviewItem terminal:
                step.Name = terminal.ToolName;
                step.IsInBackground = terminal.IsRunningInBackground;
                SetProgress(step, terminal.Status, terminal.DurationMs, terminal.RunningSince);
                if (step.IsInBackground)
                    step.StartedAt = terminal.RunningSince;
                step.Command = Take(step, terminal.Command, detail) ?? "";
                if (detail == StepDetail.Whole)
                    step.Output = LastOf(terminal.Output, RemoteProtocol.WorkConsoleTextLimit);
                else if (!string.IsNullOrWhiteSpace(terminal.Output))
                    step.HasMore = true;
                break;

            case TodoProgressItem plan:
                step.Name = plan.ToolName;
                SetProgress(step, plan.Status, 0, null);
                step.Plan = ToPlan(plan.Steps);
                break;
        }

        step.Name = Clip(step.Name);
        return step;
    }

    private static RemoteWorkStep ToStep(SubagentToolCallItem agent, Exchange exchange, StepDetail detail)
    {
        var step = new RemoteWorkStep
        {
            Id = agent.StableId,
            Name = Clip(agent.Title),
            Detail = Clip(MetaOf(agent)),
            Icon = TranscriptIcons.Agent,
        };
        SetProgress(step, agent.Status, agent.DurationMs, agent.StartedAt);
        // What it was asked, and its answer or why it failed. Its own steps stay on the PC.
        var launch = exchange.CallOf(agent.ToolCallId);
        step.Parameters = Take(step, ToolDisplayHelper.FormatToolArgsFriendly(launch?.ToolName ?? "task", launch?.Content, null), detail);
        step.Result = Take(step, agent.ErrorText ?? (agent.IsActive ? null : agent.TranscriptText), detail);
        return step;
    }

    private static void SetProgress(RemoteWorkStep step, StrataAiToolCallStatus status, double durationMs, DateTimeOffset? since)
    {
        step.Status = status == StrataAiToolCallStatus.Completed ? null : status.ToString();
        if (status == StrataAiToolCallStatus.InProgress)
            step.StartedAt = since;
        else if (durationMs > 0)
            step.DurationMs = durationMs;
    }

    /// <summary>As much of <paramref name="text"/> as this much detail carries; the step says when it has more.</summary>
    private static string? Take(RemoteWorkStep step, string? text, StepDetail detail)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var limit = detail == StepDetail.Whole ? RemoteProtocol.WorkStepTextLimit : RemoteProtocol.WorkStepListedTextLimit;
        if (text.Length <= limit)
            return text;
        if (detail == StepDetail.Whole)
            return RemoteProtocol.TruncateForMobile(text, limit);

        step.HasMore = true;
        return Clip(text, limit);
    }

    private static List<RemotePlanStep> ToPlan(IEnumerable<PlanStepItem> steps) => steps.Select(static step => new RemotePlanStep
    {
        Title = Clip(step.Title) ?? "",
        State = step.IsDone ? "done"
            : step.IsFailed ? "failed"
            : step.IsBlocked ? "blocked"
            : step.IsCurrent ? "current"
            : null,
    }).ToList();

    private static RemoteWorkStep Omitted(int count) => new()
    {
        Id = "omitted",
        Name = Localization.Loc.Get("Remote_ActionsOmitted", count),
        Icon = TranscriptIcons.Mixed,
    };

    // ── Text and versions ───────────────────────────────────────────────────

    private static string? Clip(string? text, int limit = RemoteProtocol.WorkCardTextLimit)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length <= limit)
            return text;

        var length = char.IsHighSurrogate(text[limit - 2]) ? limit - 2 : limit - 1;
        return string.Concat(text.AsSpan(0, length), "…");
    }

    /// <summary>A console shows how a command ended, so a long output keeps its last characters.</summary>
    private static string? LastOf(string? output, int limit)
    {
        if (string.IsNullOrWhiteSpace(output) || output.Length <= limit)
            return output;

        // One more than the limit, so Strata's console says that earlier output was left out.
        var start = output.Length - limit - 1;
        return output[(char.IsLowSurrogate(output[start]) ? start + 1 : start)..];
    }

    private static long VersionOf(TranscriptItem item, Exchange exchange)
    {
        var hash = new RemoteContentHash();
        if (item is ReasoningItem reasoning)
        {
            hash.Add(reasoning.Content.Length);
        }
        else
        {
            foreach (var step in StepsOf(item, exchange, StepDetail.Listed))
            {
                hash.Add(step.Id);
                hash.Add(step.Name);
                hash.Add(step.Detail);
                hash.Add(step.Status);
                hash.Add(BitConverter.DoubleToInt64Bits(step.DurationMs ?? -1));
                hash.Add(step.IsInBackground);
                hash.Add(step.HasMore);
                foreach (var planned in step.Plan ?? [])
                {
                    hash.Add(planned.Title);
                    hash.Add(planned.State);
                }
            }

            hash.Add(item is ToolGroupItem or SingleToolItem ? OutputLengthOf(item) : -1L);
        }

        // Short on the wire: it only has to differ from the version before it.
        return (long)(hash.Value & uint.MaxValue);
    }

    private static long OutputLengthOf(TranscriptItem item)
    {
        var calls = item switch
        {
            ToolGroupItem group => (IEnumerable<ToolCallItemBase>)group.ToolCalls,
            SingleToolItem single => [single.Inner],
            _ => [],
        };
        return calls.Sum(static call => call switch
        {
            TerminalPreviewItem terminal => (long)terminal.Output.Length,
            ToolCallItem tool => tool.ResultText?.Length ?? 0,
            _ => 0,
        });
    }

    // ── Exchanges ───────────────────────────────────────────────────────────

    /// <summary>The messages a turn stands for: from the user's message up to the next one.</summary>
    private static (int Start, int End)? FindExchange(
        RemoteTranscriptTurn turn,
        IReadOnlyList<ChatMessage> messages,
        Dictionary<string, int> positions)
    {
        // A lone answer has nothing to fold and no work to draw.
        if (!turn.Items.Any(static row => row.Kind == RemoteProtocol.ItemKinds.Activity)
            && turn.Items.Count(static row => row.Kind == RemoteProtocol.ItemKinds.Assistant) < 2)
        {
            return null;
        }

        foreach (var row in turn.Items)
        {
            var messageId = row.Id.StartsWith(WorkRowPrefix, StringComparison.Ordinal) ? row.Id[WorkRowPrefix.Length..] : row.Id;
            if (!positions.TryGetValue(messageId, out var position))
                continue;

            var start = position;
            while (start > 0 && messages[start].Role != "user")
                start--;
            var end = position + 1;
            while (end < messages.Count && messages[end].Role != "user")
                end++;
            return (start, end);
        }

        return null;
    }

    /// <summary>One exchange, and which of its messages each item the builder made stands for.</summary>
    private sealed class Exchange : IEnumerable<ChatMessage>
    {
        private readonly IReadOnlyList<ChatMessage> _messages;
        private readonly int _start;
        private readonly int _end;
        private readonly Dictionary<string, ChatMessage> _calls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _questions = new(StringComparer.Ordinal);

        public Exchange(IReadOnlyList<ChatMessage> messages, int start, int end)
        {
            _messages = messages;
            _start = start;
            _end = end;
            foreach (var message in this)
            {
                if (message.Role != "tool")
                    continue;
                // As the builder names a step: by its call, or its message before calls were recorded.
                _calls.TryAdd(message.ToolCallId ?? message.Id.ToString(), message);
                if (TranscriptBuilder.IsQuestionCard(message))
                    _questions[TranscriptBuilder.ReadStoredQuestion(message).Id] = message.Id.ToString("N");
            }
        }

        public ChatMessage? CallOf(string? toolCallId) =>
            toolCallId is not null && _calls.TryGetValue(toolCallId, out var message) ? message : null;

        /// <summary>The id of an item's card: that of its first message. Null for an item that isn't work.</summary>
        public string? CardIdOf(TranscriptItem item)
        {
            if (item is ReasoningItem reasoning)
                return reasoning.MessageId.ToString("N");

            var named = item switch
            {
                ToolGroupItem or SubagentToolCallItem => item.StableId,
                SingleToolItem single => single.Inner.StableId,
                SubagentGroupItem { Subagents: [var first, ..] } => first.StableId,
                _ => null,
            };

            // The builder names an item after its first call, behind what it is: "terminal:<call>", "todo:tool-group:<call>".
            while (named is not null)
            {
                if (_calls.TryGetValue(named, out var message))
                    return message.Id.ToString("N");

                var colon = named.IndexOf(':');
                named = colon < 0 ? null : named[(colon + 1)..];
            }

            return null;
        }

        /// <summary>The message an item other than work shows.</summary>
        public string? MessageIdOf(TranscriptItem item) => item switch
        {
            UserMessageItem user => user.Message.Id.ToString("N"),
            AssistantMessageItem assistant => assistant.MessageId.ToString("N"),
            ErrorMessageItem error => Guid.TryParse(error.StableId[(error.StableId.LastIndexOf(':') + 1)..], out var id)
                ? id.ToString("N")
                : null,
            QuestionItem question => _questions.GetValueOrDefault(question.QuestionId),
            InputRequestItem input => input.Message.Id.ToString("N"),
            _ => null,
        };

        public IEnumerator<ChatMessage> GetEnumerator()
        {
            for (var index = _start; index < _end; index++)
                yield return _messages[index];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
