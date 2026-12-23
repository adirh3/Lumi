using Lumi.Remote.Protocol;
using Lumi.Services;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>A turn as the phone lists it: each card a row of its own, what folds, and the files it changed.</summary>
internal sealed record TurnRows(
    IReadOnlyList<(RemoteTranscriptItem Row, string? FoldId)> Rows,
    IReadOnlyList<RemoteWorkFold> Folds,
    IReadOnlyList<RemoteFileChange> FileChanges,
    int FileChangeCount)
{
    public static TurnRows Of(RemoteTranscriptTurn turn)
    {
        if (turn.Folds is not { } folds)
            return WorkWithoutCards.RowsOf(turn);

        var rows = new List<(RemoteTranscriptItem, string?)>(turn.Items.Count);
        foreach (var item in turn.Items)
        {
            if (item.Cards is not { } cards)
                rows.Add((item, item.FoldId));
            else
                rows.AddRange(cards.Select(card => (RowOf(card), item.FoldId)));
        }

        return new TurnRows(rows, folds, turn.FileChanges ?? [], turn.FileChangeCount);
    }

    public static RemoteTranscriptItem RowOf(RemoteWorkCard card) =>
        new() { Id = card.Id, Kind = RemoteProtocol.ItemKinds.Activity, Cards = [card] };
}

/// <summary>
/// Work from a PC that sends no cards (Lumi 1.2 and earlier) but one row for each stretch of it. Each reads as one
/// card, folded as those PCs' own transcripts folded it, so everything past this point knows only cards.
/// </summary>
internal static class WorkWithoutCards
{
    public static TurnRows RowsOf(RemoteTranscriptTurn turn)
    {
        var folded = FoldedRows(turn);
        var fold = folded.Count == 0 ? null : FoldOver(turn, folded);
        var rows = turn.Items
            .Select((item, index) => (
                item.Kind == RemoteProtocol.ItemKinds.Activity ? TurnRows.RowOf(CardOf(item)) : item,
                folded.Contains(index) ? fold!.Id : null))
            .ToList();
        // As with cards, the files a turn changed are listed once it ends.
        var files = turn.FinalAnswerId is not null || turn.IsSettled == true
            ? turn.Items.SelectMany(static item => item.FileChanges ?? []).ToList()
            : [];
        return new TurnRows(rows, fold is null ? [] : [fold], files, files.Count);
    }

    /// <summary>The steps such a PC reports, as a card lists them.</summary>
    public static RemoteActivityDetails WithSteps(RemoteActivityDetails details)
    {
        if (details.Steps is null && details.Text is null)
        {
            details.Steps = details.Tools.Select(static tool => new RemoteWorkStep
            {
                Id = tool.Id,
                Name = string.IsNullOrWhiteSpace(tool.DisplayName) ? tool.Name : tool.DisplayName,
                Icon = tool.Icon,
                Status = tool.Status == "Completed" ? null : tool.Status,
                DurationMs = tool.DurationMs,
                Parameters = string.IsNullOrWhiteSpace(tool.Input) ? null : $"```\n{tool.Input}\n```",
                Result = string.IsNullOrWhiteSpace(tool.Output) ? null : tool.Output
            }).ToList();
        }

        return details;
    }

    private static RemoteWorkCard CardOf(RemoteTranscriptItem item)
    {
        var isActive = item.Status == "InProgress";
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
                // Work without steps is the model thinking, which the PC names.
                : item.ActionCount is null or <= 0 && !string.IsNullOrWhiteSpace(item.Label) ? item.Label
                : duration.Length > 0 ? Strings.Get("WorkForDuration", outcome, duration)
                : outcome,
            Meta = ActionsOf(item.ActionCount ?? 0),
            Icon = item.Icon ?? TranscriptIcons.Mixed,
            IsActive = isActive,
            HasFailures = item.Status == "Failed",
            DetailVersion = item.DetailVersion ?? 0
        };
    }

    private static RemoteWorkFold FoldOver(RemoteTranscriptTurn turn, HashSet<int> folded)
    {
        var work = folded.Select(index => turn.Items[index]).ToList();
        var duration = FormatDuration(turn.WorkDurationMs);
        var label = duration.Length > 0 ? Strings.Get("WorkedForDuration", duration) : Strings.Get("Worked");
        var actions = ActionsOf(work.Sum(static item => Math.Max(0, item.ActionCount ?? 0)));
        return new RemoteWorkFold
        {
            Id = $"work-{turn.Items[folded.Min()].Id}",
            Label = actions is null ? label : $"{label} · {actions}",
            HasFailures = work.Exists(static item => item.Kind == RemoteProtocol.ItemKinds.Activity && item.Status == "Failed")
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

    private static string FormatDuration(double? milliseconds)
    {
        if (milliseconds is null or <= 0)
            return "";

        var seconds = Math.Max(1, (int)Math.Round(milliseconds.Value / 1000));
        return seconds < 60
            ? Strings.Get("DurationSeconds", seconds)
            : Strings.Get("DurationMinutesSeconds", seconds / 60, seconds % 60);
    }
}