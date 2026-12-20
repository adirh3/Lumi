#pragma warning disable GHCP001 // The SDK's history rewind API is experimental; Lumi uses it only here.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Lumi.Models;

namespace Lumi.Services;

/// <summary>What going back to before a turn could put back: the files the agent changed since.</summary>
/// <param name="IsBusy">True when work still running in the session keeps the files from being read now.</param>
internal sealed record RewindFilesPreview(IReadOnlyList<RewindFile> Files, bool IsBusy = false)
{
    public static readonly RewindFilesPreview None = new([]);

    /// <summary>The session the preview was read from.</summary>
    public string? SessionId { get; init; }

    /// <summary>The <c>user.message</c> event of the turn the preview went back to before.</summary>
    public string? TurnEventId { get; init; }
}

/// <summary>What going back did: whether the session's history was cut, and what happened to the files when they were asked for.</summary>
internal readonly record struct SessionRewindResult(bool HistoryRewound, RewindFilesOutcome? Files);

/// <summary>What going back to before a stopped turn found, by the ID its message was sent with.</summary>
internal enum StoppedTurnRewind
{
    /// <summary>The session never recorded the message, so there is nothing to go back past.</summary>
    Unrecorded,

    /// <summary>The session recorded the message and went back to before it.</summary>
    Rewound,

    /// <summary>The session's history couldn't be confirmed or rewound, and was left as it was.</summary>
    Unconfirmed,
}

/// <summary>
/// Going back to before one of a Copilot session's user turns, through the runtime's history API.
/// The session captures every file its agent changes (<see cref="SessionOptionsBase.EnableFileChangeTracking"/>,
/// from its first turn): going back can put those files back as they were, skipping any the person
/// changed since. The runtime owns the captures and the restore; this maps its answers onto Lumi's.
/// </summary>
internal static class SessionRewind
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly TimeSpan SettlePollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Finds the <c>user.message</c> event of the turn whose message was sent with <paramref name="clientTurnId"/>,
    /// once the session settles. Neither the send's nor Stop's acknowledgment says whether the session recorded
    /// the message. Copilot answers an abort only once a message it was taking in is recorded or dropped, and a
    /// message still on its way otherwise waits in the session's queue or starts a turn there: a settled session
    /// with no message carrying the ID never recorded it, which is confirmed with no event. A session not settled
    /// at the end of <paramref name="settleBudget"/>, or one that recorded the ID twice, confirms nothing.
    /// </summary>
    public static async Task<(bool Confirmed, string? EventId)> FindRecordedTurnAsync(
        CopilotSession session, string clientTurnId, TimeSpan settleBudget, CancellationToken ct)
    {
        if (!await WaitUntilSettledAsync(session, settleBudget, ct).ConfigureAwait(false))
            return (false, null);

        var recorded = (await session.GetEventsAsync(ct).ConfigureAwait(false))
            .OfType<UserMessageEvent>()
            .Where(message => string.Equals(message.Data?.ClientTurnId, clientTurnId, StringComparison.Ordinal))
            .Take(2)
            .ToList();
        return recorded.Count switch
        {
            0 => (true, null),
            1 => (true, recorded[0].Id.ToString()),
            _ => (false, null),
        };
    }

    /// <summary>
    /// Waits, up to <paramref name="budget"/>, until the session holds no message on its way and no work that may
    /// still change its history. Every session's queue shows a user message still waiting or starting its turn; a
    /// session that tracks file changes also reports <see cref="HistoryRewindUnavailableReason.SessionBusy"/> while
    /// such work runs (one that doesn't never reports it). False when it hasn't settled at the end.
    /// </summary>
    internal static async Task<bool> WaitUntilSettledAsync(CopilotSession session, TimeSpan budget, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        try
        {
            while (!await IsSettledAsync(session, deadline.Token).ConfigureAwait(false))
                await Task.Delay(SettlePollInterval, deadline.Token).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<bool> IsSettledAsync(CopilotSession session, CancellationToken ct)
    {
        if ((await session.Rpc.History.ListRewindPointsAsync(ct).ConfigureAwait(false)).UnavailableReason
            == HistoryRewindUnavailableReason.SessionBusy)
        {
            return false;
        }

        // Commands and model switches in the queue carry no message ID.
        var queue = await session.Rpc.Queue.PendingItemsAsync(ct).ConfigureAwait(false);
        return queue.WithdrawableTurnMessageId is null
               && !queue.Items.Any(static item => item.MessageId is not null);
    }

    /// <summary>The files going back to before the turn that starts at <paramref name="turnEventId"/> would put back.</summary>
    public static async Task<RewindFilesPreview> PreviewFilesAsync(
        CopilotSession session, string turnEventId, CancellationToken ct)
        => ToPreview(await session.Rpc.History.PreviewRewindAsync(turnEventId, ct).ConfigureAwait(false))
            with { SessionId = session.SessionId, TurnEventId = turnEventId };

    /// <summary>
    /// Discards the turn that starts at <paramref name="turnEventId"/> and everything after it. With
    /// <paramref name="restore"/> (the preview the person took), the files the agent changed in those
    /// turns are put back first, as previewed: only when the preview went back to this same turn of this
    /// same session. Since then the chat may have moved to another session (a send that replaced it, say),
    /// where the preview no longer says what putting files back would do, so they stay as they are. The
    /// conversation is cut even when the files can't be put back, as an edit's always has been, so only
    /// a session that refuses both is reported as not rewound.
    /// </summary>
    public static async Task<SessionRewindResult> RewindAsync(
        CopilotSession session, string turnEventId, RewindFilesPreview? restore, CancellationToken ct)
    {
        var restoreFiles = RestorableFiles(restore, session, turnEventId);
        HistoryRewindResult? result = null;
        Exception? failure = null;
        try
        {
            result = await session.Rpc.History.RewindAsync(
                turnEventId,
                restoreFiles is null ? HistoryRewindMode.Conversation : HistoryRewindMode.ConversationAndFiles,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // An older runtime, a turn the runtime does not count as a user turn, or a lost connection.
            failure = ex;
        }

        var files = restore is null ? null : DescribeFiles();
        if (result is not null && RewoundHistory(result.Outcome))
            return new SessionRewindResult(true, files);

        try
        {
            await session.Rpc.History.TruncateAsync(turnEventId, ct).ConfigureAwait(false);
            return new SessionRewindResult(true, files);
        }
        catch
        {
            return new SessionRewindResult(false, files);
        }

        RewindFilesOutcome DescribeFiles()
        {
            if (restoreFiles is null)
                return RewindFilesOutcome.NotRestored(RewindFilesStatus.Unavailable);
            return result is null
                ? RewindFilesOutcome.NotRestored(RewindFilesStatus.Failed, failure?.Message)
                : ToOutcome(result, restoreFiles);
        }
    }

    /// <summary>
    /// Goes back to before the stopped turn that starts at <paramref name="turnEventId"/>, whose message carries
    /// <paramref name="clientTurnId"/>, as <see cref="RewindAsync"/> does, without taking a failed request for a
    /// refusal: Copilot may cut the history and lose its answer. After a rewind or truncation fails, the owning
    /// session (<paramref name="owningSession"/>, null once the chat has another) is read again. A turn it no longer
    /// records was cut; one it still records wasn't, and a failed rewind then falls back to truncation once; a
    /// session that can't be read leaves the turn as not rewound, for the next try to settle. Every step continues
    /// on the caller's context, since <paramref name="owningSession"/> may take the chat's session up again there.
    /// </summary>
    public static async Task<SessionRewindResult> RewindStoppedTurnAsync(
        CopilotSession session, string turnEventId, string clientTurnId, RewindFilesPreview? restore,
        Func<Task<CopilotSession?>> owningSession, TimeSpan settleBudget)
    {
        var restoreFiles = RestorableFiles(restore, session, turnEventId);
        HistoryRewindResult result;
        try
        {
            result = await session.Rpc.History.RewindAsync(
                turnEventId,
                restoreFiles is null ? HistoryRewindMode.Conversation : HistoryRewindMode.ConversationAndFiles,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            // An answer, refused, puts nothing back; a lost one may have put the files back before the history went.
            var files = restore is null ? null
                : restoreFiles is null ? RewindFilesOutcome.NotRestored(RewindFilesStatus.Unavailable)
                : RewindFilesOutcome.NotRestored(
                    ex is RemoteRpcException ? RewindFilesStatus.Failed : RewindFilesStatus.Unconfirmed, ex.Message);
            return await ReadAgainAsync() switch
            {
                (true, null) => new SessionRewindResult(true, files),
                (true, { } still) => await TruncateAsync(still.Session, still.EventId, files),
                _ => new SessionRewindResult(false, files),
            };
        }

        var described = restore is null ? null
            : restoreFiles is null ? RewindFilesOutcome.NotRestored(RewindFilesStatus.Unavailable)
            : ToOutcome(result, restoreFiles);
        return RewoundHistory(result.Outcome)
            ? new SessionRewindResult(true, described)
            : await TruncateAsync(session, turnEventId, described);

        async Task<SessionRewindResult> TruncateAsync(CopilotSession target, string eventId, RewindFilesOutcome? files)
        {
            try
            {
                await target.Rpc.History.TruncateAsync(eventId, CancellationToken.None);
                return new SessionRewindResult(true, files);
            }
            catch
            {
                return new SessionRewindResult(await ReadAgainAsync() is (true, null), files);
            }
        }

        // Whether the owning session says (Settled) and, while it still records the turn, where.
        async Task<(bool Settled, (CopilotSession Session, string EventId)? Recorded)> ReadAgainAsync()
        {
            try
            {
                if (await owningSession() is not { } live)
                    return (false, null);
                var (confirmed, eventId) = await FindRecordedTurnAsync(
                    live, clientTurnId, settleBudget, CancellationToken.None);
                return !confirmed ? (false, null)
                    : eventId is null ? (true, null)
                    : (true, (live, eventId));
            }
            catch
            {
                return (false, null);
            }
        }
    }

    /// <summary>The files to put back: the preview's, only when it went back to this same turn of this same session.</summary>
    private static IReadOnlyList<RewindFile>? RestorableFiles(
        RewindFilesPreview? restore, CopilotSession session, string turnEventId)
        => restore is not null
            && string.Equals(restore.SessionId, session.SessionId, StringComparison.Ordinal)
            && string.Equals(restore.TurnEventId, turnEventId, StringComparison.Ordinal)
                ? restore.Files
                : null;

    internal static RewindFilesPreview ToPreview(HistoryPreviewRewindResult preview)
    {
        if (!preview.Available)
            return preview.Reason == HistoryRewindUnavailableReason.SessionBusy
                ? new RewindFilesPreview([], IsBusy: true)
                : RewindFilesPreview.None;

        return new RewindFilesPreview((preview.Files ?? [])
            .Where(static file => !string.IsNullOrWhiteSpace(file.Path))
            .Select(static file => new RewindFile(file.Path, ToChange(file.ChangeType), file.LinesAdded, file.LinesRemoved))
            .ToList());
    }

    /// <summary>
    /// What a conversation-and-files rewind did to the files, described as <paramref name="previewed"/>
    /// showed them (a file the preview did not list is described as modified).
    /// </summary>
    internal static RewindFilesOutcome ToOutcome(HistoryRewindResult result, IReadOnlyList<RewindFile> previewed)
    {
        var byPath = new Dictionary<string, RewindFile>(PathComparer);
        foreach (var file in previewed)
            byPath.TryAdd(file.Path, file);

        RewindFile Describe(string path)
            => byPath.TryGetValue(path, out var file) ? file : new RewindFile(path, RewindFileChange.Modified);

        var restored = (result.RestoredFiles ?? [])
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(Describe)
            .ToList();
        var kept = (result.SkippedFiles ?? [])
            .Where(static skipped => !string.IsNullOrWhiteSpace(skipped.Path))
            .Select(skipped => new RewindKeptFile(
                Describe(skipped.Path),
                skipped.Reason == HistoryFileRestoreSkipReason.UserModified
                    ? RewindKeptReason.ChangedSince
                    : RewindKeptReason.NoCopy))
            .ToList();
        return new RewindFilesOutcome(ToStatus(result.Outcome), restored, kept, result.Error);
    }

    /// <summary>True when the outcome says the conversation was cut back to before the turn.</summary>
    internal static bool RewoundHistory(HistoryRewindOutcome outcome)
        => outcome == HistoryRewindOutcome.Success
           || outcome == HistoryRewindOutcome.CheckpointCleanupFailed
           || outcome == HistoryRewindOutcome.SnapshotPruneFailed;

    private static RewindFilesStatus ToStatus(HistoryRewindOutcome outcome)
    {
        if (outcome == HistoryRewindOutcome.Success
            || outcome == HistoryRewindOutcome.CheckpointCleanupFailed
            || outcome == HistoryRewindOutcome.SnapshotPruneFailed
            // The files were put back before the conversation failed to be cut.
            || outcome == HistoryRewindOutcome.TruncationFailed)
            return RewindFilesStatus.Restored;
        if (outcome == HistoryRewindOutcome.SessionBusy)
            return RewindFilesStatus.Busy;
        if (outcome == HistoryRewindOutcome.FileChangeTrackingDisabled
            || outcome == HistoryRewindOutcome.UnsupportedRemoteSession)
            return RewindFilesStatus.Unavailable;
        if (outcome == HistoryRewindOutcome.RollbackIncomplete)
            return RewindFilesStatus.Incomplete;

        // Rolled back, or an outcome this Lumi doesn't know: claim nothing was put back.
        return RewindFilesStatus.Failed;
    }

    private static RewindFileChange ToChange(HistoryRewindChangeType change)
        => change == HistoryRewindChangeType.Created ? RewindFileChange.Created
            : change == HistoryRewindChangeType.Deleted ? RewindFileChange.Deleted
            : RewindFileChange.Modified;
}
