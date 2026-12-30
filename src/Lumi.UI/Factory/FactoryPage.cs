using System.Collections.ObjectModel;
using Avalonia.Controls.Templates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Lumi.ViewModels;

namespace Lumi.Features.Factory;

/// <summary>The team's Workspace, shared by all its chats. Each device owns which parts of a delivery it has open.</summary>
public abstract partial class FactoryPage : ChatWorkspacePage
{
    public override string Title => UIText.Lookup("Factory_Title");
    public override double AutoOpenWidth => 680;
    private FactoryTemplates? _templates;
    private FactoryTemplates Templates => _templates ??= new();
    public override IDataTemplate PageTemplate => (IDataTemplate)Templates["Page"]!;
    public override IDataTemplate ChatActionTemplate => (IDataTemplate)Templates["ChatAction"]!;
    public override IDataTemplate HeaderActionsTemplate => (IDataTemplate)Templates["HeaderActions"]!;
    public override IDataTemplate OverviewTemplate => (IDataTemplate)Templates["Overview"]!;

    [ObservableProperty] private string _goal = "";
    [ObservableProperty] private string? _deliveriesSummary;
    [ObservableProperty] private IReadOnlyList<FactoryWorkRow> _otherWork = [];
    [ObservableProperty] private IReadOnlyList<FactoryDecisionRow> _decisions = [];
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private IReadOnlyList<ChatBadge> _workingFaces = [];
    [ObservableProperty] private bool _needsUser;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private bool _showPauseControl;

    public abstract IReadOnlyList<FactoryWorker> Workers { get; }
    public ObservableCollection<FactoryDeliveryRow> Deliveries { get; } = [];
    public bool HasStarted { get; private set; }
    public bool HasWorkers => Workers.Count > 0;
    public bool HasDeliveries => Deliveries.Count > 0;
    public bool HasOtherWork => OtherWork.Count > 0;
    public bool HasDecisions => Decisions.Count > 0;

    public Action? RefreshActivity { get; protected init; }
    public abstract Task<string?> SetPausedAsync(bool paused);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task TogglePause() => SetPausedAsync(!CanResume);

    protected void PlanChanged(bool started)
    {
        HasStarted = started;
        DeliveriesSummary = !started || !HasDeliveries ? null
            : UIText.Format("Factory_DeliveredCount", Deliveries.Count(static delivery => delivery.IsDelivered), Deliveries.Count);
        OnPropertyChanged(nameof(HasDeliveries));
        OnPropertyChanged(nameof(HasOtherWork));
        OnPropertyChanged(nameof(HasDecisions));
    }

    protected void WorkersChanged() => OnPropertyChanged(nameof(HasWorkers));

    protected void DescribeTeam(bool needsResume, int workingCount, string? pauseError)
    {
        var state = IsPaused ? UIText.Lookup("Jobs_StatePaused")
            : needsResume ? UIText.Lookup("Subagent_StatusInterrupted") : null;
        Status = pauseError ?? state ?? (HasStarted ? null : UIText.Lookup("Factory_NothingRunning"));
        Summary = NeedsUser ? UIText.Lookup("NeedsYou_Title")
            : state ?? (workingCount > 0 ? UIText.Format("Factory_WorkingCount", workingCount) : Title);
    }

    // Preserve the row under the pointer, its scroll position and the user's expansion choices across updates.
    protected static void Sync<TRow, TKey>(ObservableCollection<TRow> rows, List<TKey> keys, Func<TRow, TKey> keyOf,
        Func<TKey, TRow> create, Action<TRow>? removed = null)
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
            var from = index;
            while (from < rows.Count && !EqualityComparer<TKey>.Default.Equals(keyOf(rows[from]), keys[index]))
                from++;
            if (from == rows.Count)
                rows.Insert(index, create(keys[index]));
            else if (from != index)
                rows.Move(from, index);
        }
    }

    protected static void SetIfChanged<T>(IReadOnlyList<T> current, List<T> next, Action<IReadOnlyList<T>> set)
    {
        if (!current.SequenceEqual(next))
            set(next);
    }
}

public partial class FactoryWorker(Guid id, ChatBadge face) : ObservableObject
{
    public Guid Id { get; } = id;
    public ChatBadge Face { get; } = face;
    [ObservableProperty] private string _title = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Activity))]
    private string? _step;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Activity))]
    private bool _needsResume;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(NeedsUser), nameof(IsUnread), nameof(Activity))]
    private ChatListState _state;

    public bool IsWorking => State == ChatListState.Working;
    public bool NeedsUser => State.WaitsOnUser();
    public bool IsUnread => State == ChatListState.Unread;
    public string? Activity => State switch
    {
        ChatListState.NeedsYouNow or ChatListState.ReplyNeedsInput => UIText.Lookup("NeedsYou_Title"),
        ChatListState.Paused => UIText.Lookup("Jobs_StatePaused"),
        ChatListState.Working or ChatListState.Background => Step ?? UIText.Lookup("Status_Thinking"),
        _ => NeedsResume ? UIText.Lookup("Subagent_StatusInterrupted") : null
    };
}

public sealed record FactoryWorkRow(string Id, string Title, string Status, Guid Owner, ChatBadge? Face)
{
    public bool IsMaking => Status == "in_progress";
    public bool IsBlocked => Status == "blocked";
    public bool IsPlanned => Status == "todo";
    public bool IsDone => Status == "done";
}

public sealed record FactoryDecisionRow(string Id, string Title, ChatBadge? Face);

/// <summary>The host's preview command takes a local path, or the file the PC offered.</summary>
public sealed record FactoryFileRow(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public object Source { get; init; } = Path;
}

/// <summary>The delivery being made shows its work; the others open to what they are and to theirs.</summary>
public sealed partial class FactoryDeliveryRow(string id) : ObservableObject
{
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
    public string DoneLabel => UIText.Format("Factory_DoneCount", Done.Count);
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

    public void Update(string title, string status, string? text, List<FactoryWorkRow> work, List<FactoryFileRow> files,
        bool isLast, bool isAgreeing)
    {
        Title = title;
        IsDelivered = status == "delivered";
        // Work on it can start before the manager says it has.
        IsMaking = !IsDelivered && (status == "in_progress" || work.Exists(static row => !row.IsPlanned));
        IsPlanned = !IsDelivered && !IsMaking;
        IsLast = isLast;
        Text = text;
        IsOpen = _openedByUser ?? isAgreeing;

        var open = work.FindAll(row => !row.IsDone || IsDelivered);
        var done = work.FindAll(row => row.IsDone && !IsDelivered);
        Progress = IsMaking && work.Count > 0 ? UIText.Format("Factory_WorkProgress", done.Count, work.Count) : null;
        if (!Work.SequenceEqual(open))
            Work = open;
        if (!Done.SequenceEqual(done))
            Done = done;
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
