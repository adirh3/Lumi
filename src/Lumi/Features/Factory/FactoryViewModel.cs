using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using Avalonia.Controls.Templates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.UI;
using Lumi.ViewModels;

namespace Lumi.Features.Factory;

/// <summary>
/// A Factory as its page and its chats' headers show it: the goal, who is working on what, the deliveries with the work inside
/// them, and the decisions that stand. The whole team shares one (<see cref="FactoryService.PageFor"/>), so the page stays as
/// the user left it while they move between its chats.
/// </summary>
public sealed partial class FactoryViewModel : ChatWorkspacePage, IChatPauseTarget
{
    private readonly FactoryService _service;
    private readonly DataStore _store;

    [ObservableProperty] private string _goal = "";
    [ObservableProperty] private string? _deliveriesSummary;
    [ObservableProperty] private IReadOnlyList<FactoryWorkRow> _otherWork = [];
    [ObservableProperty] private IReadOnlyList<FactoryDecisionRow> _decisions = [];

    /// <summary>What a chat's header says about the Factory while its page is closed.</summary>
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private IReadOnlyList<FactoryFace> _workingFaces = [];

    [ObservableProperty] private bool _needsUser;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private bool _showPauseControl;

    /// <summary>Someone's work was cut off and waits for the user to resume the Factory.</summary>
    [ObservableProperty] private bool _needsResume;

    internal FactoryViewModel(Chat manager, FactoryService service, DataStore store)
    {
        Manager = manager;
        _service = service;
        _store = store;
        manager.PropertyChanged += OnParticipantChanged;
        Refresh();
    }

    internal Chat Manager { get; }
    public override Guid Key => Manager.Id;
    public override string Title => Loc.Factory_Title;
    public override double AutoOpenWidth => 680;
    private FactoryTemplates? _templates;
    private FactoryTemplates Templates => _templates ??= new();
    public override IDataTemplate PageTemplate => (IDataTemplate)Templates["Page"]!;
    public override IDataTemplate ChatActionTemplate => (IDataTemplate)Templates["ChatAction"]!;
    public override IDataTemplate HeaderActionsTemplate => (IDataTemplate)Templates["HeaderActions"]!;
    public override IDataTemplate OverviewTemplate => (IDataTemplate)Templates["Overview"]!;

    string IChatPauseTarget.InterruptedTitle => Loc.Factory_Interrupted;
    string IChatPauseTarget.InterruptedDescription => Loc.Factory_InterruptedDescription;
    Task<string?> IChatPauseTarget.CancelPausedAsync() => _service.CancelPausedWorkersAsync(Manager);

    /// <summary>Why the last Pause or Resume didn't work, until someone on the team pauses or goes on.</summary>
    internal string? PauseError { get; private set; }

    public ObservableCollection<FactoryWorkerRow> Workers { get; } = [];
    public ObservableCollection<FactoryDeliveryRow> Deliveries { get; } = [];

    public bool HasWorkers => Workers.Count > 0;
    public bool HasDeliveries => Deliveries.Count > 0;
    public bool HasOtherWork => OtherWork.Count > 0;
    public bool HasDecisions => Decisions.Count > 0;

    partial void OnNeedsResumeChanged(bool value) => PauseError = null;

    /// <summary>Holds everyone, or resumes them, from whichever chat the page is beside. A second click needn't wait for the first.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task TogglePause() => SetPausedAsync(!CanResume);

    public async Task<string?> SetPausedAsync(bool paused)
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
            Deliveries[index].Update(deliveries[index], work[deliveries[index].Id].ToList(),
                isLast: index == deliveries.Count - 1, isAgreeing: !hasStarted);
        }

        DeliveriesSummary = !hasStarted || deliveries.Count == 0 ? null
            : Loc.Get(nameof(Loc.Factory_DeliveredCount), deliveries.Count(static delivery => delivery.Status == "delivered"), deliveries.Count);
        var listed = deliveries.Select(static delivery => delivery.Id).ToHashSet();
        SetIfChanged(OtherWork, work.Where(group => !listed.Contains(group.Key)).SelectMany(static group => group).ToList(), rows => OtherWork = rows);
        SetIfChanged(Decisions, board.CurrentDecisions.Where(static decision => decision.Kind is "decision" or "constraint")
            .Select(decision => new FactoryDecisionRow(decision.Id, decision.Title, faces.GetValueOrDefault(decision.Author))).ToList(),
            rows => Decisions = rows);

        OnPropertyChanged(nameof(HasWorkers));
        OnPropertyChanged(nameof(HasDeliveries));
        OnPropertyChanged(nameof(HasOtherWork));
        OnPropertyChanged(nameof(HasDecisions));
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
        var started = _service.HasStarted(Manager);
        // The page can hold active work while the manager's bar offers to resume interrupted work.
        var running = Manager.CanPause || Workers.Any(static row => row.Chat.CanPause);
        CanResume = IsPaused || NeedsResume && !running;
        ShowPauseControl = CanResume || started && running;
        SetIfChanged(WorkingFaces, IsPaused ? [] : Workers.Where(static row => row.State == ChatListState.Working).Select(static row => row.Face).ToList(),
            faces => WorkingFaces = faces);
        Status = PauseError ?? (IsPaused ? Loc.Jobs_StatePaused
            : NeedsResume ? Loc.Subagent_StatusInterrupted
            : started ? null : Loc.Factory_NothingRunning);
        Summary = NeedsUser ? Loc.NeedsYou_Title
            : IsPaused ? Loc.Jobs_StatePaused
            : NeedsResume ? Loc.Subagent_StatusInterrupted
            : WorkingFaces.Count > 0 ? Loc.Get(nameof(Loc.Factory_WorkingCount), WorkingFaces.Count)
            : Loc.Factory_Title;
    }

    // A row keeps its place, and whatever the user opened in it, as the plan around it changes.
    private static void Sync<TRow, TKey>(ObservableCollection<TRow> rows, List<TKey> keys, Func<TRow, TKey> keyOf, Func<TKey, TRow> create,
        Action<TRow>? removed = null)
    {
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            if (keys.Contains(keyOf(rows[index])))
                continue;
            removed?.Invoke(rows[index]);
            rows.RemoveAt(index);
        }

        for (var index = 0; index < keys.Count; index++)
        {
            if (index == rows.Count || !EqualityComparer<TKey>.Default.Equals(keyOf(rows[index]), keys[index]))
                rows.Insert(index, create(keys[index]));
        }
    }

    private static void SetIfChanged<T>(IReadOnlyList<T> current, List<T> next, Action<IReadOnlyList<T>> set)
    {
        if (!current.SequenceEqual(next))
            set(next);
    }
}

/// <summary>A worker, and what it is doing right now.</summary>
public sealed partial class FactoryWorkerRow(Chat chat, FactoryFace face) : ObservableObject
{
    [ObservableProperty] private string _title = chat.Title;
    [ObservableProperty] private string? _activity;
    [ObservableProperty] private ChatListState _state;

    internal Chat Chat { get; } = chat;
    public Guid Id => Chat.Id;
    public FactoryFace Face { get; } = face;

    public bool IsWorking => State == ChatListState.Working;
    public bool NeedsUser => State.WaitsOnUser();
    public bool IsUnread => State == ChatListState.Unread;

    partial void OnStateChanged(ChatListState value)
    {
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(NeedsUser));
        OnPropertyChanged(nameof(IsUnread));
    }

    internal void Update(bool needsResume)
    {
        Title = Chat.Title;
        State = Chat.ListState;
        Activity = State switch
        {
            ChatListState.NeedsYouNow or ChatListState.ReplyNeedsInput => Loc.NeedsYou_Title,
            ChatListState.Paused => Loc.Jobs_StatePaused,
            ChatListState.Working or ChatListState.Background => ChatHoverCardViewModel.CurrentActivity(Chat) ?? Loc.Status_Thinking,
            _ => needsResume ? Loc.Subagent_StatusInterrupted : null
        };
    }
}

/// <summary>A piece of work inside a delivery, with the worker that owns it.</summary>
public sealed record FactoryWorkRow(string Id, string Title, string Status, Guid Owner, FactoryFace? Face)
{
    public bool IsMaking => Status == "in_progress";
    public bool IsBlocked => Status == "blocked";
    public bool IsPlanned => Status == "todo";
    public bool IsDone => Status == "done";
}

/// <summary>A decision that stands, with the worker that made it when it wasn't the manager.</summary>
public sealed record FactoryDecisionRow(string Id, string Title, FactoryFace? Face);

/// <summary>A finished file of a delivery.</summary>
public sealed record FactoryFileRow(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>A delivery on the page's line. The one being made shows its work; the others open to what they are and to theirs.</summary>
public sealed partial class FactoryDeliveryRow(string id) : ObservableObject
{
    // What the user opened or closed themselves stays that way.
    private bool? _openedByUser;

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string? _text;
    [ObservableProperty] private string? _progress;
    [ObservableProperty] private bool _isDelivered;
    [ObservableProperty] private bool _isMaking;
    [ObservableProperty] private bool _isPlanned;
    [ObservableProperty] private bool _isLast;
    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _showsDone;
    [ObservableProperty] private IReadOnlyList<FactoryWorkRow> _work = [];
    [ObservableProperty] private IReadOnlyList<FactoryWorkRow> _done = [];
    [ObservableProperty] private IReadOnlyList<FactoryFileRow> _files = [];

    public string Id { get; } = id;

    public bool HasWork => Work.Count + Done.Count > 0;
    public bool HasDone => Done.Count > 0;
    public string DoneLabel => Loc.Get(nameof(Loc.Factory_DoneCount), Done.Count);
    public bool ShowsWork => HasWork && (IsMaking || IsOpen);
    public bool ShowsText => !string.IsNullOrWhiteSpace(Text) && (IsOpen || IsMaking && !HasWork);
    public bool ShowsFiles => IsOpen && Files.Count > 0;

    [RelayCommand]
    private void Toggle()
    {
        _openedByUser = !IsOpen;
        IsOpen = !IsOpen;
        NotifyShown();
    }

    [RelayCommand]
    private void ToggleDone() => ShowsDone = !ShowsDone;

    internal void Update(FactoryDelivery delivery, List<FactoryWorkRow> work, bool isLast, bool isAgreeing)
    {
        Title = delivery.Title;
        IsDelivered = delivery.Status == "delivered";
        // Work on it can start before the manager says it has.
        IsMaking = !IsDelivered && (delivery.Status == "in_progress" || work.Exists(static row => !row.IsPlanned));
        IsPlanned = !IsDelivered && !IsMaking;
        IsLast = isLast;
        Text = IsDelivered ? delivery.Result : delivery.Details;
        // While the plan is being agreed on, everything it says about a delivery is in view.
        IsOpen = _openedByUser ?? isAgreeing;

        // Work that is done folds away while there is more to do; a delivered one lists all that went into it.
        var open = work.FindAll(row => !row.IsDone || IsDelivered);
        var done = work.FindAll(row => row.IsDone && !IsDelivered);
        Progress = IsMaking && work.Count > 0 ? Loc.Get(nameof(Loc.Factory_WorkProgress), done.Count, work.Count) : null;
        if (!Work.SequenceEqual(open))
            Work = open;
        if (!Done.SequenceEqual(done))
            Done = done;
        var files = (delivery.Files ?? []).Select(static file => new FactoryFileRow(file)).ToList();
        if (!Files.SequenceEqual(files))
            Files = files;
        NotifyShown();
    }

    private void NotifyShown()
    {
        OnPropertyChanged(nameof(HasWork));
        OnPropertyChanged(nameof(HasDone));
        OnPropertyChanged(nameof(DoneLabel));
        OnPropertyChanged(nameof(ShowsWork));
        OnPropertyChanged(nameof(ShowsText));
        OnPropertyChanged(nameof(ShowsFiles));
    }
}
