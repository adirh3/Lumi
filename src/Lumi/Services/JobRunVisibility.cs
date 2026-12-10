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
/// A job's status line in a chat: the latest of a streak of its quiet runs, shown where its wake is.
/// </summary>
/// <param name="Status">The status the run reported; while it is checking, the one before it, if any.</param>
/// <param name="At">When the run was decided, or started while it is checking.</param>
/// <param name="IsPending">The run is still checking.</param>
/// <param name="RunCount">The quiet runs the row stands for: itself and those it replaced.</param>
internal sealed record JobRunRow(Guid JobId, string? Status, DateTimeOffset At, bool IsPending, int RunCount);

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

    public static bool[] QuietMask(IReadOnlyList<ChatMessage> messages)
        => QuietMask(messages, static message => message.Role, static message => message.JobRun);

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

            if (!IsQuiet(entry.Run))
            {
                streak.Clear();
                continue;
            }

            var run = entry.Run!;
            if (!run.IsStatusLine)
                continue;

            var pending = run.Outcome == JobRunOutcomes.Pending;
            var count = 1;
            string? status = string.IsNullOrEmpty(run.Status) ? null : run.Status;
            if (streak.TryGetValue(run.JobId, out var earlier))
            {
                rows.Remove(earlier.WakeId);
                count += earlier.Row.RunCount;
                status ??= earlier.Row.Status;
            }

            var row = new JobRunRow(run.JobId, status, pending ? entry.Timestamp : run.CheckedAt ?? entry.Timestamp, pending, count);
            rows[entry.Id] = row;
            streak[run.JobId] = (entry.Id, row);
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
