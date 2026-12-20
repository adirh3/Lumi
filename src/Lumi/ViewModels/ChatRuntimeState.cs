using CommunityToolkit.Mvvm.Input;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

internal enum ContextTokenLimitSource
{
    Unknown,
    Catalog,
    Session
}

/// <summary>A model pick waiting for the running turn to end.</summary>
/// <param name="SessionModelId">The selected session model id the runtime reports when the switch applies.</param>
/// <param name="QueueIds">The runtime's queue items holding the switch.</param>
/// <param name="NeedsNewSession">
/// No switch is queued: a session refresh is already pending (for example after editing accounts or
/// toggling Use only your own accounts mid-reply), so the next message's session applies the pick.
/// </param>
internal sealed record PendingModelSwitch(
    string SessionModelId, IReadOnlyList<string> QueueIds, bool NeedsNewSession = false, string? SelectionToken = null);

internal sealed class ChatRuntimeState
{
    private bool _isBusy;
    private bool _isSessionActive;
    private long _lastSessionActivityUtcTicks = DateTimeOffset.UtcNow.UtcTicks;

    public DateTimeOffset LastSessionActivityUtc
    {
        get => new(Interlocked.Read(ref _lastSessionActivityUtcTicks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _lastSessionActivityUtcTicks, value.UtcTicks);
    }

    public Chat? Chat { get; init; }
    public IReadOnlyDictionary<string, string>? AgentModels { get; set; }

    public ChatPauseGate PauseGate { get; } = new();

    /// <summary>Main-assistant activity only. Background work never makes the assistant busy.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy == value)
                return;

            _isBusy = value;
            LastSessionActivityUtc = DateTimeOffset.UtcNow;
            if (value)
                IsSessionActive = true;
            // An inbox turn only replaces the previous reply if it actually has something to say.
            Chat?.SetRunning(value, keepLastReply: BackgroundTurn is { Wake.Activity: not null } run
                && run.TurnSequence == LifecycleTurnSequence);
        }
    }

    /// <summary>
    /// Session work survives assistant.idle. Only session.idle, a completed stop, or a terminal
    /// failure releases it; display readiness must never determine resource ownership.
    /// </summary>
    public bool IsSessionActive
    {
        get => _isSessionActive;
        set
        {
            if (_isSessionActive != value)
                LastSessionActivityUtc = DateTimeOffset.UtcNow;
            _isSessionActive = value;
            if (Chat is not null)
                Chat.IsSessionActive = value;
        }
    }

    public bool IsStreaming { get; set; }

    /// <summary>
    /// Tracks the main assistant turn independently of presentation-only streaming updates such as
    /// compaction. Child-agent turn boundaries must not clear the main turn's state.
    /// </summary>
    public bool TurnInProgress { get; set; }
    public bool IsContinuationTurn { get; set; }
    public bool IsComposerAutopilot { get; set; }
    public bool NeedsInteractiveModeRestore { get; set; }
    public Task? InteractiveModeRestore { get; set; }

    public bool IsPreparingModelForTurn { get; set; }

    public string StatusText { get; set; } = string.Empty;
    public IRelayCommand? SkipConnectorStartup { get; set; }

    public long TotalInputTokens { get; set; }

    public long TotalOutputTokens { get; set; }

    public long CopilotUsageReadVersion { get; set; }

    /// <summary>Latest authoritative session context token count.</summary>
    public long ContextCurrentTokens { get; set; }

    public bool HasExactContextUsage { get; set; }

    /// <summary>Context window token limit from the active session, or catalog fallback before a session reports usage.</summary>
    public long ContextTokenLimit { get; set; }

    public ContextTokenLimitSource ContextTokenLimitSource { get; set; }

    public string? ContextTokenLimitModelId { get; set; }

    public string? ContextTokenLimitTier { get; set; }

    public string? ActiveModelId { get; set; }

    public long? ProviderSettingsVersion { get; set; }

    /// <summary>The version of the sources this chat's session was last told about.</summary>
    public long? SourcesVersion { get; set; }

    public bool SessionDisableGitHubCapi { get; set; }

    /// <summary>BYOK model entry ids registered when the cached session opened; null when not tracked.</summary>
    public IReadOnlySet<string>? RegisteredByokModelIds { get; set; }

    public string? ActiveContextWindowTier { get; set; }

    /// <summary>
    /// A model picked while the assistant worked. The runtime switches models only between turns, so the
    /// pick waits for the running reply to end, or for "Switch now". Null when nothing waits.
    /// </summary>
    public PendingModelSwitch? PendingModelSwitch { get; set; }

    /// <summary>True while "Switch now" interrupts the running step to continue it on the picked model.</summary>
    public bool IsSwitchingModel { get; set; }

    /// <summary>Cancels a reconnect or restore before the resumed turn has its own cancellation source.</summary>
    public CancellationTokenSource? ResumeSetup { get; set; }
    public bool IsResuming => ResumeSetup is not null;

    public int ActiveToolCount { get; set; }

    /// <summary>Number of sub-agents currently executing. The SDK completes the wrapping
    /// <c>task</c> tool as soon as a sub-agent is spawned, so <see cref="ActiveToolCount"/>
    /// drops to 0 while the sub-agent keeps streaming. This counter keeps the session busy
    /// (and blocks session recovery/cleanup) until the sub-agent actually finishes.</summary>
    public int ActiveSubagentExecutionDepth;

    /// <summary>
    /// True after the SDK emits AssistantTurnStart for the current submitted prompt. Unlike
    /// <see cref="TurnInProgress"/>, this stays false during worktree/session/MCP setup, so "Send now"
    /// can defer its abort until there is a real turn to interrupt.
    /// </summary>
    public bool AssistantTurnStarted;

    /// <summary>
    /// A setup-time "Send now" request waiting for <see cref="AssistantTurnStarted"/>. The queued
    /// message is already moved to the front; once the event arrives Lumi aborts the first turn and
    /// drains that message through the ready session.
    /// </summary>
    public bool SendQueuedNowWhenTurnStarts;

    /// <summary>
    /// Expected user-message count after the current prompt has been handed to the SDK. This remains
    /// zero during worktree/session/MCP setup, even though the UI is already busy.
    /// </summary>
    public int PendingSessionUserMessageCount { get; set; }

    public int PendingAssistantMessageCount { get; set; }

    public long PendingTurnSequence { get; set; }

    public long LifecycleTurnSequence { get; set; }

    // Once the user participates, a later steer from another chat can't take their answer away.
    public bool ReplyToSenderOnly { get; private set; }

    public void BeginReply(ChatMessage? input) => ReplyToSenderOnly = input?.ReplyToSender == true;
    public void IncludeSteer(ChatMessage input)
    {
        ReplyToSenderOnly &= input.ReplyToSender;
        // A cold continuation may have only this input in its live tail. Keep the audience, not just the sender.
        input.ReplyToSender = ReplyToSenderOnly;
    }

    public Services.LocalApi.LocalChatTurn? LocalTurn { get; set; }

    /// <summary>The quiet job or internal activity behind this turn, if any.</summary>
    public BackgroundTurnState? BackgroundTurn { get; set; }

    /// <summary>
    /// A completed assistant reply waiting for <c>session.idle</c> (no attached background work or
    /// queued follow-up sends) before notifying the user. Cleared on the next turn or terminal stop/error.
    /// </summary>
    public ChatAttention? PendingReplyAttention { get; set; }

    public Guid? InteractionReceiptMessageId { get; set; }

    public CancellationTokenSource? PostToolReconciliationCts { get; set; }

    /// <summary>True while the SDK has background shells/agents in flight.
    /// Keeps the session alive without blocking the UI until session.idle arrives.</summary>
    public bool HasPendingBackgroundWork { get; set; }

    /// <summary>Async shells still running in the background for this chat (root tool-call id →
    /// authoritative start time). Unlike the transcript builder's transient maps, this survives
    /// transcript rebuilds, so switching away and back re-materializes the live terminal card in its
    /// running state (visible, expanded, correct elapsed clock) instead of a folded "finished" pill.</summary>
    public Dictionary<string, DateTimeOffset> RunningBackgroundShells { get; } = new(StringComparer.Ordinal);

    /// <summary>Detached commands (task ids) still running after a stop because Copilot refused to cancel
    /// them, or left running by another agent (<see cref="IAgentSession.KeptCommandIds"/>). They keep the session
    /// active through any later reply, until its task list no longer shows them running or the session ends. Like
    /// every detached command they run on their own, so they never count as background work a turn or a send
    /// waits for.</summary>
    public HashSet<string> KeptDetachedShellIds { get; } = new(StringComparer.Ordinal);

    public bool HasActiveWork => IsSessionActive || HasPendingBackgroundWork || HasActiveTurnWork;

    /// <summary>Only commands Copilot kept running through a stop keep the session active.</summary>
    public bool KeepsOnlyDetachedCommands
        => KeptDetachedShellIds.Count > 0 && !HasActiveTurnWork && !HasPendingBackgroundWork;

    public bool HasActiveTurnWork
        => IsBusy
           || IsStreaming
           || IsStopping
           || ActiveToolCount > 0
           || ActiveSubagentExecutionDepth > 0
           || PendingSessionUserMessageCount > 0
           || PauseGate.IsWaiting;

    /// <summary>
    /// The interrupt request and its UI cleanup own this barrier, not session events.
    /// A successful SDK abort need not emit session.idle (notably for background-only work).
    /// </summary>
    public bool IsStopping
        => StopOperation is { IsCompleted: false }
           || AbortOperation is { IsCompleted: false }
           || PauseResumeOperation is { IsCompleted: false };

    public Task<string?>? StopOperation { get; set; }

    public Task<string?>? PauseResumeOperation { get; set; }

    public Task<bool>? AbortOperation { get; set; }

    /// <summary>True when the user explicitly clicked Stop for the current turn.
    /// Unexpected SDK aborts must not be mistaken for this state.</summary>
    public bool ManualStopRequested { get; set; }

    /// <summary>A main-turn interrupt leaves the session's background agents and commands running.</summary>
    public bool StopMainTurnOnly { get; set; }

    /// <summary>Steers the user is taking back whose answer hasn't arrived. Guarded by the state's lock.</summary>
    public int SteerWithdrawalsInFlight { get; set; }

    /// <summary>
    /// The handling of an aborted turn that arrived while a steer was being taken back, held until the answer
    /// says whether taking it back interrupted that turn (the user's stop) or the abort was the runtime's own.
    /// Guarded by the state's lock.
    /// </summary>
    public List<Action>? HeldAbortHandling { get; set; }

    /// <summary>Copilot reported the session idle after the last stop's abort, so a turn it starts now is its
    /// own (to report a command it kept running, say), not the stopped one.</summary>
    public bool StoppedTurnIdle { get; set; }

    /// <summary>Commands were kept when the session last settled. Until it settles again, a turn ends at its
    /// idle, so the one Copilot starts to report that a kept command ended finishes as a reply, even when the
    /// activity poll let that command go before the turn began.</summary>
    public bool HadKeptCommands { get; set; }

    /// <summary>
    /// Armed when a normal turn-start user message is sent; the SDK echoes exactly one
    /// <c>UserMessageEvent</c> when the agent consumes that prompt. Steer-confirmation consumes (and clears)
    /// this flag on that first echo so the turn-start message is never mistaken for a steer consumption —
    /// steers are only ever injected AFTER the turn is already running. Reset at turn end / terminal so it
    /// can't leak into a later turn. UI-thread only.
    /// </summary>
    public bool ExpectTurnStartUserEcho { get; set; }

}

/// <summary>
/// A background turn in flight. Its outcome starts pending and becomes
/// notified as soon as anything is news, or quiet when the session goes idle after the agent reported
/// nothing new. Until it is decided it holds back what a reply would announce.
/// </summary>
internal sealed class BackgroundTurnState
{
    /// <summary>The message that woke the chat for the run.</summary>
    public required ChatMessage Wake { get; init; }

    /// <summary>The chat's lifecycle turn the run is; -1 until its turn starts.</summary>
    public long TurnSequence { get; set; } = -1;

    /// <summary>One of <see cref="JobRunOutcomes"/>.</summary>
    public string Outcome { get; set; } = JobRunOutcomes.Pending;

    /// <summary>The agent reported the run found nothing to notify the user about.</summary>
    public bool ReportedNothingNew { get; set; }

    /// <summary>The user-facing status the agent last reported, or "".</summary>
    public string Status { get; set; } = "";

    public List<Lumi.Services.ChatLifecycleEvent> HeldEvents { get; } = [];

    /// <summary>What the finished reply would have announced, released if the run notifies.</summary>
    public Action? HeldAnnouncement { get; set; }
}
