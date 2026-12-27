using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

/// <summary>
/// Quiet-delivery job runs (<see cref="BackgroundJob.HasQuietDelivery"/>). Such a run's turn goes on as
/// usual, but it shows only if it notifies: the agent reports news, the run fails or is stopped, it needs
/// the user, or the user joins in. Until it is decided nothing marks the chat unread, moves it up the
/// list, notifies or publishes its lifecycle events; a run decided quiet keeps all of that, and shows at
/// most as its job's status row (<see cref="JobRunVisibility"/>). A Factory's manager handles what its
/// workers write the same way, except that its news is what it tells or asks the user.
/// </summary>
public partial class ChatViewModel
{
    /// <summary>
    /// Starts a quiet-delivery run on <paramref name="wake"/>, the message that wakes the chat for it.
    /// </summary>
    private JobRunState BeginJobRun(Chat chat, BackgroundJob job, ChatMessage wake)
        => StartJobRun(chat, wake, new JobRunRecord { JobId = job.Id, Delivery = BackgroundJobNoChangeBehaviors.Normalize(job.NoChangeBehavior) });

    private JobRunState StartJobRun(Chat chat, ChatMessage wake, JobRunRecord record)
    {
        // A run still undecided can't be told apart from what the new wake starts.
        if (CurrentJobRun(chat) is { Outcome: JobRunOutcomes.Pending } previous)
            NotifyJobRun(chat, previous);

        wake.JobRun = record;
        var run = new JobRunState { JobId = record.JobId, Delivery = record.Delivery, Wake = wake };
        GetOrCreateRuntimeState(chat.Id).JobRun = run;
        // The send adds the wake right after this; the refresh then shows its checking row in place of
        // the job's earlier one.
        RefreshJobRunLayout(chat);
        return run;
    }

    /// <summary>Starts the turn that handles a worker's message, or goes on with it after an interruption.</summary>
    private void BeginWorkerUpdate(Chat chat, ChatRuntimeState runtime)
    {
        if (chat.Messages.FindLast(static message => message.Role == "user" && !message.IsPendingPausedSend)
            is not { JobRun: { IsWorkerUpdate: true } record } wake)
            return;

        // What an interrupted update already told or asked the user stays in view.
        var outcome = record.Outcome == JobRunOutcomes.Notified ? JobRunOutcomes.Notified : JobRunOutcomes.Pending;
        var run = StartJobRun(chat, wake, record with { Outcome = outcome });
        run.Outcome = outcome;
        run.TurnSequence = runtime.LifecycleTurnSequence;
    }

    private void ConfirmJobRunSubmission(Chat chat, ChatMessage? wake)
    {
        if (wake?.JobRun is not { AwaitingSubmission: true } run)
            return;

        wake.JobRun = run with { AwaitingSubmission = false };
        QueueSaveChat(chat, saveIndex: false);
    }

    /// <summary>
    /// The chat's job run, if it is still the chat's current turn. A run the chat has moved past — the
    /// user sent a message into it, or another turn began — notifies if it was undecided, and is dropped.
    /// A worker update the user joined has nothing more to say: what follows answers them.
    /// </summary>
    private JobRunState? CurrentJobRun(Chat chat)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        if (runtime.JobRun is not { } run)
            return null;

        if (IsJobRunCurrent(chat, runtime, run))
            return run;

        if (run.Outcome == JobRunOutcomes.Pending)
        {
            if (run.IsWorkerUpdate && !HasNews(chat, run))
                QuietJobRun(chat, run);
            else
                NotifyJobRun(chat, run);
        }
        if (ReferenceEquals(runtime.JobRun, run))
            runtime.JobRun = null;
        return null;
    }

    // A job's agent reports whether it found news. Lumi's news about a worker update is whatever it has for the user.
    private static bool HasNews(Chat chat, JobRunState run)
        => run.IsWorkerUpdate
            ? chat.Messages.SkipWhile(message => message != run.Wake).Skip(1).TakeWhile(static message => message.Role != "user")
                .Any(JobRunVisibility.ReachesUser)
            : !run.ReportedNothingNew;

    private static bool IsJobRunCurrent(Chat chat, ChatRuntimeState runtime, JobRunState run)
    {
        if (run.TurnSequence >= 0)
        {
            long turnSequence;
            lock (runtime)
                turnSequence = runtime.LifecycleTurnSequence;
            if (turnSequence != run.TurnSequence)
                return false;
        }

        // A follow-up held by Pause is already in the transcript, but hasn't joined this turn.
        var lastUserMessage = chat.Messages.FindLast(static message => message.Role == "user" && !message.IsPendingPausedSend);
        return lastUserMessage is null || ReferenceEquals(lastUserMessage, run.Wake) || lastUserMessage.Id == run.Wake.Id;
    }

    /// <summary>Whether the chat's current turn is a job run that has not notified the user.</summary>
    private bool IsHoldingJobRunNews(Chat chat)
        => CurrentJobRun(chat) is { Outcome: not JobRunOutcomes.Notified };

    /// <summary>
    /// Whether the chat's turn is a job run that has not notified: it shows at most as its status row, so
    /// not as Lumi typing, here or on a phone. Unlike <see cref="CurrentJobRun"/>, this only reads.
    /// </summary>
    internal bool IsJobRunQuiet(Chat chat)
        => _runtimeStates.TryGetValue(chat.Id, out var runtime)
           && runtime.JobRun is { Outcome: not JobRunOutcomes.Notified } run
           && IsJobRunCurrent(chat, runtime, run);

    private bool IsOpenChatJobRunQuiet() => CurrentChat is { } chat && IsJobRunQuiet(chat);

    /// <summary>
    /// Holds a lifecycle event back while the chat's job run is undecided, and drops it once the run is
    /// quiet. A failed or stopped run notifies. Returns false when the event should be published now.
    /// </summary>
    private bool TryHoldJobRunLifecycleEvent(Chat chat, ChatLifecycleEvent chatEvent)
    {
        if (CurrentJobRun(chat) is not { } run)
            return false;

        // A failure is news even after the run went quiet.
        if (chatEvent.EventType is ChatLifecycleEventTypes.Error or ChatLifecycleEventTypes.Aborted)
        {
            NotifyJobRun(chat, run, evenIfQuiet: true);
            return false;
        }

        switch (run.Outcome)
        {
            case JobRunOutcomes.Notified:
                return false;
            case JobRunOutcomes.Quiet:
                return true;
        }

        run.HeldEvents.Add(chatEvent);
        return true;
    }

    /// <summary>
    /// Holds back what the chat's finished reply would announce while its job run is undecided, and drops
    /// it once the run is quiet. A run the user stopped notifies. Returns false when the reply announces now.
    /// </summary>
    private bool TryHoldJobRunAnnouncement(Chat chat, bool stoppedByUser, Action announce)
    {
        if (CurrentJobRun(chat) is not { } run)
            return false;

        if (stoppedByUser)
            NotifyJobRun(chat, run, evenIfQuiet: true);
        switch (run.Outcome)
        {
            case JobRunOutcomes.Notified:
                return false;
            case JobRunOutcomes.Quiet:
                return true;
        }

        run.HeldAnnouncement = announce;
        return true;
    }

    /// <summary>A job run that needs the user (a question, a form, an approval) notifies.</summary>
    private void NotifyJobRunNeedsUser(Guid chatId)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => NotifyJobRunNeedsUser(chatId));
            return;
        }

        if (_dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId) is { } chat
            && CurrentJobRun(chat) is { } run)
        {
            NotifyJobRun(chat, run);
        }
    }

    /// <summary>
    /// Records the agent's report for the chat's job run (manage_jobs report_outcome). News notifies at
    /// once and stays notified; nothing new only takes effect when the run ends. Returns null on success,
    /// or why the report does not apply.
    /// </summary>
    internal string? RecordJobRunOutcome(Guid chatId, bool notify, string? status)
    {
        var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
        if (chat is null || CurrentJobRun(chat) is not { } run || run.Outcome == JobRunOutcomes.Quiet)
            return "This chat's current turn is not a job run with quiet delivery; there is nothing to report.";

        var normalized = JobRunVisibility.NormalizeStatus(status);
        if (normalized.Length > 0)
            run.Status = normalized;
        if (run.Outcome == JobRunOutcomes.Notified)
        {
            // A run that already notified (it needed the user, say) keeps the latest status it reports,
            // without notifying again.
            if (normalized.Length > 0)
                SettleJobRun(chat, run, JobRunOutcomes.Notified, DateTimeOffset.Now, recordNotified: false);
        }
        else if (notify)
            NotifyJobRun(chat, run);
        else
            run.ReportedNothingNew = true;

        return null;
    }

    /// <summary>
    /// Decides the chat's job run when its session goes idle: quiet if the agent reported nothing new,
    /// otherwise news.
    /// </summary>
    private void DecideJobRunAtIdle(Chat chat)
    {
        if (CurrentJobRun(chat) is not { Outcome: JobRunOutcomes.Pending } run)
            return;

        if (HasNews(chat, run))
            NotifyJobRun(chat, run);
        else
            QuietJobRun(chat, run);
    }

    /// <summary>
    /// A worker update is decided once Lumi is ready again, before the next one takes its turn, and again if work it left
    /// in the background brings news. Its layout then settles too: words that came with more work belong to that work.
    /// </summary>
    private void DecideWorkerUpdateAtReady(Chat chat)
    {
        if (CurrentJobRun(chat) is not { IsWorkerUpdate: true } run)
            return;

        if (run.Outcome == JobRunOutcomes.Notified)
            RefreshJobRunLayout(chat);
        else if (HasNews(chat, run))
            NotifyJobRun(chat, run, evenIfQuiet: true);
        else if (run.Outcome == JobRunOutcomes.Pending)
            QuietJobRun(chat, run);
    }

    /// <summary>The run had nothing for the user: nothing it held back is announced.</summary>
    private void QuietJobRun(Chat chat, JobRunState run)
    {
        run.Outcome = JobRunOutcomes.Quiet;
        run.HeldEvents.Clear();
        run.HeldAnnouncement = null;
        SettleJobRun(chat, run, JobRunOutcomes.Quiet, DateTimeOffset.Now, recordNotified: false);
        _dataStore.MarkChatChanged(chat);
        QueueSaveChat(chat, saveIndex: true);
        RefreshJobRunLayout(chat);
    }

    /// <summary>
    /// The run is news: it shows like any reply. Releases what it held back, marks the chat unread when
    /// unseen and moves it up the list. Only a failure or a stop overturns a run already decided quiet.
    /// </summary>
    private void NotifyJobRun(Chat chat, JobRunState run, bool evenIfQuiet = false)
    {
        if (run.Outcome == JobRunOutcomes.Notified || (run.Outcome == JobRunOutcomes.Quiet && !evenIfQuiet))
            return;

        run.Outcome = JobRunOutcomes.Notified;
        var now = DateTimeOffset.Now;
        SettleJobRun(chat, run, JobRunOutcomes.Notified, now, recordNotified: true);

        var held = run.HeldEvents.ToList();
        run.HeldEvents.Clear();
        foreach (var chatEvent in held)
            _chatEvents.Publish(chatEvent);

        chat.UpdatedAt = now;
        if (!IsChatOnScreen(chat.Id))
            chat.HasUnreadMessages = true;
        QueueSaveChat(chat, saveIndex: true);
        ChatUpdated?.Invoke();

        var announce = run.HeldAnnouncement;
        run.HeldAnnouncement = null;
        announce?.Invoke();
        RefreshJobRunLayout(chat);
    }

    /// <summary>Records the run's outcome on its wake message and its job.</summary>
    private void SettleJobRun(Chat chat, JobRunState run, string outcome, DateTimeOffset at, bool recordNotified)
    {
        var status = run.Status.Length > 0 ? run.Status : null;
        run.Wake.JobRun = (run.Wake.JobRun ?? new JobRunRecord { JobId = run.JobId, Delivery = run.Delivery }) with
        {
            Outcome = outcome,
            Status = status,
            CheckedAt = at,
        };
        _dataStore.MarkChatChanged(chat);

        if (FindBackgroundJob(run.JobId) is not { } job)
            return;
        lock (job.SyncRoot)
        {
            if (status is not null)
                job.LastReportedStatus = status;
            job.LastCheckedAt = at;
            if (recordNotified)
                job.LastNotifiedAt = at;
        }
        SaveBackgroundJobRunState();
    }

    /// <summary>
    /// Settles runs a closed or crashed app left undecided, which no one decides any more: they notify,
    /// so their exchanges show. Returns true when a message changed.
    /// </summary>
    private bool SettleInterruptedJobRuns(Chat chat)
    {
        if (OwnsLiveChat(chat.Id))
            return false;

        if (_dataStore.IsFactoryManager(chat))
            RequeueUnsentUpdate(chat, chat.Messages.FindLast(static m => m.JobRun is { AwaitingSubmission: true, Outcome: JobRunOutcomes.Pending }));
        return JobRunVisibility.SettleInterrupted(chat.Messages);
    }

    // ── Layout ──────────────────────────────────────────────────────────────

    private IReadOnlyDictionary<Guid, JobRunRow> _jobRunRows = new Dictionary<Guid, JobRunRow>();

    /// <summary>The open chat's job status rows, over its stored history and live tail.</summary>
    private IReadOnlyDictionary<Guid, JobRunRow> ComputeJobRunRows()
    {
        if (CurrentChat is not { IsCompanion: false } chat)
            return new Dictionary<Guid, JobRunRow>();

        var tail = chat.Messages.ToArray();
        return HasTranscriptHistory
            ? _history.JobRunRowsWith(tail)
            : JobRunVisibility.Rows(JobRunVisibility.Entries(tail));
    }

    /// <summary>
    /// Shows a change in the open chat's job runs: a run started, notified or went quiet, so a status row
    /// may have appeared, moved or given way to the run's reply.
    /// </summary>
    private void RefreshJobRunLayout(Chat chat)
    {
        if (CurrentChat?.Id != chat.Id)
            return;

        // Let the change's own updates settle first.
        Dispatcher.UIThread.Post(() => _ = RefreshJobRunLayoutAsync(chat));
    }

    private async Task RefreshJobRunLayoutAsync(Chat chat)
    {
        if (CurrentChat?.Id != chat.Id)
            return;

        try
        {
            if (HasTranscriptHistory && _history.HistoryRowsDifferFrom(ComputeJobRunRows()))
            {
                // A row in the stored history gave way to a later one: lay the history out again.
                await _history.LoadAsync(chat, GetChatOrigin(chat), CancellationToken.None).ConfigureAwait(true);
                if (CurrentChat?.Id != chat.Id)
                    return;
            }

            RebuildTranscript();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("[JobRuns] Refreshing the transcript failed: {0}", ex.Message);
        }
    }

    private BackgroundJob? FindBackgroundJob(Guid jobId)
        => _dataStore.SnapshotBackgroundJobs().FirstOrDefault(job => job.Id == jobId);

    private void SaveBackgroundJobRunState()
    {
        _dataStore.MarkBackgroundJobsChanged();
        _ = _dataStore.SaveAsync();
        FeatureManagementStateChanged?.Invoke();
    }
}

/// <summary>Asks a send to start a quiet-delivery run of <see cref="Job"/>; the send fills in <see cref="Run"/>.</summary>
internal sealed class JobRunRequest(BackgroundJob job)
{
    public BackgroundJob Job { get; } = job;

    public JobRunState? Run { get; set; }
}
