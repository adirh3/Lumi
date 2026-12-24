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
/// Reads what a card of Lumi's work holds, or one of its steps whole; of a fold, the rows after the one named instead
/// of a step. Null when the PC has it no more or can't be reached.
/// </summary>
public delegate Task<RemoteActivityDetails?> WorkReader(string cardId, string? stepId);

/// <summary>What the cards of a chat ask of it.</summary>
/// <param name="ReadAsync">Reads what a card holds.</param>
/// <param name="OpenWorkChanged">A card Lumi is at opened or closed, so other text is to be streamed.</param>
/// <param name="OpensLikePc">
/// A desktop's window opens what the PC's own transcript opens by itself (<see cref="RemoteWorkCard.IsOpen"/>). A phone,
/// with less room and a battery, leaves it to a tap.
/// </param>
public sealed record WorkSource(WorkReader ReadAsync, Action? OpenWorkChanged = null, bool OpensLikePc = false)
{
    /// <summary>Makes the rows a fold covers, keeping those it already shows.</summary>
    internal Func<IReadOnlyList<TranscriptItemViewModel>, IReadOnlyList<RemoteTranscriptItem>, List<TranscriptItemViewModel>>? MergeRows { get; init; }
}

/// <summary>
/// A card of Lumi's work, as the PC made it (<see cref="RemoteWorkCard"/>). The templates that draw it are the
/// desktop's own (Lumi.ChatUI) and know it only by its contract. What it holds is read from the PC when it opens,
/// and again when that changed while it is open. What grows by the word is streamed meanwhile.
/// </summary>
public abstract partial class WorkCardViewModel : TranscriptItemViewModel
{
    /// <summary>A PC nearby answers sooner, so a card usually opens straight onto what it holds.</summary>
    private static readonly TimeSpan LoadingNoteDelay = TimeSpan.FromMilliseconds(300);

    private long _version;
    private long _askedVersion;
    private long? _heldVersion;
    private bool _readFailed;
    private bool _isReading;
    private bool _isDisposed;
    private bool _isOpenOnPc;
    private bool _openedItself;

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isExpanded;

    private protected WorkCardViewModel(RemoteTranscriptItem row, WorkSource? source) : base(row) => Source = source;

    internal WorkSource? Source { get; }

    public static WorkCardViewModel Create(RemoteTranscriptItem row, WorkSource? source)
    {
        WorkCardViewModel card = row.Cards![0].Kind switch
        {
            RemoteProtocol.WorkCardKinds.Reasoning => new ReasoningCardViewModel(row, source),
            RemoteProtocol.WorkCardKinds.Step => new StepCardViewModel(row, source),
            RemoteProtocol.WorkCardKinds.Fold => new WorkSummaryItemViewModel(row, source),
            _ => new WorkGroupViewModel(row, source)
        };
        card.Update(row);
        return card;
    }

    /// <summary>Whether this can go on showing the card, which a step that ended or was joined by another may not.</summary>
    internal bool CanShow(RemoteWorkCard card) => card.Kind switch
    {
        RemoteProtocol.WorkCardKinds.Reasoning => this is ReasoningCardViewModel,
        RemoteProtocol.WorkCardKinds.Step => this is StepCardViewModel,
        RemoteProtocol.WorkCardKinds.Fold => this is WorkSummaryItemViewModel,
        _ => this is WorkGroupViewModel
    };

    /// <summary>The user has it open, so it stays open when it folds or becomes another kind of card.</summary>
    internal virtual bool IsOpen => IsExpanded && !_openedItself;

    /// <summary>
    /// What it shows that grows by the word: the ids by which the PC streams it (<see cref="RemoteEventSubscription.OpenWork"/>),
    /// first what it says by then, so it isn't read again until it ended.
    /// </summary>
    internal virtual IEnumerable<string> OpenWork => [];

    /// <summary>Shows words the PC streamed to one of its <see cref="OpenWork"/>.</summary>
    internal virtual void ShowStreamed(RemoteStreamDelta delta)
    {
    }

    public sealed override void Update(RemoteTranscriptItem row)
    {
        var card = row.Cards![0];
        _version = card.DetailVersion;
        IsActive = card.IsActive;
        Show(card);
        if (Source?.OpensLikePc == true && card.IsOpen != _isOpenOnPc)
        {
            _isOpenOnPc = card.IsOpen;
            // It closes with the PC's too, unless the user took over.
            if (card.IsOpen ? !IsExpanded : _openedItself)
            {
                IsExpanded = card.IsOpen;
                _openedItself = card.IsOpen;
            }
        }

        ReadIfOpen();
        RetryFailedRead();
    }

    /// <summary>The PC answers again, so an open card asks for what didn't come before.</summary>
    internal virtual void RetryFailedRead()
    {
        if (_readFailed)
            ReadIfOpen(again: true);
    }

    /// <summary>Takes the place of a card the user had open, as a step does that ended or was joined by another.</summary>
    internal virtual void OpenInPlaceOf(WorkCardViewModel card) => IsExpanded = true;

    /// <summary>Shows the card itself, which says nothing of what it holds.</summary>
    private protected abstract void Show(RemoteWorkCard card);

    /// <summary>Shows what was read. False when there was nothing for this card.</summary>
    private protected abstract bool ShowHeld(RemoteActivityDetails details);

    /// <summary>Whether what was read is what the card holds by now, as it hasn't changed since it was asked for.</summary>
    private protected bool IsReadCurrent => _askedVersion == _version;

    /// <summary>The last row it has of a fold, which only what follows is read of.</summary>
    private protected virtual string? LastRead => null;

    /// <summary>Says something in place of what the card holds: that it is on its way, or didn't come.</summary>
    private protected abstract void ShowNote(string text, bool isFailure);

    internal async Task<RemoteWorkStep?> ReadStepAsync(string stepId) =>
        Source is not null && !_isDisposed && await Source.ReadAsync(Id, stepId) is { Steps: [var step, ..] } ? step : null;

    private protected virtual void OnOpenChanged()
    {
    }

    partial void OnIsExpandedChanged(bool value)
    {
        _openedItself = false;
        _readFailed = false;
        OnOpenChanged();
        ReadIfOpen();
        if (IsActive)
            Source?.OpenWorkChanged?.Invoke();
    }

    private protected void ReadIfOpen(bool again = false)
    {
        if (IsExpanded && Source is not null && !_isReading && !_isDisposed && (again || _heldVersion != _version))
            _ = ReadAsync();
    }

    private async Task ReadAsync()
    {
        _isReading = true;
        _askedVersion = _version;
        // What it showed before stays until there is something newer.
        var note = _heldVersion is null && !_readFailed
            ? DispatcherTimer.RunOnce(() => ShowNote(Strings.Get("LoadingDetails"), isFailure: false), LoadingNoteDelay)
            : null;
        RemoteActivityDetails? details = null;
        try
        {
            details = await Source!.ReadAsync(Id, LastRead);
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

        // Closed meanwhile, it is read when it opens again.
        if (_isDisposed || !IsExpanded)
            return;
        if (details is not null && ShowHeld(details))
        {
            _heldVersion = _askedVersion;
            _readFailed = false;
            ReadIfOpen();
            return;
        }

        // Opening it again, or the next word from the PC, tries again.
        _readFailed = true;
        if (_heldVersion is null)
            ShowNote(Strings.Get("ActivityDetailsFailed"), isFailure: true);
    }

    public override void Dispose()
    {
        _isDisposed = true;
        base.Dispose();
    }
}

public sealed partial class ReasoningCardViewModel : WorkCardViewModel, IReasoning
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary))] private string? _firstLine;
    [ObservableProperty] private string _content = "";
    private string _text = "";

    /// <summary>Hidden while the card is open, where the whole text shows.</summary>
    public string? Summary => IsExpanded ? null : FirstLine;

    internal ReasoningCardViewModel(RemoteTranscriptItem row, WorkSource? source) : base(row, source)
    {
    }

    internal override IEnumerable<string> OpenWork => IsActive && IsExpanded ? [Id] : [];

    internal override void ShowStreamed(RemoteStreamDelta delta)
    {
        // Words went missing on the way, so it is read as it is by now.
        if (!TryShow(delta))
            ReadIfOpen(again: true);
    }

    private bool TryShow(RemoteStreamDelta delta)
    {
        if (MobileChatViewModel.MergeStreamChunk(_text, delta, int.MaxValue, out var text) == StreamDeltaOutcome.Gap)
            return false;
        _text = text;
        Content = Strings.LocalizeMobileTruncation(text) ?? "";
        return true;
    }

    private protected override void Show(RemoteWorkCard card) => FirstLine = card.Meta;

    private protected override bool ShowHeld(RemoteActivityDetails details)
    {
        if (details.Text is not { } text)
            return false;
        // Words streamed since it was asked are newer than an answer they go on from. But what a thought ended with is
        // all of it, though a model's last words may have been blank lines its final text leaves out.
        if (!IsActive && IsReadCurrent)
            _text = "";
        return TryShow(new RemoteStreamDelta { Offset = -1, Text = text });
    }

    private protected override void ShowNote(string text, bool isFailure)
    {
        if (_text.Length == 0)
            Content = text;
    }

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
    private string? _note;

    internal StepCardViewModel(RemoteTranscriptItem row, WorkSource? source) : base(row, source)
    {
    }

    public bool HasDetails => InputParameters is not null || ResultText is not null;
    public bool IsPlan => Plan is not null;
    public bool IsTerminal => TerminalCommand is not null;
    public ICommand? HeaderCommand => null;
    public ICommand? ShowDiffCommand => null;
    public bool HasDiff => false;
    public IImageStep? ImageStep => null;

    /// <summary>What the step showed while it was at work stays there until the whole of it is read.</summary>
    internal override void OpenInPlaceOf(WorkCardViewModel card)
    {
        switch ((card as WorkGroupViewModel)?.SingleTool)
        {
            case TerminalStepViewModel command:
                TerminalCommand = command.Command;
                TerminalOutput = command.Output;
                break;
            case ToolStepViewModel tool:
                InputParameters = tool.InputParameters;
                ResultText = tool.ResultText;
                break;
            case PlanStepsViewModel plan:
                Plan = plan;
                break;
        }

        base.OpenInPlaceOf(card);
    }

    private protected override void Show(RemoteWorkCard card)
    {
        Label = card.Label ?? "";
        Meta = card.Meta;
        IconKey = card.Icon ?? TranscriptIcons.Tool;
        HasError = card.HasFailures;
    }

    private protected override bool ShowHeld(RemoteActivityDetails details)
    {
        if (details.Steps is not [var step, ..])
            return false;

        InputParameters = Strings.LocalizeMobileTruncation(step.Parameters);
        ResultText = Strings.LocalizeMobileTruncation(step.Result);
        Plan = step.Plan is null ? null : (IPlan)WorkStepViewModel.Create(step, this);
        TerminalCommand = Strings.LocalizeMobileTruncation(step.Command);
        TerminalOutput = step.Output;
        return true;
    }

    private protected override void ShowNote(string text, bool isFailure)
    {
        // What it showed while it was at work says more.
        if (InputParameters is null && ResultText == _note && !IsPlan && !IsTerminal)
            ResultText = _note = text;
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

    internal WorkGroupViewModel(RemoteTranscriptItem row, WorkSource? source) : base(row, source)
    {
    }

    public ObservableCollection<WorkStepViewModel> ToolCalls { get; } = [];
    public bool HasActivityPreview => ActivityPreview.Count > 0;

    object? IToolGroup.SingleTool => SingleTool;
    IEnumerable IToolGroup.ActivityPreview => ActivityPreview;
    IEnumerable IToolGroup.ToolCalls => ToolCalls;

    internal override bool IsOpen => IsSingleTool ? SingleTool?.IsOpen == true : base.IsOpen;

    internal override IEnumerable<string> OpenWork =>
        ShownSteps.Where(static step => step.IsConsoleAtWork).Select(static step => step.Id);

    private IEnumerable<WorkStepViewModel> ShownSteps => IsSingleTool ? [SingleTool!] : IsExpanded ? ToolCalls : [];

    internal override void ShowStreamed(RemoteStreamDelta delta) =>
        ShownSteps.FirstOrDefault(step => step.Id == delta.ItemId)?.ShowStreamed(delta);

    /// <summary>As on the desktop, a card opens onto closed steps.</summary>
    private protected override void OnOpenChanged()
    {
        if (IsExpanded)
            return;
        foreach (var step in ToolCalls)
            step.IsExpanded = false;
    }

    private protected override void Show(RemoteWorkCard card)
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
                SingleTool = WorkStepViewModel.Create(step, this);
            IsSingleTool = true;
            ActivityPreview = [];
            AdditionalActivityLabel = null;
            return;
        }

        // As on the desktop, a step the user has open stays open in the card another step makes of it. Whether one the PC
        // opened does is the PC's to say.
        if (SingleTool is { IsExpanded: true } open)
        {
            TranscriptTurnViewModel.Synchronize(ToolCalls, [open]);
            if (open.IsOpen)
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
                row = WorkStepViewModel.Create(step, this);
            rows.Add(row);
        }

        TranscriptTurnViewModel.Synchronize(ToolCalls, rows);
        if (OpenWork.Any())
            Source?.OpenWorkChanged?.Invoke();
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
            }, this)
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
    private readonly WorkCardViewModel _card;
    private RemoteWorkStep _listed;
    private bool _isOpenOnPc;
    private bool _openedItself;
    private bool _isReading;
    private bool _wasRead;
    private bool _wasReadEnded;
    private bool _hasMore;
    private bool _isStreamed;

    [ObservableProperty] private bool _isExpanded;

    private protected WorkStepViewModel(RemoteWorkStep step, WorkCardViewModel card)
    {
        Id = step.Id;
        _card = card;
        _listed = step;
    }

    public string Id { get; }

    public static WorkStepViewModel Create(RemoteWorkStep step, WorkCardViewModel card)
    {
        WorkStepViewModel row = step switch
        {
            { Plan: not null } => new PlanStepsViewModel(step, card),
            { Command: not null } => new TerminalStepViewModel(step, card),
            _ => new ToolStepViewModel(step, card)
        };
        row.Update(step);
        return row;
    }

    internal bool CanShow(RemoteWorkStep step) => Id == step.Id && this switch
    {
        PlanStepsViewModel => step.Plan is not null,
        TerminalStepViewModel => step is { Command: not null, Plan: null },
        _ => step is { Command: null, Plan: null }
    };

    /// <summary>The user has it open.</summary>
    internal bool IsOpen => IsExpanded && !_openedItself;

    /// <summary>An open console whose command still prints, which the PC streams.</summary>
    internal bool IsConsoleAtWork => IsExpanded && this is TerminalStepViewModel && !HasEnded(_listed);

    /// <summary>
    /// The PC streams what it prints. That goes on from what was streamed before, which a read must not replace: of a long
    /// output each holds only the end, and not from the same place.
    /// </summary>
    private protected bool IsFollowed => _isStreamed && IsConsoleAtWork;

    /// <summary>Shows words the PC streamed for it.</summary>
    internal void ShowStreamed(RemoteStreamDelta delta)
    {
        // Some went missing on the way, so it is read as it is by now.
        _isStreamed = TryShowStreamed(delta);
        if (!_isStreamed)
            ReadIfOpen(again: true);
    }

    private protected virtual bool TryShowStreamed(RemoteStreamDelta delta) => true;

    /// <summary>Shows the step as its card lists it now.</summary>
    internal void Update(RemoteWorkStep step)
    {
        _listed = step;
        ShowRow(step);
        // The beginning of a long step never replaces the whole of it.
        if (!step.HasMore || !_wasRead)
            ShowDetails(step);
        // Nothing about a step changes once it ended, so read whole since then, it isn't read again.
        _hasMore = step.HasMore && !(_wasReadEnded && HasEnded(step)) && !IsFollowed;
        if (_card.Source?.OpensLikePc == true && step.IsOpen != _isOpenOnPc)
        {
            _isOpenOnPc = step.IsOpen;
            if (step.IsOpen ? !IsExpanded : _openedItself)
            {
                IsExpanded = step.IsOpen;
                _openedItself = step.IsOpen;
            }
        }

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

    partial void OnIsExpandedChanged(bool value)
    {
        _openedItself = false;
        _isStreamed = false;
        ReadIfOpen();
        if (this is TerminalStepViewModel && !HasEnded(_listed))
            _card.Source?.OpenWorkChanged?.Invoke();
    }

    private void ReadIfOpen(bool again = false)
    {
        if (IsExpanded && (_hasMore || again) && !_isReading)
            _ = ReadAsync();
    }

    private async Task ReadAsync()
    {
        _isReading = true;
        var asked = _listed;
        RemoteWorkStep? whole = null;
        try
        {
            whole = await _card.ReadStepAsync(Id);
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

    internal ToolStepViewModel(RemoteWorkStep step, WorkCardViewModel card) : base(step, card)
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

    internal TerminalStepViewModel(RemoteWorkStep step, WorkCardViewModel card) : base(step, card)
    {
    }

    private protected override bool TryShowStreamed(RemoteStreamDelta delta)
    {
        if (MobileChatViewModel.MergeStreamChunk(Output, delta, int.MaxValue, out var output) == StreamDeltaOutcome.Gap)
            return false;
        Output = output;
        return true;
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
        // Its card lists a command without what it printed.
        if (step.Output is { } output && !IsFollowed)
            Output = output;
    }
}

/// <summary>A plan, listed as its steps.</summary>
public sealed partial class PlanStepsViewModel : WorkStepViewModel, IPlan
{
    [ObservableProperty] private IReadOnlyList<WorkPlanStep> _steps = [];

    internal PlanStepsViewModel(RemoteWorkStep step, WorkCardViewModel card) : base(step, card)
    {
    }

    IEnumerable IPlan.Steps => Steps;

    private protected override void ShowRow(RemoteWorkStep step)
    {
    }

    private protected override void ShowDetails(RemoteWorkStep step) => Steps = (step.Plan ?? []).Select(WorkPlanStep.From).ToList();
}

/// <summary>The "Worked for" line over earlier work. The rows it folds stay on the PC until it opens.</summary>
public sealed partial class WorkSummaryItemViewModel : WorkCardViewModel, IWorkSummary
{
    private const string NoteId = "note";
    private string? _lastRead;

    [ObservableProperty] private string _label = "";
    [ObservableProperty] private bool _hasFailures;

    internal WorkSummaryItemViewModel(RemoteTranscriptItem row, WorkSource? source) : base(row, source)
    {
    }

    public ObservableCollection<TranscriptItemViewModel> InnerItems { get; } = [];
    IEnumerable IWorkSummary.InnerItems => InnerItems;

    private protected override void Show(RemoteWorkCard card)
    {
        Label = card.Label ?? "";
        HasFailures = card.HasFailures;
    }

    private protected override bool ShowHeld(RemoteActivityDetails details)
    {
        if (details.Rows is not { } rows || Source?.MergeRows is not { } merge)
            return false;

        var kept = details.After is { } last ? InnerItems.TakeWhile(row => row.Id != last).Count() + 1 : 0;
        var shown = InnerItems.Skip(kept).ToList();
        var read = merge(shown, rows.SelectMany(TurnRows.RowsOf).ToList());
        // A card that folded in here since it was asked isn't among them. It stays until it is.
        var newer = IsReadCurrent ? [] : shown.Where(row => row.Id != NoteId).ExceptBy(read.Select(static row => row.Id), static row => row.Id);
        TranscriptTurnViewModel.Replace(InnerItems, [.. InnerItems.Take(kept), .. read, .. newer]);
        _lastRead = read.LastOrDefault()?.Id ?? _lastRead;
        return true;
    }

    // Finished work stays as it is, so a line that is open while more folds behind it reads only that.
    private protected override string? LastRead => _lastRead;

    private protected override void ShowNote(string text, bool isFailure)
    {
        // The rows it opened around say more.
        if (InnerItems.Any(static row => row.Id != NoteId))
            return;

        var note = new RemoteWorkCard
        {
            Id = NoteId, Kind = RemoteProtocol.WorkCardKinds.Step, Label = text, Icon = TranscriptIcons.Mixed, HasFailures = isFailure
        };
        TranscriptTurnViewModel.Replace(InnerItems, [Create(TurnRows.RowOf(note), source: null)]);
    }

    internal override void RetryFailedRead()
    {
        base.RetryFailedRead();
        foreach (var card in InnerItems.OfType<WorkCardViewModel>().ToList())
            card.RetryFailedRead();
    }

    /// <summary>Opens with rows that were in view until now, which stay as they are while the rest is read.</summary>
    internal void OpenAround(IEnumerable<TranscriptItemViewModel> rows)
    {
        foreach (var row in rows)
        {
            // Read before, it has a row of its own for this one, which the one the user was in takes the place of.
            if (InnerItems.FirstOrDefault(inner => inner.Id == row.Id) is { } copy)
                InnerItems[InnerItems.IndexOf(copy)] = row;
            else
                InnerItems.Add(row);
        }

        IsExpanded = true;
    }

    /// <summary>Hands its rows to the fold that took its place.</summary>
    internal IReadOnlyList<TranscriptItemViewModel> TakeRows()
    {
        var rows = InnerItems.Where(static row => row.Id != NoteId).ToList();
        InnerItems.Clear();
        _lastRead = null;
        return rows;
    }

    public override void Dispose()
    {
        base.Dispose();
        TranscriptTurnViewModel.Replace(InnerItems, []);
    }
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