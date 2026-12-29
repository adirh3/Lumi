using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;

namespace Lumi.Features.Factory;

/// <summary>
/// The team: workers are sub-chats with a responsibility, and participants talk by sending messages to each other's
/// chats. Creating, queueing and stopping are what <see cref="ChatOrchestrationService"/> does for any chat.
/// </summary>
internal sealed partial class FactoryService : IChatStrategy
{
    /// <summary>What reaches the manager when the worker ends without reporting its latest work.</summary>
    internal const string StoppedNotice = "My turn ended without a final report. Check the latest plan.";

    /// <inheritdoc cref="StoppedNotice"/>
    internal const string FailedNotice = "My turn ended with an error.";

    private readonly ChatSessionStore _sessions;
    private readonly CancellationTokenSource _lifetime = new();
    // Both create and queue can still be opening the same worker when the team is cancelled.
    private readonly Dictionary<Guid, (int Count, bool Cancelled)> _startingAssignments = [];
    // Workers whose last report still covers their changes this turn.
    private readonly HashSet<Guid> _reported = [];
    // Plan writes run on the UI thread; parallel SDK callbacks must be able to take the notices without waiting for it.
    private readonly ConcurrentDictionary<Guid, ImmutableDictionary<string, string>> _assignmentChanges = new();
    // By the chat that manages the Factory, and gone with it.
    private readonly ConditionalWeakTable<Chat, FactoryViewModel> _pages = new();

    public FactoryService(DataStore store, ChatSessionStore sessions)
    {
        _store = store;
        _sessions = sessions;
        sessions.ChatEvents.EventPublished += OnChatEvent;
    }

    public Chat? Manager(Chat participant) => _store.FindChat(_store.FactoryManagerId(participant));

    /// <summary>The Factory's workers, in the order they joined.</summary>
    public IEnumerable<Chat> Workers(Chat manager) => _store.FactoryWorkers(manager);

    /// <summary>The page of the Factory a chat takes part in: the same one, as the user left it, for everyone on the team.</summary>
    public FactoryViewModel? PageFor(Chat? participant) => participant is not null && Manager(participant) is { } manager
        ? _pages.GetValue(manager, chat => new FactoryViewModel(chat, this, _store)) : null;

    private void RefreshPage(Chat manager)
    {
        if (_pages.TryGetValue(manager, out var page))
            page.Refresh();
    }

    /// <summary>A participant's work was cut off, or messages wait for it, and nothing is running to pick them up.</summary>
    public bool NeedsResume(Chat chat) => _sessions.NeedsResume(chat);

    // A running manager handles interruptions itself. A phone can ask before the team has a page on the PC.
    public bool TeamNeedsResume(Chat manager) =>
        _store.IsFactoryManager(manager) && !manager.IsPaused && !manager.IsRunning
        && (NeedsResume(manager) || Workers(manager).Any(NeedsResume));

    /// <summary>
    /// <c>manage_chats</c> for the participants of a Factory: who is on the team, messages to them and, for the manager, its
    /// workers. Replies are never forwarded, so whoever has something to say sends it.
    /// </summary>
    public async Task<string> ManageTeamAsync(Chat caller, string action, string? identifier = null, string? message = null,
        string? title = null, string? instructions = null, string? agent = null, string[]? skills = null, string? model = null,
        string? reasoningEffort = null, bool worktree = false, CancellationToken cancellationToken = default)
    {
        if (Manager(caller) is not { } manager)
            return NotInAFactory;
        var leads = caller == manager;
        action = action.Trim().ToLowerInvariant();
        if (instructions is not null && action != "create")
            return "Instructions apply only when creating a worker. Use message for a single turn.";
        if (action == "list")
            return string.Join('\n', Workers(manager).Prepend(manager).Select(chat => $"{chat.Id} {chat.Title} · {chat.ListState}"));
        if (action == "create")
        {
            return leads
                ? await CreateWorkerAsync(manager, title, instructions, message, agent, skills, model, reasoningEffort, worktree)
                : "Only the manager adds workers. Ask it for help.";
        }
        if (_store.FindParticipant(caller, identifier) is not { } target || target == caller)
            return "Choose someone else on the team: manager, or a worker's title or chat id.";

        var chats = _sessions.OrchestrationService;
        var id = target.Id.ToString();
        switch (action)
        {
            case "status":
                return await chats.ManageChatsAsync("status", id, cancellationToken: cancellationToken);
            case "steer" when target != manager:
                return await chats.ManageChatsAsync("steer", id, message: message, sourceChatId: caller.Id, cancellationToken: cancellationToken);
            case "queue" or "send" or "steer":
                if (target != manager)
                    BeginAssignment(target);
                try
                {
                    var (accepted, report) = await chats.QueueMessageAsync(id, message, caller.Id, cancellationToken,
                        onTurnStarted: target == manager ? null : (_, _) => PauseLateAssignment(manager, target));
                    if (accepted && target == manager)
                        _reported.Add(caller.Id);
                    return report;
                }
                finally
                {
                    if (target != manager)
                        EndAssignment(target);
                }
            case "stop" when leads:
                return await chats.ManageChatsAsync("stop", id, sourceChatId: caller.Id, cancellationToken: cancellationToken);
            default:
                return $"Use list, status, queue{(leads ? ", steer, create or stop" : " or steer")}.";
        }
    }

    private async Task<string> CreateWorkerAsync(Chat manager, string? title, string? instructions, string? message,
        string? agent, string[]? skills, string? model, string? reasoningEffort, bool worktree)
    {
        if (string.IsNullOrWhiteSpace(title))
            return "Give the worker a title.";
        if (!string.IsNullOrWhiteSpace(model) && !_sessions.AgentRuntimes.ForModel(model.Trim()).Capabilities.CanPause)
            return "Factory workers need a model that supports Pause. Choose another model or omit model to use the manager's.";
        // A title also names a participant in the team's tools.
        if (_store.FindParticipant(manager, title) is not null)
            return $"\"{title.Trim()}\" is already on the team. Send it a message, or choose another title.";
        // Without an initial message the manager can assign work before starting the chat.
        Chat? worker = null;
        var started = false;
        var hasAssignment = !string.IsNullOrWhiteSpace(message);
        string report;
        try
        {
            report = await _sessions.OrchestrationService.ManageChatsAsync("create", title: title, message: message, agent: agent,
                instructions: instructions, skills: skills, model: model, reasoningEffort: reasoningEffort, worktree: worktree, sourceChatId: manager.Id,
                onTurnStarted: (_, _) =>
                {
                    started = true;
                    PauseLateAssignment(manager, worker!);
                }, subChat: true, prepare: chat =>
                {
                    worker = chat;
                    if (hasAssignment)
                        BeginAssignment(chat);
                    chat.ApprovalMode = manager.ApprovalMode;
                    var plan = _store.GetFactory(manager)!;
                    _store.SetFactory(manager, plan with { WorkerIds = [.. plan.WorkerIds, chat.Id] });
                });
        }
        finally
        {
            if (worker is not null && hasAssignment)
                EndAssignment(worker);
        }
        if (worker is null)
            return report;
        if (hasAssignment && !started
            && !worker.Messages.Exists(m => m.IsPendingPausedSend && m.SenderChatId == manager.Id))
        {
            await LeaveAsync(worker);
            report += " It did not join the team.";
        }
        else
            await SaveAsync(manager);
        return report;
    }

    /// <summary>A worker leaves its Factory. Its chat stays an ordinary one, with everything it did.</summary>
    public void Leave(Chat worker) => DataStore.ObserveFailure(LeaveAsync(worker), "Leaving a Factory");

    private async Task LeaveAsync(Chat worker)
    {
        if (!_store.IsFactoryWorker(worker) || Manager(worker) is not { } manager)
            return;

        _reported.Remove(worker.Id);
        _assignmentChanges.TryRemove(worker.Id, out _);
        var plan = _store.GetFactory(manager)!;
        _store.SetFactory(manager, plan.WithoutWorker(worker.Id, manager.Id));
        worker.Instructions = null;
        _store.MarkChatChanged(worker);
        _sessions.Strategies.Refresh(worker);
        await SaveAsync(manager);
        if (_store.Data.Settings.AutoSaveChats)
            await _store.SaveChatAsync(worker);
    }

    /// <summary>A Factory pauses and resumes as one: its manager, and every worker with something to hold or pick up.</summary>
    public async Task<string?> SetPausedAsync(Chat manager, bool paused)
    {
        var together = manager.IsPaused ? _store.GetFactory(manager)?.PausedWorkers : null;
        // Resume the manager first: a first assignment could still be opening its worker.
        if (!paused && await _sessions.SetOneChatPausedAsync(manager, false, resumeInterrupted: true) is { } resumeError)
            return resumeError;

        var team = Workers(manager).Where(worker => paused
            ? worker.CanPause || _sessions.IsStarting(worker) || _startingAssignments.ContainsKey(worker.Id)
            : worker.IsPaused && (together is null || together.Contains(worker.Id)) || NeedsResume(worker)).ToList();
        if (paused)
        {
            if (!manager.IsPaused)
                RememberPause(manager, team.Select(worker => worker.Id).ToArray());
            // A phone may still be saving a receipt, or a paused chat reconnecting. An assignment that's
            // still opening its worker, on the other hand, pauses at its turn start.
            team.RemoveAll(worker => !worker.CanPause && _startingAssignments.ContainsKey(worker.Id));
            team.Insert(0, manager);
        }
        var errors = await Task.WhenAll(team.Select(chat => _sessions.SetOneChatPausedAsync(chat, paused, resumeInterrupted: true)));
        var failed = Array.FindIndex(errors, static error => error is not null);
        return failed < 0 ? null : team[failed] == manager ? errors[failed] : $"{team[failed].Title}: {errors[failed]}";
    }

    private void RememberPause(Chat manager, Guid[]? workers)
    {
        if (_store.GetFactory(manager) is not { } plan)
            return;
        _store.SetFactory(manager, plan with { PausedWorkers = workers });
        if (_store.Data.Settings.AutoSaveChats)
            DataStore.ObserveFailure(_store.SaveChatAsync(manager), "Saving a team pause");
    }

    internal void ParticipantResumed(Chat manager, Chat participant)
    {
        if (_store.GetFactory(manager)?.PausedWorkers is not { } workers)
            return;
        if (participant == manager)
            RememberPause(manager, null);
        else if (workers.Contains(participant.Id))
            RememberPause(manager, Array.FindAll(workers, id => id != participant.Id));
    }

    /// <summary>Ends what the workers of a paused Factory were doing, instead of resuming it.</summary>
    public async Task<string?> CancelPausedWorkersAsync(Chat manager)
    {
        var together = _store.GetFactory(manager)?.PausedWorkers ?? [];
        var team = Workers(manager).Where(worker => together.Contains(worker.Id))
            .Select(worker => (Worker: worker, worker.PauseId)).ToList();
        foreach (var (worker, _) in team)
            if (_startingAssignments.TryGetValue(worker.Id, out var pending))
                _startingAssignments[worker.Id] = (pending.Count, true);

        foreach (var (worker, pauseId) in team)
        {
            if (pauseId is null)
                continue;
            var surface = await _sessions.AcquireChatAsync(worker);
            try
            {
                if (worker.PauseId != pauseId || Manager(worker) != manager)
                    continue;
                if (await surface.StopExternalChatAsync(worker) is { } error)
                    return $"{worker.Title}: {error}";
            }
            finally
            {
                _sessions.Release(surface);
            }
        }
        return null;
    }

    // A send that was still opening its chat when Pause took the team snapshot now has a turn to pause.
    private void PauseLateAssignment(Chat manager, Chat worker)
    {
        if (manager.IsPaused && _store.GetFactory(manager)?.PausedWorkers?.Contains(worker.Id) == true)
            DataStore.ObserveFailure(PauseAsync(), "Pausing a newly started assignment");

        async Task PauseAsync()
        {
            if (await _sessions.SetOneChatPausedAsync(worker, true) is { } error)
                Trace.TraceWarning("[Factory] Pausing the assignment in {0} failed: {1}", worker.Id, error);
        }
    }

    private void BeginAssignment(Chat worker)
    {
        var (count, cancelled) = _startingAssignments.GetValueOrDefault(worker.Id);
        _startingAssignments[worker.Id] = (count + 1, cancelled);
    }

    private void EndAssignment(Chat worker)
    {
        var (count, cancelled) = _startingAssignments[worker.Id];
        if (count == 1)
            _startingAssignments.Remove(worker.Id);
        else
            _startingAssignments[worker.Id] = (count - 1, cancelled);
    }

    private void WorkerChangedPlan(Chat manager, Chat worker)
    {
        // A pending report will start a turn with the updated plan. One already taken may have been just progress.
        if (!manager.WaitingSends.Exists(m => m.SenderChatId == worker.Id && m.Activity?.Kind == WorkerUpdates.Kind.Id))
            _reported.Remove(worker.Id);
    }

    private void NoteAssignmentChange(FactoryWorkItem before, FactoryWorkItem after)
    {
        if (before.Status != "in_progress" || _store.FindChat(before.Owner) is not { IsRunning: true } worker
            || !_store.IsFactoryWorker(worker))
            return;

        string fact;
        if (before.Owner != after.Owner)
            fact = "reassigned to someone else";
        else if (after.Status == "cancelled")
            fact = "cancelled";
        else if (before.Title != after.Title || before.Details != after.Details)
            fact = "requirements changed: " + Brief($"{after.Title} {after.Details}".TrimEnd(), 400, "… (read_factory by id for the rest)");
        else if (before.DependsOn != after.DependsOn || before.Parent != after.Parent || before.Delivery != after.Delivery)
            fact = "work links changed (read_factory by id for details)";
        else
            return;

        _assignmentChanges.AddOrUpdate(worker.Id, ImmutableDictionary<string, string>.Empty.Add(before.Id, fact),
            (_, pending) => pending.SetItem(before.Id, fact));
    }

    internal string? TakeAssignmentChanges(Guid workerId) =>
        _assignmentChanges.TryRemove(workerId, out var pending)
            ? "Factory update (plan data, not a new request):\n" + string.Join('\n', pending.Select(p => $"{p.Key}: {p.Value}"))
            : null;

    // The manager decides whether a worker that stopped is finished, stuck or waiting for someone.
    private void OnChatEvent(ChatLifecycleEvent chatEvent)
    {
        if (chatEvent.EventType is not (ChatLifecycleEventTypes.TurnStart or ChatLifecycleEventTypes.Idle
                or ChatLifecycleEventTypes.Error or ChatLifecycleEventTypes.Aborted)
            || _store.FindChat(chatEvent.ChatId) is not { } worker || !_store.IsFactoryWorker(worker))
            return;

        if (chatEvent.EventType != ChatLifecycleEventTypes.TurnStart)
            _assignmentChanges.TryRemove(worker.Id, out _);
        if (chatEvent.EventType is ChatLifecycleEventTypes.TurnStart or ChatLifecycleEventTypes.Aborted)
            _reported.Remove(worker.Id);
        else if (chatEvent.EventType == ChatLifecycleEventTypes.Error)
        {
            _reported.Add(worker.Id);
            Notify(FailedNotice);
        }
        else if (!_reported.Remove(worker.Id) && worker.WaitingSends.Count == 0)
            Notify(StoppedNotice);

        void Notify(string notice) => Dispatcher.UIThread.Post(() => _ = NotifyManagerAsync(worker, notice));
    }

    private async Task NotifyManagerAsync(Chat worker, string notice)
    {
        if (_lifetime.IsCancellationRequested || worker.IsPaused || worker.IsRunning
            || Manager(worker) is not { IsArchived: false } manager
            // The manager looks at the whole team when it hears that one of them stopped.
            || notice == StoppedNotice && manager.WaitingSends.Any(static message => message.Content == StoppedNotice))
            return;

        try
        {
            var (accepted, report) = await _sessions.OrchestrationService.QueueMessageAsync(
                manager.Id.ToString(), notice, worker.Id, _lifetime.Token);
            if (!accepted)
                Trace.TraceWarning("[Factory] The manager did not hear that {0} stopped: {1}", worker.Id, report);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_lifetime.IsCancellationRequested)
                Trace.TraceError("[Factory] Telling the manager that {0} stopped failed: {1}", worker.Id, ex);
        }
    }

    public void Dispose()
    {
        _sessions.ChatEvents.EventPublished -= OnChatEvent;
        _lifetime.Cancel();
    }
}
