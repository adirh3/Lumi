using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Lumi.ViewModels;
using StrataTheme.Controls;
using StrataTheme.Diff;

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
    public static RemoteTranscriptItem PlaceFor(ChatMessage message) => WorkRow(message.Id.ToString("N"));

    /// <summary>The first stable row the fold with this id covers. Null for any other card.</summary>
    public static string? FirstRowOf(string cardId) =>
        cardId.StartsWith(FoldPrefix, StringComparison.Ordinal) ? cardId[FoldPrefix.Length..] : null;

    /// <summary>The message by which the exchange of a card, or of a list of changed files, is found.</summary>
    public static string MessageOf(string cardId) =>
        cardId.StartsWith(FilesPrefix, StringComparison.Ordinal) ? cardId[FilesPrefix.Length..] : FirstRowOf(cardId) ?? cardId;

    /// <summary>A row whose fold is read: <see cref="Apply"/> then leaves the turn only what that fold covers.</summary>
    private string? OpenFoldOf { get; init; }

    /// <summary>
    /// Gives every turn of <paramref name="transcript"/> the desktop's cards in the desktop's order, with one for the
    /// work that folded, and the files the turn changed. <paramref name="messages"/> holds the turns' messages whole.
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
        var shownSkills = new ShownSkills();
        var skillsShownUpTo = 0;
        foreach (var turn in transcript.Turns)
        {
            turn.HasWorkCards = true;
            if (FindExchange(turn, messages, positions) is not (var start, var end))
                continue;

            for (; skillsShownUpTo < start; skillsShownUpTo++)
                shownSkills.Take(messages[skillsShownUpTo]);
            var exchange = new Exchange(messages, start, end);
            var isWorking = chatIsWorking && end == messages.Count;
            Arrange(turn, exchange, Build(exchange, isWorking, runningBackgroundToolCallIds, wholeRuns: false, shownSkills));
            if (isWorking || OpenFoldOf is not null)
                continue;

            // As on the desktop, what the turn changed is listed once it ends.
            var steps = exchange.Where(static message => message.Role == "tool").ToList();
            var changes = FilesOf(steps, workingDirectory);
            if (changes.Count > 0)
            {
                turn.FileChanges = changes.Select(static file => file.Change).ToList();
                turn.FileChangeCount = changes.Count;
                turn.FileChangesId = FilesPrefix + steps[0].Id.ToString("N");
            }
        }
    }

    /// <summary>The files an exchange changed. As on the desktop, those Lumi edited come before those that changed otherwise.</summary>
    private static List<RemoteProjector.ChangedFile> FilesOf(IReadOnlyList<ChatMessage> steps, string? workingDirectory) =>
        RemoteProjector.CollectFileChanges(steps, workingDirectory).OrderBy(static file => file.Edits.Count == 0).ToList();

    /// <summary>
    /// What an opened card lists, or a step with all it holds. <paramref name="messages"/> is the
    /// exchange the card belongs to. Null when the exchange has no such card (any more).
    /// </summary>
    /// <param name="stepId">
    /// One of the card's steps, or the card's own id for its row as it is now. For a fold, the last row the phone has of
    /// it, whose followers it needs. A step can also be read by its own message instead of the card it is in, and
    /// <see cref="RemoteProtocol.PlaceOfMessage"/> asks where a message shows.
    /// </param>
    /// <param name="imagePaths">The local pictures the chat made showable, for the updates an opened fold covers.</param>
    /// <param name="isCompanion">The chat is My Lumi's, which shows none of its work.</param>
    public RemoteActivityDetails? BuildDetails(
        Guid chatId,
        IReadOnlyList<ChatMessage> messages,
        string cardId,
        string? stepId,
        bool isWorking,
        IReadOnlySet<string>? runningBackgroundToolCallIds,
        IReadOnlySet<string>? imagePaths = null,
        bool isCompanion = false)
    {
        if (FirstRowOf(cardId) is { } firstRow)
        {
            // Its rows are made as any transcript's are, so they read the same as when they were in view.
            var transcript = RemoteProjector.BuildTranscript(
                new Chat { Id = chatId },
                new TranscriptMessageWindow(messages, 0, messages.Count, messages.Count),
                new RemoteChatStatus { IsBusy = isWorking },
                showReasoning: true,
                showToolCalls: true,
                revision: 0,
                compact: true,
                runningBackgroundToolCallIds: runningBackgroundToolCallIds,
                authorizedImagePaths: imagePaths,
                workCards: new RemoteWorkCards(dataStore) { OpenFoldOf = firstRow });
            var rows = transcript.Turns.SelectMany(static turn => turn.Items).ToList();
            return rows.Count == 0 ? null : new RemoteActivityDetails
            {
                ChatId = chatId,
                ActivityId = cardId,
                Rows = rows,
                After = stepId is not null && SkipThrough(rows, stepId) ? stepId : null,
            };
        }

        var exchange = new Exchange(messages, 0, messages.Count);
        if (stepId == RemoteProtocol.PlaceOfMessage)
            return isCompanion ? RemoteProjector.PlaceInCompanion(chatId, cardId, messages)
                : PlaceOf(chatId, cardId, exchange, Build(exchange, isWorking, runningBackgroundToolCallIds, wholeRuns: false));

        foreach (var (item, summary) in Build(exchange, isWorking, runningBackgroundToolCallIds, wholeRuns: stepId != cardId))
        {
            // A quote can name an update that has since folded. Asked for its row, point to that one fold
            // instead of listing every update's id on every refresh of the transcript.
            if (stepId == cardId && item is AssistantMessageItem && exchange.RowIdOf(item) == cardId)
            {
                var location = new RemoteActivityDetails { ChatId = chatId, ActivityId = cardId };
                if (summary is not null)
                    location.Rows = [FoldRow(summary, cardId, exchange)];
                return location;
            }

            if (exchange.CardIdOf(item) != cardId && (stepId is null || stepId == cardId || !exchange.MessagesOf(item).Contains(cardId)))
                continue;

            var details = new RemoteActivityDetails { ChatId = chatId, ActivityId = cardId };
            if (stepId == cardId)
            {
                var row = WorkRow(cardId);
                row.Cards!.Add(ToCard(item, cardId, exchange));
                details.Rows = [row];
                return details;
            }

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

    /// <summary>
    /// The row that shows a message, and the fold that covers it. An agent's step shows on that agent's card, and what shows
    /// nowhere leads to what came next.
    /// </summary>
    private static RemoteActivityDetails? PlaceOf(
        Guid chatId, string messageId, Exchange exchange, List<(TranscriptItem Item, TurnSummaryItem? Summary)> items)
    {
        var rest = exchange.SkipWhile(message => message.Id.ToString("N") != messageId).ToList();
        ChatMessage?[] itself = [rest.FirstOrDefault(), exchange.CallOf(rest.FirstOrDefault()?.ParentToolCallId)];
        foreach (var message in itself.Concat(rest).OfType<ChatMessage>().Select(static message => message.Id.ToString("N")))
        {
            if (items.FirstOrDefault(built => exchange.MessagesOf(built.Item).Contains(message)) is not ({ } item, var summary))
                continue;

            var rowId = exchange.CardIdOf(item) ?? message;
            List<RemoteTranscriptItem> rows = [new() { Id = rowId }];
            if (summary is not null)
                rows.Add(FoldRow(summary, rowId, exchange));
            return new RemoteActivityDetails { ChatId = chatId, ActivityId = messageId, Rows = rows };
        }

        return null;
    }

    /// <summary>
    /// The diff of a file: the one at <paramref name="place"/> in the list of those an exchange changed, or the one a
    /// step edited. <paramref name="messages"/> is that exchange. Null when there is none (any more).
    /// </summary>
    /// <param name="stepId">The step, unless <paramref name="cardId"/> is a step by itself.</param>
    public async Task<RemoteActivityDetails?> BuildDiffAsync(
        Guid chatId,
        IReadOnlyList<ChatMessage> messages,
        string cardId,
        string? stepId,
        int place,
        bool isWorking,
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        var diff = cardId.StartsWith(FilesPrefix, StringComparison.Ordinal)
            ? FilesOf(messages.Where(static message => message.Role == "tool").ToList(), workingDirectory).ElementAtOrDefault(place) is { } file
                ? await DiffOfAsync(file, cancellationToken).ConfigureAwait(false)
                : null
            : EditOf(messages, cardId, stepId, isWorking) is { } step
                ? DiffOf(step, workingDirectory)
                : null;
        return diff is null ? null : new RemoteActivityDetails { ChatId = chatId, ActivityId = cardId, Diff = diff };
    }

    private ToolCallItem? EditOf(IReadOnlyList<ChatMessage> messages, string cardId, string? stepId, bool isWorking)
    {
        var exchange = new Exchange(messages, 0, messages.Count);
        return Build(exchange, isWorking, runningBackgroundToolCallIds: null, wholeRuns: false)
            .Where(built => exchange.CardIdOf(built.Item) == cardId)
            .SelectMany(static built => built.Item switch
            {
                SingleToolItem single => [single.Inner],
                ToolGroupItem group => group.ToolCalls,
                _ => (IEnumerable<ToolCallItemBase>)[],
            })
            .OfType<ToolCallItem>()
            .FirstOrDefault(call => call.HasDiff && (stepId is null || call.StableId == stepId));
    }

    private static async Task<RemoteFileDiff> DiffOfAsync(RemoteProjector.ChangedFile file, CancellationToken cancellationToken)
    {
        // As on the desktop, a file made some other way shows what is in it now.
        IReadOnlyList<(string? OldText, string? NewText)> edits = file.Edits;
        var isCut = false;
        if (file is { IsCreated: true, Edits.Count: 0 })
        {
            try
            {
                if (await FilePreviewText.ReadAsync(file.FullPath, cancellationToken).ConfigureAwait(false) is { } text)
                {
                    edits = [(null, text.Text)];
                    isCut = text.IsTruncated;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                // Gone or in use, it has nothing to show.
            }
        }

        var diff = DiffOf(file.Change.Path, file.Change.Operation, edits, file.IsCreated);
        diff.IsTruncated |= isCut;
        return diff;
    }

    private static RemoteFileDiff DiffOf(ToolCallItem step, string? workingDirectory)
    {
        var isCreated = step.DiffToolName is { } tool && ToolDisplayHelper.IsFileCreateTool(tool);
        return DiffOf(
            RemoteProjector.BuildDisplayFileChangePath(step.DiffFilePath ?? "", workingDirectory),
            isCreated ? "Created" : "Modified",
            step.DiffEdits ?? [],
            isCreated);
    }

    private static RemoteFileDiff DiffOf(
        string path, string operation, IReadOnlyList<(string? OldText, string? NewText)> edits, bool isCreated) =>
        DiffOf(path, operation, UnifiedDiffBuilder.BuildFromEdits(edits, isCreated));

    internal static RemoteFileDiff DiffOf(string path, string operation, DiffDocument diff)
    {
        var (text, isTruncated) = RemoteGitChangesService.BoundDiff(UnifiedDiffBuilder.ToUnifiedDiff(diff));
        return new RemoteFileDiff { Path = path, Operation = operation, UnifiedDiff = text, IsTruncated = isTruncated };
    }

    /// <summary>Drops the rows up to and with this one, which finished work leaves as they are. False when there is none.</summary>
    private static bool SkipThrough(List<RemoteTranscriptItem> rows, string id)
    {
        for (var index = 0; index < rows.Count; index++)
        {
            var cards = rows[index].Cards;
            var place = cards?.FindIndex(card => card.Id == id) ?? (rows[index].Id == id ? 0 : -1);
            if (place < 0)
                continue;

            cards?.RemoveRange(0, place + 1);
            rows.RemoveRange(0, cards is { Count: > 0 } ? index : index + 1);
            return true;
        }

        return false;
    }

    // ── What the desktop makes of an exchange ───────────────────────────────

    /// <param name="wholeRuns">Agents' runs come with their answers, which only an opened card shows.</param>
    /// <param name="shownSkills">The skills earlier exchanges showed, which this one doesn't repeat.</param>
    private List<(TranscriptItem Item, TurnSummaryItem? Summary)> Build(
        Exchange exchange,
        bool isWorking,
        IReadOnlySet<string>? runningBackgroundToolCallIds,
        bool wholeRuns,
        ShownSkills? shownSkills = null)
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

        builder.BeginRebuild(
            forkOrigin: null,
            shownSkills is null ? null : new TranscriptSeed(0, shownSkills.Names, new Dictionary<string, int>()),
            asLive: isWorking);
        var calls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in exchange)
        {
            if (message.ToolCallId is { Length: > 0 } call)
                calls.Add(call);
            // A run an earlier exchange started keeps the steps it took since on its own card there. Files are rows of
            // their own on the phone, and the builder would look for them on disk.
            if (message.ParentToolCallId is { Length: > 0 } parent && !calls.Contains(parent)
                || message.ToolName is "announce_file" or ToolDisplayHelper.WorkspaceFileChangedToolName)
            {
                builder.NoteOmittedMessage();
                continue;
            }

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
    /// and a step's pictures would be decoded for thumbnails, so neither goes along. The skills it used do: one it
    /// shows isn't shown again where Lumi loads it.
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
            ActiveSkills = message.ActiveSkills,
        };
    }

    // ── Rows ────────────────────────────────────────────────────────────────

    private void Arrange(
        RemoteTranscriptTurn turn,
        Exchange exchange,
        List<(TranscriptItem Item, TurnSummaryItem? Summary)> items)
    {
        var rows = turn.Items.Where(static row => row.Kind != RemoteProtocol.ItemKinds.Activity)
            .ToDictionary(static row => row.Id, StringComparer.Ordinal);
        var arranged = new List<RemoteTranscriptItem>(turn.Items.Count);
        var folded = new Dictionary<string, RemoteTranscriptItem>(StringComparer.Ordinal);
        TurnSummaryItem? summary = null;
        RemoteTranscriptItem? fold = null;
        RemoteTranscriptItem? work = null;
        // What folded stays on the PC until its line opens, and then only that is asked for.
        var isShown = OpenFoldOf is null;
        foreach (var (item, itemSummary) in items)
        {
            var cardId = exchange.CardIdOf(item);
            var rowId = exchange.RowIdOf(item);
            // Whatever else the desktop shows between them isn't a row here.
            if (rowId is null || cardId is null && !rows.ContainsKey(rowId))
                continue;

            if (!ReferenceEquals(itemSummary, summary))
            {
                summary = itemSummary;
                fold = summary is null ? null : FoldRow(summary, rowId, exchange);
                if (fold is not null && OpenFoldOf is null)
                    arranged.Add(fold);
                isShown = OpenFoldOf is null
                    ? fold is null
                    : summary?.InnerItems.Any(covered => exchange.RowIdOf(covered) == OpenFoldOf) == true;
                work = null;
            }

            if (!isShown)
            {
                if (fold is not null && rows.Remove(rowId))
                    folded[rowId] = fold;
                continue;
            }

            if (cardId is null)
            {
                rows.Remove(rowId, out var row);
                row!.FileChanges = null;
                arranged.Add(row);
                work = null;
                continue;
            }

            if (work is null)
            {
                work = WorkRow(cardId);
                arranged.Add(work);
            }

            var card = ToCard(item, cardId, exchange);
            work.Cards!.Add(card);
            if (card.IsActive)
                work.Status = "InProgress";
        }

        // Rows the builder wasn't given (files), after the row they followed or the fold that took it.
        RemoteTranscriptItem? previous = null;
        foreach (var row in OpenFoldOf is null ? turn.Items : [])
        {
            if (row.Kind == RemoteProtocol.ItemKinds.Activity)
                continue;
            if (rows.ContainsKey(row.Id))
                arranged.Insert(previous is null ? 0 : arranged.IndexOf(previous) + 1, row);
            previous = folded.GetValueOrDefault(row.Id, row);
        }

        turn.Items = arranged;
    }

    private const string WorkRowPrefix = "activity-";
    private const string FoldPrefix = "fold-";
    private const string FilesPrefix = "files-";
    private const string ChipPrefix = "chip-";

    private static RemoteTranscriptItem WorkRow(string firstCardId) => new()
    {
        Id = WorkRowPrefix + firstCardId,
        Kind = RemoteProtocol.ItemKinds.Activity,
        Status = "Completed",
        Cards = [],
    };

    /// <summary>A fold is named after its first stable row. A skill can be absent if an earlier turn already showed it.</summary>
    private static RemoteTranscriptItem FoldRow(TurnSummaryItem summary, string fallbackRowId, Exchange exchange)
    {
        // Only finished work folds, so nothing but more of it changes what a fold covers.
        var covered = new RemoteContentHash();
        string? anchor = null;
        foreach (var item in summary.InnerItems)
        {
            var rowId = exchange.RowIdOf(item);
            covered.Add(rowId);
            if (item is not SkillLoadedItem)
                anchor ??= rowId;
        }

        var id = FoldPrefix + (anchor ?? fallbackRowId);
        var row = WorkRow(id);
        row.Cards!.Add(new RemoteWorkCard
        {
            Id = id,
            Kind = RemoteProtocol.WorkCardKinds.Fold,
            Label = Clip(summary.Label),
            IsOpen = summary.IsAutoExpanded,
            HasFailures = summary.HasFailures,
            DetailVersion = Shorten(covered),
        });
        return row;
    }

    // ── Cards ───────────────────────────────────────────────────────────────

    /// <param name="id">The item's <see cref="Exchange.CardIdOf"/>, which only work has.</param>
    private static RemoteWorkCard ToCard(TranscriptItem item, string id, Exchange exchange)
    {
        var card = item switch
        {
            ReasoningItem reasoning => new RemoteWorkCard
            {
                Kind = RemoteProtocol.WorkCardKinds.Reasoning,
                // Named by its first line from the start: one still being written is open on the desktop, which hides it.
                Meta = ReasoningItem.SummarizeReasoning(reasoning.Content, fromEnd: false),
                IsActive = reasoning.IsActive,
                IsOpen = reasoning.IsExpanded,
            },
            SingleToolItem single => new RemoteWorkCard
            {
                Kind = RemoteProtocol.WorkCardKinds.Step,
                Label = single.Label,
                Meta = single.Meta,
                Icon = single.IconKey,
                HasFailures = single.HasError,
                EditedFile = EditedBy(single.Inner),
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
                IsOpen = group.IsExpanded,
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
                Kind = RemoteProtocol.WorkCardKinds.Agent,
                IsActive = agent.IsActive,
                HasFailures = agent.IsFailed,
                Agents = [ToRun(agent)],
            },
            SubagentGroupItem agents => new RemoteWorkCard
            {
                Kind = RemoteProtocol.WorkCardKinds.Agents,
                Label = agents.HeaderLabel,
                Meta = agents.Meta,
                IsActive = agents.IsActive,
                IsOpen = agents.IsExpanded,
                HasFailures = agents.HasFailed,
                Progress = agents.HasProgressValue ? Math.Round(agents.ProgressValue, 1) : null,
                Agents = agents.Subagents.Take(RemoteProtocol.WorkStepCountLimit).Select(ToRun).ToList(),
            },
            SkillLoadedItem skill => new RemoteWorkCard
            {
                Kind = RemoteProtocol.WorkCardKinds.Skill,
                Label = skill.Chip.Name,
                Meta = skill.Chip.Description,
            },
            LinkedChatItem chat => new RemoteWorkCard
            {
                Kind = RemoteProtocol.WorkCardKinds.Chat,
                Label = chat.Chip.Title,
                ChatId = chat.Chip.ChatId,
            },
            _ => throw new ArgumentException($"{item.GetType().Name} is no work.", nameof(item)),
        };
        card.Id = id;
        card.Label = Clip(card.Label);
        card.Meta = Clip(card.Meta);
        card.DetailVersion = VersionOf(item, exchange);
        return card;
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

    /// <summary>
    /// What agents at work can change among a phone's rows, as one number: their own lines, and what they put beside them,
    /// such as a file they announce.
    /// </summary>
    internal static int AgentRowsOf(IEnumerable<TranscriptTurn> turns)
    {
        var rows = new HashCode();
        foreach (var item in turns.Where(static turn => turn.HistorySegment is null).SelectMany(static turn => turn.Items))
        {
            rows.Add(item.StableId);
            IEnumerable<SubagentToolCallItem> agents = item switch
            {
                SubagentToolCallItem agent => [agent],
                SubagentGroupItem group => group.Subagents,
                _ => []
            };
            foreach (var agent in agents)
                rows.Add((agent.StableId, agent.DisplayName, agent.Title, agent.Status, agent.StatusText));
        }
        return rows.ToHashCode();
    }

    internal static RemoteAgentRun ToRun(SubagentToolCallItem agent) => new()
    {
        Id = agent.StableId,
        Name = Clip(agent.DisplayName) ?? "",
        Title = Clip(agent.Title) ?? "",
        Initial = agent.Initial,
        Accent = agent.AccentIndex,
        Status = agent.IsCompleted ? null : agent.Status.ToString(),
        StatusText = agent.StatusText,
        DurationMs = agent.DurationMs > 0 && !agent.IsActive ? agent.DurationMs : null,
        StartedAt = agent.IsActive ? agent.StartedAt : null,
    };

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
                step.EditedFile = EditedBy(tool);
                break;

            case TerminalPreviewItem terminal:
                step.Name = terminal.ToolName;
                step.IsInBackground = terminal.IsRunningInBackground;
                step.IsOpen = terminal.IsExpanded;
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

    private static string? EditedBy(ToolCallItemBase call) =>
        call is ToolCallItem { HasDiff: true, DiffFilePath: { } path } ? Clip(ToolDisplayHelper.GetDisplayFileName(path)) : null;

    private static RemoteWorkStep ToStep(SubagentToolCallItem agent, Exchange exchange, StepDetail detail)
    {
        var step = new RemoteWorkStep
        {
            Id = agent.StableId,
            Name = Clip(agent.Title),
            Detail = Clip(agent.AgentSubtitle),
            Icon = TranscriptIcons.Agent,
        };
        SetProgress(step, agent.Status, agent.DurationMs, agent.StartedAt);
        // What it was asked, and its answer or why it failed. Its own steps stay on the PC.
        var launch = exchange.CallOf(agent.ToolCallId);
        step.Parameters = Take(step, agent.Prompt
            ?? ToolDisplayHelper.FormatToolArgsFriendly(launch?.ToolName ?? "task", launch?.Content, null), detail);
        step.Result = Take(step, agent.ErrorText ?? (agent.IsActive ? null : LastWordsOf(agent)), detail);
        if (detail == StepDetail.Whole)
        {
            step.Agent = ToRun(agent);
            step.Agent.Model = Clip(agent.ModelDisplayName);
            step.Agent.Facts = agent.HasRunMeta ? agent.RunMetaText : null;
        }

        return step;
    }

    /// <summary>What it was still writing when it ended, or else its last finished message, which moves to its log.</summary>
    private static string? LastWordsOf(SubagentToolCallItem agent) => !string.IsNullOrWhiteSpace(agent.TranscriptText)
        ? agent.TranscriptText
        : agent.RunEntries.LastOrDefault(static entry => entry.Kind == SubagentRunEntryKind.Assistant).Text;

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

    // ── What grows while Lumi works ─────────────────────────────────────────

    /// <summary>
    /// The card of a thought being written and what it says so far. As in the transcript, it goes on from the
    /// thoughts right before it.
    /// </summary>
    public static (string CardId, string Text) ThoughtOf(IList<ChatMessageViewModel> messages, ChatMessageViewModel message)
    {
        var end = messages.Count - 1;
        while (end > 0 && !ReferenceEquals(messages[end], message))
            end--;
        var start = end;
        while (start > 0 && messages[start - 1].Role == "reasoning")
            start--;

        var parts = messages.Skip(start).Take(end - start + 1).Select(static part => part.Content)
            .Where(static part => !string.IsNullOrWhiteSpace(part));
        return (messages[start].Message.Id.ToString("N"),
            RemoteProtocol.TruncateForMobile(string.Join("\n\n", parts), RemoteProtocol.MobileReasoningTextLimit) ?? "");
    }

    /// <summary>The step of a command, as <see cref="TranscriptBuilder"/> names it, and what it printed so far.</summary>
    public static (string StepId, string Output) ConsoleOf(ChatMessage command) =>
        ($"terminal:{command.ToolCallId}", command.ToolOutput ?? "");

    /// <summary>
    /// What a console shows of a long output: the end of it. It goes on from what the console has
    /// (<paramref name="shown"/>) until that is twice as long as need be, so a line travels once or twice instead of
    /// each new one bringing the whole end along.
    /// </summary>
    public static string EndOf(string output, string? shown)
    {
        const int limit = RemoteProtocol.WorkConsoleTextLimit;
        if (output.Length <= limit)
            return output;

        var start = string.IsNullOrEmpty(shown) ? -1 : output.IndexOf(shown, StringComparison.Ordinal);
        return start >= 0 && output.Length - start <= 2 * limit ? output[start..] : LastOf(output, limit)!;
    }

    // ── Text and versions ───────────────────────────────────────────────────

    internal static string? Clip(string? text, int limit = RemoteProtocol.WorkCardTextLimit)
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
            hash.Add(reasoning.IsActive ? -1L : reasoning.Content.Length);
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

        return Shorten(hash);
    }

    /// <summary>Short on the wire: a version only has to differ from the one before it.</summary>
    private static long Shorten(RemoteContentHash hash) => (long)(hash.Value & uint.MaxValue);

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
            TerminalPreviewItem { Status: StrataAiToolCallStatus.InProgress } or TerminalPreviewItem { IsRunningInBackground: true } => 0,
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

        /// <summary>
        /// The id of an item's card: that of its first message, which a chip shares with the step it came from. Null for
        /// an item that isn't work.
        /// </summary>
        public string? CardIdOf(TranscriptItem item) =>
            FirstMessageOf(item) is not { } id ? null : item is IChipRow ? ChipPrefix + id : id;

        private string? FirstMessageOf(TranscriptItem item)
        {
            if (item is ReasoningItem reasoning)
                return reasoning.MessageId.ToString("N");

            var named = item switch
            {
                // Not by what named the group, which may be no step: one step left of it is a card of its own.
                ToolGroupItem { ToolCalls: [var first, ..] } => first.StableId,
                ToolGroupItem or SubagentToolCallItem or IChipRow => item.StableId,
                SingleToolItem single => single.Inner.StableId,
                SubagentGroupItem { Subagents: [var first, ..] } => first.StableId,
                _ => null,
            };

            return MessageNamed(named);
        }

        /// <summary>The builder names an item after its first call, behind what it is: "terminal:&lt;call&gt;", "todo:tool-group:&lt;call&gt;".</summary>
        private string? MessageNamed(string? name)
        {
            while (name is not null)
            {
                if (_calls.TryGetValue(name, out var message))
                    return message.Id.ToString("N");

                var colon = name.IndexOf(':');
                name = colon < 0 ? null : name[(colon + 1)..];
            }

            return null;
        }

        /// <summary>Every message an item shows: each step of a card, each agent of a group.</summary>
        public IEnumerable<string?> MessagesOf(TranscriptItem item) => item switch
        {
            ToolGroupItem group => group.ToolCalls.Select(call => MessageNamed(call.StableId)),
            SubagentGroupItem agents => agents.Subagents.Select(agent => MessageNamed(agent.StableId)),
            _ => [RowIdOf(item)],
        };

        /// <summary>The message an item's row starts with. Null for what has no row on a phone.</summary>
        public string? RowIdOf(TranscriptItem item) => FirstMessageOf(item) ?? MessageIdOf(item);

        private string? MessageIdOf(TranscriptItem item) => item switch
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

/// <summary>
/// The skills a transcript showed so far. As on the desktop, each shows once: with the message that first used it, or
/// where Lumi loaded it.
/// </summary>
internal sealed class ShownSkills
{
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private bool _isInQuietJobRun;

    public IReadOnlyCollection<string> Names => _names;

    /// <summary>The skills a message shows of its own. Messages are taken in their order.</summary>
    public List<RemoteMessageSkill>? Take(ChatMessage message)
    {
        if (message.Role == "user")
            _isInQuietJobRun = ChatRunVisibility.IsQuiet(message.Run);
        if (_isInQuietJobRun)
            return null;

        // One Lumi loads is a chip among its work (RemoteProtocol.WorkCardKinds.Skill).
        if (message.ToolName == "fetch_skill" && ToolDisplayHelper.ExtractJsonField(message.Content, "name") is { Length: > 0 } loaded)
            _names.Add(loaded);

        List<RemoteMessageSkill>? skills = null;
        foreach (var skill in message.ActiveSkills)
            if (_names.Add(skill.Name))
                (skills ??= []).Add(new RemoteMessageSkill(
                    skill.Name,
                    RemoteWorkCards.Clip(Localization.Loc.GetBuiltInDescription(skill.Name, skill.Description))));
        return skills;
    }
}
