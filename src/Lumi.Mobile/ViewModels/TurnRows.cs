using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>A turn as the phone lists it: each card a row of its own, and the files it changed.</summary>
/// <param name="FilesId">What the PC finds the files by (<see cref="RemoteTranscriptTurn.FileChangesId"/>).</param>
/// <param name="Fold">What the phone itself folded: for a PC without cards, or of a long reply.</param>
internal sealed record TurnRows(
    IReadOnlyList<RemoteTranscriptItem> Rows,
    IReadOnlyList<RemoteFileChange> FileChanges,
    int FileChangeCount,
    string? FilesId = null,
    TurnFold? Fold = null)
{
    public static TurnRows Of(RemoteTranscriptTurn turn) => turn.HasWorkCards
        ? new(turn.Items.SelectMany(RowsOf).ToList(), turn.FileChanges ?? [], turn.FileChangeCount, turn.FileChangesId)
        : WorkWithoutCards.RowsOf(turn);

    /// <summary>
    /// Folds the work before the latest rows of a reply Lumi has been at for long, as the PC folds it once it ends. Such a
    /// reply has a thousand rows, and a phone takes some ten milliseconds to lay out each: opening its chat would leave
    /// the last thing shown on screen for many seconds.
    /// </summary>
    /// <param name="latest">How many rows stay in view at least. Twice as many can, so that not every step moves one.</param>
    /// <param name="through">The last row that folded so far, and by now.</param>
    /// <param name="isReadBack">The user reads what came before, so nothing more folds away under them.</param>
    public TurnRows WithEarlierFolded(int latest, ref string? through, bool isReadBack)
    {
        var last = through;
        var end = last is null || Fold is not null ? 0 : Rows.ToList().FindIndex(row => row.Id == last) + 1;
        if (Fold is null && !isReadBack && Rows.Count - end >= 2 * latest)
            end = Rows.Count - latest;
        through = end > 0 ? Rows[end - 1].Id : null;

        var folded = Rows.Take(end).Where(CanFold).ToList();
        if (folded.Count < 2)
            return this;
        var line = RowOf(new RemoteWorkCard
        {
            Id = $"earlier-{Rows[0].Id}",
            Kind = RemoteProtocol.WorkCardKinds.Fold,
            Label = Strings.Get("EarlierSteps"),
            HasFailures = folded.Exists(static row => row.Cards is [{ HasFailures: true }]),
            DetailVersion = folded.Count
        });
        var shown = Rows.Where((row, index) => index >= end || !CanFold(row)).ToList();
        shown.Insert(Rows.TakeWhile(row => !CanFold(row)).Count(), line);
        return this with { Rows = shown, Fold = new TurnFold(line.Cards![0].Id, folded) };

        // Questions, errors, files, parts of the answer and work still going on stay in view.
        static bool CanFold(RemoteTranscriptItem row) => row is { Cards: [{ IsActive: false }] }
            or { Kind: RemoteProtocol.ItemKinds.Assistant, IsProgress: not false, IsStreaming: false };
    }

    public static RemoteTranscriptItem RowOf(RemoteWorkCard card) =>
        new() { Id = card.Id, Kind = RemoteProtocol.ItemKinds.Activity, Cards = [card] };

    public static IEnumerable<RemoteTranscriptItem> RowsOf(RemoteTranscriptItem item) =>
        item.Cards is { } cards ? cards.Select(RowOf) : [item];
}

/// <summary>The rows behind one "Worked for" line, by the id of its card.</summary>
internal sealed record TurnFold(string Id, List<RemoteTranscriptItem> Rows);

/// <summary>
/// Work from a PC that sends no cards (Lumi 1.2 and earlier) but one row for each stretch of it. Each reads as one
/// card, folded as those PCs' own transcripts folded it, so everything past this point knows only cards.
/// </summary>
internal static class WorkWithoutCards
{
    public static TurnRows RowsOf(RemoteTranscriptTurn turn)
    {
        var folded = FoldedRows(turn);
        var rows = turn.Items
            .Select(static item => item.Kind == RemoteProtocol.ItemKinds.Activity ? TurnRows.RowOf(CardOf(item)) : item)
            .ToList();
        // As with cards, the files a turn changed are listed once it ends.
        var files = turn.FinalAnswerId is not null || turn.IsSettled == true
            ? turn.Items.SelectMany(static item => item.FileChanges ?? []).ToList()
            : [];
        if (folded.Count == 0)
            return new TurnRows(rows, files, files.Count);

        var line = FoldOver(turn, folded);
        var shown = rows.Where((_, index) => !folded.Contains(index)).ToList();
        shown.Insert(folded.Min(), TurnRows.RowOf(line));
        return new TurnRows(shown, files, files.Count, Fold: new TurnFold(line.Id, rows.Where((_, index) => folded.Contains(index)).ToList()));
    }

    /// <summary>The steps such a PC reports, as a card lists them.</summary>
    public static RemoteActivityDetails WithSteps(RemoteActivityDetails details)
    {
        if (details.Steps is null && details.Text is null)
        {
            // It tells the steps alone, so a stretch without any is thinking it keeps to itself.
            if (details.Tools.Count == 0)
                details.Text = Strings.Get("ThinkingNeedsUpdate");
            details.Steps = details.Tools.Select(tool => new RemoteWorkStep
            {
                Id = tool.Id,
                Name = string.IsNullOrWhiteSpace(tool.DisplayName) ? tool.Name : tool.DisplayName,
                Icon = tool.Icon,
                Status = tool.Status == "Completed" ? null : tool.Status,
                DurationMs = tool.DurationMs,
                HasMore = details.TechnicalDetailsDeferred && tool.Name != "omitted",
                Parameters = string.IsNullOrWhiteSpace(tool.Input) ? null : $"```\n{tool.Input}\n```",
                Result = string.IsNullOrWhiteSpace(tool.Output) ? null : tool.Output
            }).ToList();
        }

        return details;
    }

    private static RemoteWorkCard CardOf(RemoteTranscriptItem item)
    {
        var isActive = item.Status == "InProgress";
        // Work without steps is the model thinking.
        if (item is { ActionCount: null or <= 0, FileChanges: null or { Count: 0 }, Status: not ("Failed" or "Stopped") })
        {
            return new RemoteWorkCard
            {
                Id = item.ActivityId ?? item.Id,
                Kind = RemoteProtocol.WorkCardKinds.Reasoning,
                IsActive = isActive,
                DetailVersion = item.DetailVersion ?? 0
            };
        }

        var duration = FormatDuration(item.DurationMs);
        var outcome = item.Status switch
        {
            "Failed" => Strings.Get("FinishedWithIssue"),
            "Stopped" => Strings.Get("Stopped"),
            _ => Strings.Get("Worked")
        };
        return new RemoteWorkCard
        {
            Id = item.ActivityId ?? item.Id,
            Label = isActive ? item.Label ?? Strings.Get("WorkingDots")
                : duration.Length > 0 ? Strings.Get("WorkForDuration", outcome, duration)
                : outcome,
            Meta = ActionsOf(item.ActionCount ?? 0),
            Icon = item.Icon ?? TranscriptIcons.Mixed,
            IsActive = isActive,
            HasFailures = item.Status == "Failed",
            DetailVersion = item.DetailVersion ?? 0
        };
    }

    private static RemoteWorkCard FoldOver(RemoteTranscriptTurn turn, HashSet<int> folded)
    {
        var work = folded.Select(index => turn.Items[index]).ToList();
        var duration = FormatDuration(turn.WorkDurationMs);
        var label = duration.Length > 0 ? Strings.Get("WorkedForDuration", duration) : Strings.Get("Worked");
        var actions = ActionsOf(work.Sum(static item => Math.Max(0, item.ActionCount ?? 0)));
        return new RemoteWorkCard
        {
            Id = $"work-{turn.Items[folded.Min()].Id}",
            Kind = RemoteProtocol.WorkCardKinds.Fold,
            Label = actions is null ? label : $"{label} · {actions}",
            HasFailures = work.Exists(static item => item.Kind == RemoteProtocol.ItemKinds.Activity && item.Status == "Failed"),
            // Work it still ran in the background folds once that ends.
            DetailVersion = folded.Count
        };
    }

    /// <summary>
    /// The rows before the final answer fold, except recorded answer parts, questions, errors, files and work still
    /// running. Without an answer, a turn Lumi is done with (steered, stopped or cut off) folds up to its last word.
    /// </summary>
    private static HashSet<int> FoldedRows(RemoteTranscriptTurn turn)
    {
        var folded = new HashSet<int>();
        var answer = turn.FinalAnswerId is { } id
            ? turn.Items.FindIndex(item => item.Id == id && item.Kind == RemoteProtocol.ItemKinds.Assistant && !item.IsStreaming)
            : -1;
        var end = answer >= 0 || turn.IsSettled != true
            ? answer
            : turn.Items.FindLastIndex(static item => item.Kind == RemoteProtocol.ItemKinds.Assistant
                && !item.IsStreaming && !string.IsNullOrWhiteSpace(item.Text));
        for (var index = 0; index < end; index++)
        {
            var item = turn.Items[index];
            if ((item.Kind == RemoteProtocol.ItemKinds.Activity
                 || item is { Kind: RemoteProtocol.ItemKinds.Assistant, IsProgress: not false })
                && item is { IsStreaming: false, Status: not "InProgress" })
            {
                folded.Add(index);
            }
        }

        // The thinking behind the answer can be recorded just after it; it folds with the work it ended.
        for (var index = answer + 1; answer >= 0 && index < turn.Items.Count; index++)
        {
            if (turn.Items[index] is { Kind: RemoteProtocol.ItemKinds.Activity, ActionCount: null or <= 0, Status: not "InProgress" })
                folded.Add(index);
        }

        // Without an answer, a lone step already reads as one line of its own.
        if (answer < 0 && folded.Count < 2)
            folded.Clear();
        return folded;
    }

    private static string? ActionsOf(int count) => count switch
    {
        <= 0 => null,
        1 => Strings.Get("ActionCountOne"),
        _ => Strings.Get("ActionCountMany", count)
    };

    private static string FormatDuration(double? milliseconds) =>
        milliseconds is > 0 and { } worked ? UIText.Duration(TimeSpan.FromMilliseconds(worked)) : "";
}