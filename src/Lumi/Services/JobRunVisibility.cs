using System;
using System.Collections.Generic;
using Lumi.Models;
using Lumi.Services.Storage;

namespace Lumi.Services;

/// <summary>A user message's place among a chat's job runs: what the visibility rule reads of it.</summary>
internal readonly record struct JobRunEntry(Guid Id, string Role, JobRunRecord? Run, DateTimeOffset Timestamp);

/// <summary>
/// Where an exchange starts in a transcript: its user message's position, id and job run, and its
/// storage sequence when it was read from the chat database (0 otherwise).
/// </summary>
internal readonly record struct ExchangeStart(int Position, Guid Id, JobRunRecord? Run, long Seq = 0);

/// <summary>Exchange starts read back from a point in a stored transcript, and the sequence-index rows the read walked.</summary>
internal readonly record struct ExchangeStartBatch(List<ExchangeStart> Starts, int RowsRead);

/// <summary>
/// A job's status line in a chat, or a Factory's worker updates: the latest of a streak of runs, shown where its wake is.
/// </summary>
/// <param name="Status">The status the run reported; while it is checking, the one before it, if any.</param>
/// <param name="At">When the run was decided, or started while it is checking.</param>
/// <param name="IsPending">The run is still checking.</param>
/// <param name="RunCount">The runs the row stands for: itself and those it replaced.</param>
/// <param name="FirstWakeId">The wake of the first run it stands for.</param>
internal sealed record JobRunRow(Guid JobId, string? Status, DateTimeOffset At, bool IsPending, int RunCount, Guid FirstWakeId = default);

/// <summary>
/// The one rule for how quiet-delivery job runs show, which every reader of a transcript applies — the
/// chat's transcript and history, previews, the Workspace, search and remote clients:
/// <list type="bullet">
/// <item>A run whose outcome is not notified (still checking, or quiet) is a quiet run. Its exchange —
/// the wake and everything up to the next user message — shows nothing of its own: no preview, unread
/// mark, Workspace entry or reply.</item>
/// <item>A quiet status-line run shows as its job's status row, unless a later quiet run of the same
/// job comes before the next exchange that shows: consecutive quiet checks are one row, showing the
/// latest. An exchange that shows ends the streak, and its row stays as the record.</item>
/// <item>A quiet silent run shows nothing at all; the Jobs page has its status.</item>
/// <item>A worker update, a turn that a Factory's worker started by writing to its manager, always shows as the Factory's
/// one row for consecutive updates, whatever came of it. Below the row only what reaches the user shows
/// (<see cref="ReachesUser"/>), which makes the update notified and ends the streak.</item>
/// </list>
/// Everything this reads is kept on the wake message (<see cref="ChatMessage.JobRun"/>), never the job.
/// </summary>
internal static class JobRunVisibility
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
    public static bool IsQuiet(JobRunRecord? run)
        => run is not null && run.Outcome != JobRunOutcomes.Notified;

    /// <summary>True for the wake message of a quiet run.</summary>
    public static bool IsQuietWake(ChatMessage message)
        => message.Role == "user" && IsQuiet(message.JobRun);

    /// <summary>
    /// Whether a message of a worker update is for the user: what Lumi told or asked them, or shared with them, and a
    /// failure. The rest, the worker's message and what Lumi did about it, stays in the row.
    /// </summary>
    public static bool ReachesUser(ChatMessage message) => message.Role switch
    {
        "assistant" => message.IsProgress != true && !MyLumi.CompanionText.IsSilence(message.Content),
        "tool" => message.ToolName is "ask_question" or "ask_input" or "announce_file" || message.EmbeddedApp is not null,
        "error" => true,
        _ => false
    };

    /// <summary>
    /// Marks the messages of quiet runs: each quiet run's wake and everything after it, up to the next
    /// user message. A status row is drawn for the wake from <see cref="Rows"/>; nothing else of them shows.
    /// </summary>
    public static bool[] QuietMask<T>(IReadOnlyList<T> items, Func<T, string> role, Func<T, JobRunRecord?> run)
    {
        var mask = new bool[items.Count];
        var quiet = false;
        for (var index = 0; index < items.Count; index++)
        {
            if (role(items[index]) == "user")
                quiet = IsQuiet(run(items[index]));
            mask[index] = quiet;
        }

        return mask;
    }

    /// <summary>Marks the messages that don't show themselves: those of quiet runs, and what a worker update keeps in its row.</summary>
    public static bool[] QuietMask(IReadOnlyList<ChatMessage> messages)
    {
        var mask = QuietMask(messages, static message => message.Role, static message => message.JobRun);
        var inWorkerUpdate = false;
        for (var index = 0; index < mask.Length; index++)
        {
            if (messages[index].Role == "user")
                inWorkerUpdate = messages[index].JobRun is { IsWorkerUpdate: true };
            mask[index] |= inWorkerUpdate && !ReachesUser(messages[index]);
        }

        return mask;
    }

    /// <summary>
    /// The status rows among <paramref name="entries"/> (a chat's messages in order, or its user
    /// messages), by wake message id. Only user entries matter; others are skipped.
    /// </summary>
    public static Dictionary<Guid, JobRunRow> Rows(IEnumerable<JobRunEntry> entries)
    {
        var rows = new Dictionary<Guid, JobRunRow>();
        // Each job's row in the current streak: the quiet runs since the last exchange that showed.
        var streak = new Dictionary<Guid, (Guid WakeId, JobRunRow Row)>();
        foreach (var entry in entries)
        {
            if (entry.Role != "user")
                continue;

            var quiet = IsQuiet(entry.Run);
            if (!quiet && entry.Run is not { IsWorkerUpdate: true })
            {
                streak.Clear();
                continue;
            }

            var run = entry.Run!;
            if (run is { IsStatusLine: false, IsWorkerUpdate: false })
                continue;

            var pending = run.Outcome == JobRunOutcomes.Pending;
            var count = 1 + run.AdditionalReportCount;
            var first = entry.Id;
            string? status = string.IsNullOrEmpty(run.Status) ? null : run.Status;
            if (streak.TryGetValue(run.JobId, out var earlier))
            {
                rows.Remove(earlier.WakeId);
                count += earlier.Row.RunCount;
                first = earlier.Row.FirstWakeId;
                status ??= earlier.Row.Status;
            }

            var row = new JobRunRow(run.JobId, status, pending ? entry.Timestamp : run.CheckedAt ?? entry.Timestamp, pending, count, first);
            rows[entry.Id] = row;
            // What Lumi tells the user after an update shows below its row, so the next update starts another.
            if (quiet)
                streak[run.JobId] = (entry.Id, row);
            else
                streak.Clear();
        }

        return rows;
    }

    public static IEnumerable<JobRunEntry> Entries(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Role == "user")
                yield return new JobRunEntry(message.Id, message.Role, message.JobRun, message.Timestamp);
        }
    }

    public static IEnumerable<JobRunEntry> Entries(IEnumerable<ChatOutlineEntry> outline)
    {
        foreach (var entry in outline)
        {
            if (entry.Role == "user")
                yield return new JobRunEntry(entry.Id, entry.Role, entry.JobRun, entry.Timestamp);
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
            if (message.JobRun is { Outcome: JobRunOutcomes.Pending } run)
            {
                message.JobRun = run with { Outcome = JobRunOutcomes.Notified };
                changed = true;
            }
        }

        return changed;
    }
}
