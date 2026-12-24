using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.ChatUI;
using Lumi.Remote.Protocol;
using Lumi.Services;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// Reads what a card of Lumi's work holds, or one of its steps whole. Null when the PC has it no more or can't
/// be reached.
/// </summary>
public delegate Task<RemoteActivityDetails?> WorkReader(string cardId, string? stepId);

/// <summary>
/// A card of Lumi's work, as the PC made it (<see cref="RemoteWorkCard"/>). The templates that draw it are the
/// desktop's own (Lumi.ChatUI) and know it only by its contract. What it holds is read from the PC when it opens,
/// and again when that changed while it is open.
/// </summary>
public abstract partial class WorkCardViewModel : TranscriptItemViewModel
{
    /// <summary>A PC nearby answers sooner, so a card usually opens straight onto what it holds.</summary>
    private static readonly TimeSpan LoadingNoteDelay = TimeSpan.FromMilliseconds(300);

    private readonly WorkReader? _read;
    private long _version;
    private long? _heldVersion;
    private int _failedReads;
    private bool _isReading;
    private bool _isDisposed;
    private IDisposable? _reread;

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isExpanded;

    private protected WorkCardViewModel(RemoteTranscriptItem row, WorkReader? read) : base(row)
    {
        _read = read;
        Update(row);
    }

    public static WorkCardViewModel Create(RemoteTranscriptItem row, WorkReader? read) => row.Cards![0].Kind switch
    {
        RemoteProtocol.WorkCardKinds.Reasoning => new ReasoningCardViewModel(row, read),
        RemoteProtocol.WorkCardKinds.Step => new StepCardViewModel(row, read),
        _ => new WorkGroupViewModel(row, read)
    };

    /// <summary>Whether this can go on showing the card, which a step that ended or was joined by another may not.</summary>
    internal bool CanShow(RemoteWorkCard card) => card.Kind switch
    {
        RemoteProtocol.WorkCardKinds.Reasoning => this is ReasoningCardViewModel,
        RemoteProtocol.WorkCardKinds.Step => this is StepCardViewModel,
        _ => this is WorkGroupViewModel
    };

    /// <summary>The user has it open, so it stays open when it folds or becomes another kind of card.</summary>
    internal virtual bool IsOpen => IsExpanded;

    public sealed override void Update(RemoteTranscriptItem row)
    {
        var card = row.Cards![0];
        _version = card.DetailVersion;
        IsActive = card.IsActive;
        if (Show(card))
            _heldVersion = _version;
        // The PC sent this, so what it didn't answer before it may answer now.
        ReadIfOpen(again: _failedReads > 0);
    }

    /// <summary>Shows the card itself. True when it came with all it holds.</summary>
    private protected abstract bool Show(RemoteWorkCard card);

    /// <summary>Shows what was read. False when there was nothing for this card.</summary>
    private protected abstract bool ShowHeld(RemoteActivityDetails details);

    /// <summary>Says something in place of what the card holds: that it is on its way, or didn't come.</summary>
    private protected abstract void ShowNote(string text, bool isFailure);

    private protected async Task<RemoteWorkStep?> ReadStepAsync(string stepId) =>
        _read is not null && !_isDisposed && await _read(Id, stepId) is { Steps: [var step, ..] } ? step : null;

    /// <summary>How soon to read what an open card holds again, for one that grows without the PC saying so.</summary>
    private protected virtual TimeSpan? RereadDelay => null;

    private protected virtual void OnOpenChanged()
    {
    }

    partial void OnIsExpandedChanged(bool value)
    {
        OnOpenChanged();
        _failedReads = 0;
        // What grows without the PC saying so may have grown while it was closed.
        ReadIfOpen(again: RereadDelay is not null);
    }

    private void ReadIfOpen(bool again = false)
    {
        if (IsExpanded && !_isReading && !_isDisposed && (again || _heldVersion != _version))
            _ = ReadAsync();
    }

    private async Task ReadAsync()
    {
        _isReading = true;
        var version = _version;
        // What it showed before stays until there is something newer.
        var note = _heldVersion is null && _failedReads == 0
            ? DispatcherTimer.RunOnce(() => ShowNote(Strings.Get("LoadingDetails"), isFailure: false), LoadingNoteDelay)
            : null;
        RemoteActivityDetails? details = null;
        try
        {
            if (_read is not null)
                details = await _read(Id, null);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Could not read what a work card holds: {ex}");
        }
        finally
        {
            note?.Dispose();
            _isReading = false;
        }

        if (_isDisposed)
            return;
        if (details is not null && ShowHeld(details))
        {
            _heldVersion = version;
            _failedReads = 0;
            ReadIfOpen();
        }
        else
        {
            _failedReads++;
            // Opening it again, or the next change to it, tries again.
            if (_heldVersion is null)
                ShowNote(Strings.Get("ActivityDetailsFailed"), isFailure: true);
        }

        _reread?.Dispose();
        // A PC that doesn't answer is asked less and less often.
        _reread = RereadDelay is { } delay
            ? DispatcherTimer.RunOnce(() => ReadIfOpen(again: RereadDelay is not null), delay * (1 << Math.Min(_failedReads, 5)))
            : null;
    }

    public override void Dispose()
    {
        _isDisposed = true;
        _reread?.Dispose();
        base.Dispose();
    }
}

public sealed partial class ReasoningCardViewModel : WorkCardViewModel, IReasoning
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary))] private string? _firstLine;
    [ObservableProperty] private string _content = "";

    /// <summary>Hidden while the card is open, where the whole text shows.</summary>
    public string? Summary => IsExpanded ? null : FirstLine;

    /// <summary>A PC doesn't send a phone every word of a thought, so while one is written and open it is read again.</summary>
    private protected override TimeSpan? RereadDelay => IsActive ? TimeSpan.FromSeconds(1) : null;

    internal ReasoningCardViewModel(RemoteTranscriptItem row, WorkReader? read) : base(row, read)
    {
    }

    private protected override bool Show(RemoteWorkCard card)
    {
        FirstLine = card.Meta;
        return false;
    }

    private protected override bool ShowHeld(RemoteActivityDetails details)
    {
        if (details.Text is not { } text)
            return false;
        Content = Strings.LocalizeMobileTruncation(text) ?? "";
        return true;
    }

    private protected override void ShowNote(string text, bool isFailure) => Content = text;

    private protected override void OnOpenChanged() => OnPropertyChanged(nameof(Summary));
}

/// <summary>One finished step, or an agent, as a chip that opens onto its details.</summary>
public sealed partial class StepCardViewModel : WorkCardViewModel, ISingleTool
{
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string? _meta;
    [ObservableProperty] private string _iconKey = TranscriptIcons.Tool;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDetails))] private string? _inputParameters;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDetails))] private string? _resultText;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPlan))] private IPlan? _plan;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTerminal))] private string? _terminalCommand;
    [ObservableProperty] private string? _terminalOutput;
    private bool _wasRead;

    internal StepCardViewModel(RemoteTranscriptItem row, WorkReader? read) : base(row, read)
    {
    }

    public bool HasDetails => InputParameters is not null || ResultText is not null;
    public bool IsPlan => Plan is not null;
    public bool IsTerminal => TerminalCommand is not null;
    public ICommand? HeaderCommand => null;
    public ICommand? ShowDiffCommand => null;
    public bool HasDiff => false;
    public IImageStep? ImageStep => null;

    private protected override bool Show(RemoteWorkCard card)
    {
        Label = card.Label ?? "";
        Meta = card.Meta;
        IconKey = card.Icon ?? TranscriptIcons.Tool;
        HasError = card.HasFailures;
        if (card.Steps is not [var step])
            return false;
        // It came with the beginning of a long step, which never replaces the whole of it.
        if (step.HasMore && _wasRead)
            return false;
        ShowStep(step);
        return !step.HasMore;
    }

    private protected override bool ShowHeld(RemoteActivityDetails details)
    {
        if (details.Steps is not [var step, ..])
            return false;
        _wasRead = true;
        ShowStep(step);
        return true;
    }

    private void ShowStep(RemoteWorkStep step)
    {
        InputParameters = Strings.LocalizeMobileTruncation(step.Parameters);
        ResultText = Strings.LocalizeMobileTruncation(step.Result);
        Plan = step.Plan is null ? null : new PlanStepsViewModel(step);
        TerminalCommand = Strings.LocalizeMobileTruncation(step.Command);
        TerminalOutput = step.Output;
    }

    private protected override void ShowNote(string text, bool isFailure)
    {
        // A long step came with its beginning, which says more.
        if (!HasDetails && !IsPlan && !IsTerminal)
            ResultText = text;
    }
}

/// <summary>Steps taken together, or the one step at work, which stands as its own row.</summary>
public sealed partial class WorkGroupViewModel : WorkCardViewModel, IToolGroup
{
    private const string NoteId = "note";

    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string? _meta;
    [ObservableProperty] private string _iconKey = TranscriptIcons.Mixed;
    [ObservableProperty] private bool _hasFailures;
    [ObservableProperty] private double _progressValue = -1;
    [ObservableProperty] private bool _isSingleTool;
    [ObservableProperty] private WorkStepViewModel? _singleTool;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasActivityPreview))] private IReadOnlyList<WorkPreview> _activityPreview = [];
    [ObservableProperty] private string? _additionalActivityLabel;

    internal WorkGroupViewModel(RemoteTranscriptItem row, WorkReader? read) : base(row, read)
    {
    }

    public ObservableCollection<WorkStepViewModel> ToolCalls { get; } = [];
    public bool HasActivityPreview => ActivityPreview.Count > 0;

    object? IToolGroup.SingleTool => SingleTool;
    IEnumerable IToolGroup.ActivityPreview => ActivityPreview;
    IEnumerable IToolGroup.ToolCalls => ToolCalls;

    internal override bool IsOpen => IsSingleTool ? SingleTool?.IsExpanded == true : IsExpanded;

    private protected override bool Show(RemoteWorkCard card)
    {
        Label = card.Label ?? "";
        Meta = card.Meta;
        IconKey = card.Icon ?? TranscriptIcons.Mixed;
        HasFailures = card.HasFailures;
        ProgressValue = card.Progress ?? -1;

        if (card is { Kind: RemoteProtocol.WorkCardKinds.StepAtWork, Steps: [var step] })
        {
            if (SingleTool?.CanShow(step) == true)
                SingleTool.Update(step);
            else
                SingleTool = WorkStepViewModel.Create(step, ReadStepAsync);
            IsSingleTool = true;
            ActivityPreview = [];
            AdditionalActivityLabel = null;
            return false;
        }

        // As on the desktop, a step the user has open stays open in the card another step makes of it.
        if (SingleTool is { IsExpanded: true } open)
        {
            TranscriptTurnViewModel.Synchronize(ToolCalls, [open]);
            IsExpanded = true;
        }

        IsSingleTool = false;
        SingleTool = null;
        var preview = (card.Steps ?? [])
            .Select(static step => new WorkPreview(step.Name ?? "", step.Detail, step.Icon ?? TranscriptIcons.Tool, step.StartedAt))
            .ToList();
        // A plan leads its card.
        if (card.Plan is { Count: > 0 } plan)
            preview.Insert(0, new WorkPreview("", null, TranscriptIcons.Plan, null, plan.Select(WorkPlanStep.From).ToList()));
        if (!preview.SequenceEqual(ActivityPreview))
            ActivityPreview = preview;
        AdditionalActivityLabel = card.MoreRunning;
        return false;
    }

    private protected override bool ShowHeld(RemoteActivityDetails details)
    {
        if (details.Steps is not { } steps)
            return false;

        var known = ToolCalls.ToDictionary(static step => step.Id, StringComparer.Ordinal);
        var rows = new List<WorkStepViewModel>(steps.Count);
        foreach (var step in steps)
        {
            if (known.Remove(step.Id, out var row) && row.CanShow(step))
                row.Update(step);
            else
                row = WorkStepViewModel.Create(step, ReadStepAsync);
            rows.Add(row);
        }

        TranscriptTurnViewModel.Synchronize(ToolCalls, rows);
        return true;
    }

    private protected override void ShowNote(string text, bool isFailure)
    {
        // The step the user already had open says more.
        if (ToolCalls.Any(static step => step.Id != NoteId))
            return;

        TranscriptTurnViewModel.Synchronize(ToolCalls,
        [
            WorkStepViewModel.Create(new RemoteWorkStep
            {
                Id = NoteId,
                Name = text,
                Icon = TranscriptIcons.Mixed,
                Status = isFailure ? "Failed" : "InProgress"
            }, ReadStepAsync)
        ]);
    }
}

/// <summary>A step a live card lists, or the plan it follows.</summary>
public sealed record WorkPreview(
    string Label,
    string? Detail,
    string IconKey,
    DateTimeOffset? RunningSince,
    IReadOnlyList<WorkPlanStep>? Steps = null) : IActivityPreview
{
    public bool IsCommand => IconKey == TranscriptIcons.Terminal;
    public bool HasSteps => Steps is not null;
    IEnumerable? IActivityPreview.Steps => Steps;

    public bool Equals(WorkPreview? other) =>
        other is not null && Label == other.Label && Detail == other.Detail && IconKey == other.IconKey
        && RunningSince == other.RunningSince && (Steps ?? []).SequenceEqual(other.Steps ?? []);

    public override int GetHashCode() => HashCode.Combine(Label, Detail, IconKey, RunningSince);
}

public sealed record WorkPlanStep(string Title, bool IsDone, bool IsCurrent, bool IsFailed, bool IsBlocked) : IPlanStep
{
    public static WorkPlanStep From(RemotePlanStep step) =>
        new(step.Title, step.State == "done", step.State == "current", step.State == "failed", step.State == "blocked");
}

/// <summary>One step inside a card, drawn by its own row.</summary>
public abstract partial class WorkStepViewModel : ObservableObject
{
    private readonly Func<string, Task<RemoteWorkStep?>>? _readWhole;
    private RemoteWorkStep _listed;
    private bool _isReading;
    private bool _wasRead;
    private bool _wasReadEnded;
    private bool _hasMore;

    [ObservableProperty] private bool _isExpanded;

    private protected WorkStepViewModel(RemoteWorkStep step, Func<string, Task<RemoteWorkStep?>>? readWhole)
    {
        Id = step.Id;
        _readWhole = readWhole;
        _listed = step;
        Update(step);
    }

    public string Id { get; }

    public static WorkStepViewModel Create(RemoteWorkStep step, Func<string, Task<RemoteWorkStep?>>? readWhole) => step switch
    {
        { Plan: not null } => new PlanStepsViewModel(step),
        { Command: not null } => new TerminalStepViewModel(step, readWhole),
        _ => new ToolStepViewModel(step, readWhole)
    };

    internal bool CanShow(RemoteWorkStep step) => Id == step.Id && this switch
    {
        PlanStepsViewModel => step.Plan is not null,
        TerminalStepViewModel => step is { Command: not null, Plan: null },
        _ => step is { Command: null, Plan: null }
    };

    /// <summary>Shows the step as its card lists it now.</summary>
    internal void Update(RemoteWorkStep step)
    {
        _listed = step;
        ShowRow(step);
        // The beginning of a long step never replaces the whole of it.
        if (!step.HasMore || !_wasRead)
            ShowDetails(step);
        // Nothing about a step changes once it ended, so read whole since then, it isn't read again.
        _hasMore = step.HasMore && !(_wasReadEnded && HasEnded(step));
        ReadIfOpen();
    }

    private void ShowWhole(RemoteWorkStep step, RemoteWorkStep asked)
    {
        // The row changed while it was read, so its row is newer than this answer, and there may be more to it by now.
        var isStale = !ReferenceEquals(asked, _listed);
        if (isStale && !_hasMore)
            return;

        ShowDetails(step);
        _wasRead = true;
        if (isStale)
        {
            ReadIfOpen();
            return;
        }

        ShowRow(step);
        _hasMore = false;
        _wasReadEnded = HasEnded(step);
    }

    private static bool HasEnded(RemoteWorkStep step) =>
        step.Status != nameof(StrataAiToolCallStatus.InProgress) && !step.IsInBackground;

    private protected abstract void ShowRow(RemoteWorkStep step);

    private protected abstract void ShowDetails(RemoteWorkStep step);

    private protected static StrataAiToolCallStatus StatusOf(RemoteWorkStep step) =>
        Enum.TryParse<StrataAiToolCallStatus>(step.Status, out var status) ? status : StrataAiToolCallStatus.Completed;

    partial void OnIsExpandedChanged(bool value) => ReadIfOpen();

    private void ReadIfOpen()
    {
        if (IsExpanded && _hasMore && !_isReading && _readWhole is not null)
            _ = ReadAsync(_readWhole);
    }

    private async Task ReadAsync(Func<string, Task<RemoteWorkStep?>> readWhole)
    {
        _isReading = true;
        var asked = _listed;
        RemoteWorkStep? whole = null;
        try
        {
            whole = await readWhole(Id);
        }
        catch (Exception ex)
        {
            // The row still shows the beginning; opening it again tries again.
            Trace.TraceWarning($"[Mobile] Could not read a step of a work card: {ex}");
        }
        finally
        {
            _isReading = false;
        }

        if (whole is not null)
            ShowWhole(whole, asked);
    }
}

public sealed partial class ToolStepViewModel : WorkStepViewModel, IToolCall
{
    [ObservableProperty] private string _toolName = "";
    [ObservableProperty] private string? _liveDetail;
    [ObservableProperty] private string _iconKey = TranscriptIcons.Tool;
    [ObservableProperty] private bool _isCompact;
    [ObservableProperty] private StrataAiToolCallStatus _status = StrataAiToolCallStatus.Completed;
    [ObservableProperty] private double _durationMs;
    [ObservableProperty] private DateTimeOffset? _runningSince;
    [ObservableProperty] private string? _inputParameters;
    [ObservableProperty] private string? _resultText;

    internal ToolStepViewModel(RemoteWorkStep step, Func<string, Task<RemoteWorkStep?>>? readWhole) : base(step, readWhole)
    {
    }

    public string? ProgressText => null;
    public ICommand? HeaderCommand => null;
    public ICommand? ShowDiffCommand => null;
    public bool HasDiff => false;

    private protected override void ShowRow(RemoteWorkStep step)
    {
        ToolName = step.Name ?? "";
        LiveDetail = step.Detail;
        IconKey = step.Icon ?? TranscriptIcons.Tool;
        IsCompact = step.IsCompact;
        Status = StatusOf(step);
        DurationMs = step.DurationMs ?? 0;
        RunningSince = step.StartedAt;
    }

    private protected override void ShowDetails(RemoteWorkStep step)
    {
        InputParameters = Strings.LocalizeMobileTruncation(step.Parameters);
        ResultText = Strings.LocalizeMobileTruncation(step.Result);
    }
}

public sealed partial class TerminalStepViewModel : WorkStepViewModel, ITerminalStep
{
    [ObservableProperty] private string _toolName = "";
    [ObservableProperty] private string _command = "";
    [ObservableProperty] private string _output = "";
    [ObservableProperty] private StrataAiToolCallStatus _status = StrataAiToolCallStatus.Completed;
    [ObservableProperty] private bool _isRunningInBackground;
    [ObservableProperty] private double _durationMs;
    [ObservableProperty] private DateTimeOffset? _runningSince;

    internal TerminalStepViewModel(RemoteWorkStep step, Func<string, Task<RemoteWorkStep?>>? readWhole) : base(step, readWhole)
    {
    }

    private protected override void ShowRow(RemoteWorkStep step)
    {
        ToolName = step.Name ?? "";
        Status = StatusOf(step);
        IsRunningInBackground = step.IsInBackground;
        DurationMs = step.DurationMs ?? 0;
        RunningSince = step.StartedAt;
    }

    private protected override void ShowDetails(RemoteWorkStep step)
    {
        Command = Strings.LocalizeMobileTruncation(step.Command) ?? "";
        Output = step.Output ?? "";
    }
}

/// <summary>A plan, listed as its steps.</summary>
public sealed partial class PlanStepsViewModel : WorkStepViewModel, IPlan
{
    [ObservableProperty] private IReadOnlyList<WorkPlanStep> _steps = [];

    internal PlanStepsViewModel(RemoteWorkStep step) : base(step, readWhole: null)
    {
    }

    IEnumerable IPlan.Steps => Steps;

    private protected override void ShowRow(RemoteWorkStep step)
    {
    }

    private protected override void ShowDetails(RemoteWorkStep step) => Steps = (step.Plan ?? []).Select(WorkPlanStep.From).ToList();
}

/// <summary>The "Worked for" line of a finished turn, folding the work before its answer.</summary>
public sealed partial class WorkSummaryItemViewModel : TranscriptItemViewModel, IWorkSummary
{
    private readonly Action _expansionChanged;

    [ObservableProperty] private string _label = "";
    [ObservableProperty] private bool _hasFailures;
    [ObservableProperty] private bool _isExpanded;

    internal WorkSummaryItemViewModel(RemoteWorkFold fold, Action expansionChanged) : base(fold.Id, "work")
    {
        _expansionChanged = expansionChanged;
        Update(fold);
    }

    public ObservableCollection<TranscriptItemViewModel> InnerItems { get; } = [];
    IEnumerable IWorkSummary.InnerItems => InnerItems;

    internal void Update(RemoteWorkFold fold)
    {
        Label = fold.Label;
        HasFailures = fold.HasFailures;
    }

    partial void OnIsExpandedChanged(bool value) => _expansionChanged();
}

/// <summary>The files a turn changed, listed after its answer.</summary>
public sealed partial class FileChangesItemViewModel : TranscriptItemViewModel, IFileChanges
{
    private IReadOnlyList<RemoteFileChange>? _shown;

    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _totalStatsAdded = "";
    [ObservableProperty] private string _totalStatsRemoved = "";
    [ObservableProperty] private bool _hasTotalRemovals;
    [ObservableProperty] private IReadOnlyList<FileChangeViewModel> _fileChanges = [];

    internal FileChangesItemViewModel(string id) : base(id, "file-changes")
    {
    }

    IEnumerable IFileChanges.FileChanges => FileChanges;

    internal void Update(IReadOnlyList<RemoteFileChange> changes, int count)
    {
        if (ReferenceEquals(changes, _shown))
            return;

        _shown = changes;
        FileChanges = changes.Select(static change => new FileChangeViewModel(change)).ToList();
        var removed = changes.Sum(static change => change.LinesRemoved);
        TotalStatsAdded = $"+{changes.Sum(static change => change.LinesAdded)}";
        TotalStatsRemoved = $"\u2212{removed}";
        HasTotalRemovals = removed > 0;
        Label = count == 1 ? Strings.Get("FileChangedOne") : Strings.Get("FileChangedMany", count);
    }
}

public sealed class FileChangeViewModel(RemoteFileChange change) : ObservableObject, IFileChange
{
    public string FilePath => change.Path;
    public string FileName => change.FileName;
    public string? DirectoryHint { get; } = FilePaths.CompactDirectory(FilePaths.DirectoryOf(change.Path));

    public string IconKey => change.Operation switch
    {
        "Created" => TranscriptIcons.Create,
        "Deleted" => TranscriptIcons.Delete,
        _ => TranscriptIcons.Edit
    };

    public string StatsAdded => $"+{change.LinesAdded}";
    public string StatsRemoved => $"\u2212{change.LinesRemoved}";
    public bool HasRemovals => change.LinesRemoved > 0;
    public ICommand? ShowDiffCommand => null;
}