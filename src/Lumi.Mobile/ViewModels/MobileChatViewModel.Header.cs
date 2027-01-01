using System.Diagnostics;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Features;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

// The chat's header and what its cards ask of the PC, and a chat that is held.
public sealed partial class MobileChatViewModel : IContinuation
{
    /// <summary>Who the chat is, and what its pills and their cards show.</summary>
    public ChatHeaderViewModel Header { get; }

    /// <summary>The PC holds the chat's work until it is resumed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    private bool _isPaused;

    private Guid? _pauseId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPauseChat))]
    private bool? _runtimeCanPause;

    /// <summary>How the PC says a chat stands whose work is held or broke off. One that can't change it doesn't say.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowContinuationStatus), nameof(IsResumePending), nameof(IsContinuationPending),
        nameof(PauseStatusTitle), nameof(PauseStatusDescription))]
    private RemoteContinuation _continuation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseStatusDescription))]
    private string? _continuationDetail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseStatusTitle), nameof(PauseStatusDescription))]
    private bool _isStrategyInterrupted;

    public bool ShowContinuationStatus => Continuation != RemoteContinuation.None;
    public bool IsResumePending => Continuation == RemoteContinuation.Resuming;
    public bool IsContinuationPending => Continuation is RemoteContinuation.Pausing or RemoteContinuation.Resuming;
    public string PauseStatusTitle => IsStrategyInterrupted && !IsResumePending ? MobileStrategies.InterruptedTitle :
        ComposerWords.PauseTitle(IsHeld, Continuation == RemoteContinuation.Pausing, IsResumePending);
    public string PauseStatusDescription => ContinuationDetail
        ?? (IsStrategyInterrupted && !IsResumePending ? MobileStrategies.InterruptedDescription :
            ComposerWords.PauseDescription(IsHeld, Continuation == RemoteContinuation.Pausing, IsResumePending));
    bool IContinuation.IsPaused => IsPaused && _pauseId is not null;
    ICommand IContinuation.StopGenerationCommand => CancelPausedTaskCommand;
    ICommand IContinuation.ResumeChatCommand => ResumeChatCommand;
    ICommand? IContinuation.SkipConnectorStartupCommand => null;

    private bool IsHeld => Continuation is RemoteContinuation.Pausing or RemoteContinuation.Paused;

    [RelayCommand]
    private async Task CancelPausedTaskAsync()
    {
        if (AwaitsPc || !IsHeld || !IsPaused || _pauseId is not { } pauseId)
            return;

        var surface = CurrentSurface;
        var activation = _surfaceActivationGeneration;
        var host = Volatile.Read(ref _hostGeneration);
        ContinuationDetail = null;
        var error = await AskPcAsync(new RemoteCommand(RemoteProtocol.Actions.CancelPausedTask)
            .With("pauseId", pauseId.ToString()));
        if (IsCurrentHost(host) && IsCurrentSurfaceActivation(surface, activation) && _pauseId == pauseId && error is not null)
            ContinuationDetail = error;
    }

    /// <summary>Goes on with a chat that is held, or with a reply that broke off.</summary>
    [RelayCommand]
    private Task ResumeChatAsync() => SetPausedAsync(false);

    [RelayCommand]
    private Task PauseChatAsync() => SetPausedAsync(true);

    /// <summary>The bar says at once what was asked for, and why when the PC can't. The PC's next status has the outcome.</summary>
    private async Task SetPausedAsync(bool paused)
    {
        var (chatId, before) = (ChatId, Continuation);
        ContinuationDetail = null;
        Continuation = paused ? RemoteContinuation.Pausing : RemoteContinuation.Resuming;
        var error = await AskPcAsync(new RemoteCommand(RemoteProtocol.Actions.SetChatPaused).With("paused", paused ? "true" : "false"));
        if (error is null || ChatId != chatId)
            return;

        Continuation = before;
        if (ShowContinuationStatus)
            ContinuationDetail = error;
        else
            ErrorText = error;
    }

    internal bool WorksInRepository => HasChat && TryGetSelectedProject(out var project) && project.IsCodingProject;

    /// <summary>The step Lumi is at, as its live card names it.</summary>
    internal string? LiveActivityLabel => IsWorking && Turns.Count > 0
        ? Turns[^1].Items.OfType<IToolGroup>().LastOrDefault(static group => group.IsActive)?.Label
        : null;

    /// <summary>The agents with a line in the transcript that is loaded, also one folded away.</summary>
    internal IEnumerable<AgentRunViewModel> Agents =>
        Turns.SelectMany(static turn => turn.AllItems).OfType<WorkCardViewModel>().SelectMany(static card => card.Agents);

    internal AgentRunViewModel? FindAgent(string id) => Agents.FirstOrDefault(agent => agent.Id == id);

    /// <summary>What still runs is listed over the chat.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isRunningSheetOpen;

    [RelayCommand]
    private void OpenRunning() => IsRunningSheetOpen = true;

    partial void OnIsRunningSheetOpenChanged(bool value) => Header.SetRunningOpen(value);

    partial void OnIsContextSheetOpenChanged(bool value) => Header.SetContextOpen(value);

    /// <summary>"37% · Default" beside Context window in the chat's details.</summary>
    public string ContextRowText => !HasContextUsage ? ContextWindowLabel
        : HasContextWindowTiers ? $"{Header.ContextUsagePercent}% · {ContextWindowLabel}"
        : $"{Header.ContextUsagePercent}%";

    /// <summary>There is something to say about the context window or its cost, or a size to choose.</summary>
    public bool CanOpenContext => HasContextWindowTiers || HasContextUsage || SessionCost is not null || ShowsCopilotUsage;

    internal Task<string?> CompactContextAsync() => AskPcAsync(new RemoteCommand(RemoteProtocol.Actions.CompactContext));

    /// <summary>Sends an action on the open chat. Null when the PC took it, else why it didn't.</summary>
    private async Task<string?> AskPcAsync(RemoteCommand command)
    {
        try
        {
            var result = await _sink.SendCommandAsync(command.With("chatId", ChatId.ToString()));
            return result.Ok ? null : result.Error ?? Strings.Get("ActionIncomplete");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] {command.Action} did not reach the PC: {ex}");
            return Strings.Get("ActionIncomplete");
        }
    }
}