using System;
using System.Collections.Generic;
using Lumi.Models;
using Lumi.Services.Storage;

namespace Lumi.Services;

/// <summary>Only a turn's opening message is needed to group and label activity.</summary>
internal readonly record struct ChatRunEntry(Guid Id, string Role, ChatRunRecord? Run, DateTimeOffset Timestamp);

/// <summary>
/// Where an exchange starts in a transcript: its user message's position, id and job run, and its
/// storage sequence when it was read from the chat database (0 otherwise).
/// </summary>
internal readonly record struct ExchangeStart(int Position, Guid Id, ChatRunRecord? Run, long Seq = 0);

/// <summary>Exchange starts read back from a point in a stored transcript, and the sequence-index rows the read walked.</summary>
internal readonly record struct ExchangeStartBatch(List<ExchangeStart> Starts, int RowsRead);

/// <summary>
/// A status line or activity summary at the latest wake of a streak of runs.
/// </summary>
/// <param name="Status">The status the run reported; while it is checking, the one before it, if any.</param>
/// <param name="At">When the run was decided, or started while it is checking.</param>
/// <param name="IsPending">The run is still checking.</param>
/// <param name="RunCount">The runs the row stands for: itself and those it replaced.</param>
/// <param name="FirstWakeId">The wake of the first run it stands for.</param>
internal sealed record ChatRunRow(Guid SourceId, string? Status, DateTimeOffset At, bool IsPending, int RunCount, Guid FirstWakeId = default);

/// <summary>
/// The one rule for how background turns show, which every reader of a transcript applies — the
/// chat's transcript and history, previews, the Workspace, search and remote clients:
/// <list type="bullet">
/// <item>A run whose outcome is not notified (still checking, or quiet) is a quiet run. Its exchange —
/// the wake and everything up to the next user message — shows nothing of its own: no preview, unread
/// mark, Workspace entry or reply.</item>
/// <item>A quiet status-line run shows as its job's status row, unless a later quiet run of the same
/// job comes before the next exchange that shows: consecutive quiet checks are one row, showing the
/// latest. An exchange that shows ends the streak, and its row stays as the record.</item>
/// <item>A quiet silent run shows nothing at all; the Jobs page has its status.</item>
/// <item>An activity has a row even when it notifies. Below it only what reaches the user shows
/// (<see cref="ReachesUser"/>), which makes the update notified and ends the streak.</item>
/// </list>
/// Everything this reads is kept on the wake message, not the live source.
/// </summary>
internal static class ChatRunVisibility
{
    internal const int MaxStatusLength = 200;

    public static string NormalizeStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return "";

        var normalized = string.Join(' ', status.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= MaxStatusLength
            ? normalized
            : normalized[..(MaxStatusLength - 1)] + "…";
    }

    /// <summary>True for a run that has not notified the user: still checking, or ended without news.</summary>
    public static bool IsQuiet(ChatRunRecord? run)
        => run is not null && run.Outcome != JobRunOutcomes.Notified;

    /// <summary>True for the wake message of a quiet run.</summary>
    public static bool IsQuietWake(ChatMessage message)
        => message.Role == "user" && IsQuiet(message.Run);

    /// <summary>
    /// What an internal turn tells, asks or shares with the user, and failures. The rest stays in its row.
    /// </summary>
    public static bool ReachesUser(ChatMessage message) => message is { ToolName: "manage_chats", LinkedChatId: not null }
        || ReachesUser(message.Role, message.IsProgress == true, message.Content, message.ToolName, message.EmbeddedApp is not null);

    internal static bool ReachesUser(string role, bool progress, string? text, string? tool, bool hasApp) => role switch
    {
        "assistant" => !progress && !MyLumi.CompanionText.IsSilence(text),
        "tool" when tool == MyLumi.CompanionText.SendMessageTool =>
            !MyLumi.CompanionText.IsSilence(MyLumi.CompanionText.ReadSendMessageText(text)),
        "tool" => tool is "ask_question" or "ask_input" or "announce_file" || hasApp,
        "error" => true,
        _ => false
    };

    /// <summary>
    /// Marks the messages of quiet runs: each quiet run's wake and everything after it, up to the next
    /// user message. A status row is drawn for the wake from <see cref="Rows"/>; nothing else of them shows.
    /// </summary>
    public static bool[] QuietMask<T>(IReadOnlyList<T> items, Func<T, string> role, Func<T, ChatRunRecord?> run)
    {
        var mask = new bool[items.Count];
        var quiet = false;
        for (var index = 0; index < items.Count; index++)
        {
            if (role(items[index]) == "user")
                quiet = IsQuiet(run(items[index]));
            mask[index] = quiet && role(items[index]) != "error";
        }

        return mask;
    }

    /// <summary>Messages of quiet runs, and the parts of activities kept inside their rows.</summary>
    public static bool[] QuietMask(IReadOnlyList<ChatMessage> messages)
    {
        var mask = new bool[messages.Count];
        ChatRunRecord? run = null;
        for (var index = 0; index < mask.Length; index++)
        {
            if (messages[index].Role == "user")
                run = messages[index].Run;
            mask[index] = IsHidden(run, messages[index]);
        }

        return mask;
    }

    // A rejected inbox input goes back to the queue. Its error can follow an unrelated, quiet exchange.
    public static bool IsHidden(ChatRunRecord? run, ChatMessage message) =>
        message.Role != "error" && (IsQuiet(run) || run is ChatActivity && !ReachesUser(message));

    /// <summary>
    /// The status rows among <paramref name="entries"/> (a chat's messages in order, or its user
    /// messages), by wake message id. Only user entries matter; others are skipped.
    /// </summary>
    public static Dictionary<Guid, ChatRunRow> Rows(IEnumerable<ChatRunEntry> entries, bool companion = false)
    {
        var rows = new Dictionary<Guid, ChatRunRow>();
        // Each job's row in the current streak: the quiet runs since the last exchange that showed.
        var streak = new Dictionary<(string? Kind, Guid Id), (Guid WakeId, ChatRunRow Row)>();
        foreach (var entry in entries)
        {
            if (entry.Role != "user")
                continue;

            var quiet = IsQuiet(entry.Run);
            if (!quiet && entry.Run is not ChatActivity)
            {
                streak.Clear();
                continue;
            }

            var run = entry.Run!;
            if (run is JobRunRecord jobRun && (companion || !jobRun.IsStatusLine))
                continue;

            var job = run as JobRunRecord;
            var activity = run as ChatActivity;
            var key = (activity?.Kind, Id: job?.JobId ?? activity?.GroupKey ?? entry.Id);
            var pending = run.Outcome == JobRunOutcomes.Pending;
            var count = 1 + (activity?.AdditionalInputCount ?? 0);
            var first = entry.Id;
            string? status = string.IsNullOrEmpty(job?.Status) ? null : job.Status;
            if (streak.TryGetValue(key, out var earlier))
            {
                rows.Remove(earlier.WakeId);
                count += earlier.Row.RunCount;
                first = earlier.Row.FirstWakeId;
                status ??= earlier.Row.Status;
            }

            var row = new ChatRunRow(key.Id, status, pending ? entry.Timestamp : run.CheckedAt ?? entry.Timestamp, pending, count, first);
            rows[entry.Id] = row;
            // What Lumi tells the user after an update shows below its row, so the next update starts another.
            if (quiet)
                streak[key] = (entry.Id, row);
            else
                streak.Clear();
        }

        return rows;
    }

    public static IEnumerable<ChatRunEntry> Entries(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Role == "user")
                yield return new ChatRunEntry(message.Id, message.Role, message.Run, message.Timestamp);
        }
    }

    public static IEnumerable<ChatRunEntry> Entries(IEnumerable<ChatOutlineEntry> outline)
    {
        foreach (var entry in outline)
        {
            if (entry.Role == "user")
                yield return new ChatRunEntry(entry.Id, entry.Role, entry.Run, entry.Timestamp);
        }
    }

    /// <summary>
    /// Settles runs a closed or crashed app left checking: a run no one is deciding any more is
    /// notified, so its exchange shows. Returns true when a message changed.
    /// </summary>
    public static bool SettleInterrupted(IEnumerable<ChatMessage> messages)
    {
        var changed = false;
        foreach (var message in messages)
        {
            if (message.Run is { Outcome: JobRunOutcomes.Pending } run)
            {
                if (run is ChatActivity activity)
                    message.Activity = activity with { Outcome = JobRunOutcomes.Notified };
                else if (run is JobRunRecord job)
                    message.JobRun = job with { Outcome = JobRunOutcomes.Notified };
                changed = true;
            }
        }

        return changed;
    }
}
