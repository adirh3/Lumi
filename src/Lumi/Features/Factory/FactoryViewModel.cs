using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.UI;
using Lumi.ViewModels;

namespace Lumi.Features.Factory;

/// <summary>
/// A Factory as its page and its chats' headers show it: the goal, who is working on what, the deliveries with the work inside
/// them, and the decisions that stand. The whole team shares one (<see cref="FactoryService.PageFor"/>), so the page stays as
/// the user left it while they move between its chats.
/// </summary>
public sealed partial class FactoryViewModel : FactoryPage, IChatPauseTarget
{
    private readonly FactoryService _service;
    private readonly DataStore _store;

    /// <summary>Someone's work was cut off and waits for the user to resume the Factory.</summary>
    [ObservableProperty] private bool _needsResume;

    internal FactoryViewModel(Chat manager, FactoryService service, DataStore store)
    {
        Manager = manager;
        _service = service;
        _store = store;
        RefreshActivity = RefreshTeam;
        manager.PropertyChanged += OnParticipantChanged;
        Refresh();
    }

    internal Chat Manager { get; }
    public override Guid Key => Manager.Id;

    string IChatPauseTarget.InterruptedTitle => Loc.Factory_Interrupted;
    string IChatPauseTarget.InterruptedDescription => Loc.Factory_InterruptedDescription;
    Task<string?> IChatPauseTarget.CancelPausedAsync() => _service.CancelPausedWorkersAsync(Manager);

    /// <summary>Why the last Pause or Resume didn't work, until someone on the team pauses or goes on.</summary>
    internal string? PauseError { get; private set; }

    public override ObservableCollection<FactoryWorkerRow> Workers { get; } = [];

    partial void OnNeedsResumeChanged(bool value) => PauseError = null;

    public override async Task<string?> SetPausedAsync(bool paused)
    {
        PauseError = await _service.SetPausedAsync(Manager, paused);
        RefreshTeam();
        return PauseError;
    }

    private void OnParticipantChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Chat.IsPaused))
        {
            PauseError = null;
            if (sender is Chat { IsPaused: false } resumed)
                _service.ParticipantResumed(Manager, resumed);
        }
        if (e.PropertyName == nameof(Chat.ListState) && sender is Chat worker && worker != Manager)
            MoveWorker(worker);
        if (e.PropertyName is nameof(Chat.ListState) or nameof(Chat.IsRunning) or nameof(Chat.IsPaused) or nameof(Chat.UnfinishedTurn)
            or nameof(Chat.Title) or nameof(Chat.WaitingSends))
            RefreshTeam();
    }

    // Only the page orders by activity. Within each group a worker keeps its place as steps change.
    private static (int Group, DateTimeOffset Joined, Guid Id) WorkerOrder(Chat chat)
    {
        var state = chat.ListState;
        var active = state == ChatListState.Working || state.WaitsOnUser();
        return (active ? 0 : chat.HasBackgroundActivity ? 1 : 2, chat.CreatedAt, chat.Id);
    }

    private void MoveWorker(Chat worker)
    {
        var order = WorkerOrder(worker);
        var from = -1;
        var to = 0;
        for (var i = 0; i < Workers.Count; i++)
        {
            var chat = Workers[i].Chat;
            if (chat == worker)
                from = i;
            else if (WorkerOrder(chat).CompareTo(order) < 0)
                to++;
        }
        if (from >= 0 && from != to)
            Workers.Move(from, to);
    }

    /// <summary>Shows the plan and the team as they stand now.</summary>
    internal void Refresh()
    {
        if (_store.GetFactory(Manager) is not { } board)
            return;

        _remotePlan = null;
        var faces = FactoryFace.ForTeam(_store.GetSubChats(Manager.Id));
        var team = _service.Workers(Manager).OrderBy(WorkerOrder).ToList();
        Sync(Workers, team, static row => row.Chat, worker =>
        {
            worker.PropertyChanged += OnParticipantChanged;
            return new FactoryWorkerRow(worker, faces[worker.Id]);
        }, row => row.Chat.PropertyChanged -= OnParticipantChanged);

        Goal = board.Goal;
        var work = board.WorkItems.Where(static item => item.Status != "cancelled")
            .OrderBy(static item => item.Status switch { "in_progress" => 0, "blocked" => 1, "todo" => 2, _ => 3 })
            .ToLookup(static item => item.Delivery ?? "", item => new FactoryWorkRow(item.Id, item.Title, item.Status, item.Owner,
                faces.GetValueOrDefault(item.Owner)));
        var deliveries = board.Deliveries.Where(static delivery => delivery.Status != "cancelled").ToList();
        var hasStarted = _service.HasStarted(Manager);
        Sync(Deliveries, deliveries.Select(static delivery => delivery.Id).ToList(), static row => row.Id, static id => new FactoryDeliveryRow(id));
        for (var index = 0; index < deliveries.Count; index++)
        {
            var delivery = deliveries[index];
            Deliveries[index].Update(delivery.Title, delivery.Status, delivery.Status == "delivered" ? delivery.Result : delivery.Details,
                work[delivery.Id].ToList(), (delivery.Files ?? []).Select(static path => new FactoryFileRow(path)).ToList(),
                isLast: index == deliveries.Count - 1, isAgreeing: !hasStarted);
        }

        var listed = deliveries.Select(static delivery => delivery.Id).ToHashSet();
        SetIfChanged(OtherWork, work.Where(group => !listed.Contains(group.Key)).SelectMany(static group => group).ToList(), rows => OtherWork = rows);
        SetIfChanged(Decisions, board.CurrentDecisions.Where(static decision => decision.Kind is "decision" or "constraint")
            .Select(decision => new FactoryDecisionRow(decision.Id, decision.Title, faces.GetValueOrDefault(decision.Author))).ToList(),
            rows => Decisions = rows);

        WorkersChanged();
        PlanChanged(hasStarted);
        RefreshTeam();
    }

    /// <summary>Shows how everyone on the team is doing now.</summary>
    internal void RefreshTeam()
    {
        foreach (var row in Workers)
            row.Update(needsResume: _service.NeedsResume(row.Chat));

        IsPaused = Manager.IsPaused;
        NeedsUser = Workers.Any(static row => row.State == ChatListState.NeedsYouNow);
        NeedsResume = _service.TeamNeedsResume(Manager);
        // The page can hold active work while the manager's bar offers to resume interrupted work.
        var running = Manager.CanPause || Workers.Any(static row => row.Chat.CanPause);
        CanResume = IsPaused || NeedsResume && !running;
        ShowPauseControl = CanResume || HasStarted && running;
        SetIfChanged(WorkingFaces, IsPaused ? [] : Workers.Where(static row => row.State == ChatListState.Working).Select(static row => row.Face).ToList(),
            faces => WorkingFaces = faces);
        DescribeTeam(NeedsResume, WorkingFaces.Count, PauseError);
    }
}

/// <summary>A worker, and what it is doing right now.</summary>
public sealed class FactoryWorkerRow(Chat chat, ChatBadge face) : FactoryWorker(chat.Id, face)
{
    internal Chat Chat { get; } = chat;

    internal void Update(bool needsResume)
    {
        Title = Chat.Title;
        State = Chat.ListState;
        NeedsResume = needsResume;
        Step = State is ChatListState.Working or ChatListState.Background ? ChatHoverCardViewModel.CurrentActivity(Chat) : null;
    }
}
