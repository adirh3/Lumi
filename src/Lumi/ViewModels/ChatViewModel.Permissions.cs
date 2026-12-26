using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Permissions;
using Lumi.UI;
using Chat = Lumi.Models.Chat;

namespace Lumi.ViewModels;

/// <summary>Sends a decision on one pending request to the runtime; false when it no longer applies there.</summary>
internal delegate Task<bool> NativeApprovalDecider(
    PermissionDecision decision, PermissionDecisionContext context, CancellationToken cancellationToken);

/// <summary>How a person can settle a sandbox escape inside the sandbox itself, rather than by running past it.</summary>
internal enum SandboxAnswer
{
    /// <summary>Lets the sandbox reach the path the runtime offered.</summary>
    GrantPath,
    /// <summary>Turns the sandbox off for the rest of the session.</summary>
    TurnOff
}

/// <summary>Settles one pending sandbox escape in the runtime's sandbox; false when it no longer applies there.</summary>
internal delegate Task<bool> NativeSandboxDecider(
    SandboxAnswer answer, PermissionDecisionContext context, CancellationToken cancellationToken);

/// <summary>
/// Tool approvals. Copilot enforces every decision through its native permission modes, rules and
/// pending requests; this partial chooses them for each chat, re-applies them whenever a session is
/// created or resumed (the runtime keeps neither rules nor session approvals across a resume), and
/// shows the requests that need a person as approval cards in the chat that owns them.
/// </summary>
public partial class ChatViewModel : IApprovalsWaiting
{
    /// <summary>How many of a turn's answered requests are remembered, for a card on another screen to say how it went.</summary>
    private const int MaxAnsweredPermissionRequests = 8;

    private readonly Dictionary<(Guid ChatId, string SessionId, string RequestId), PermissionRequestViewModel> _permissionRequests = [];
    private readonly HashSet<(Guid ChatId, string SessionId, string RequestId)> _retiredPermissionRequests = [];
    private readonly Dictionary<Guid, List<PermissionRequestViewModel>> _answeredPermissionRequests = [];
    private readonly Dictionary<Guid, string> _sessionAskLayers = [];
    private readonly HashSet<Guid> _unattendedTurns = [];
    private ApprovalMode? _draftApprovalMode;

    public IReadOnlyList<ApprovalModeOption> ApprovalModeOptions { get; } = ApprovalModeOption.CreateAll();
    public ObservableCollection<PermissionRequestViewModel> PendingPermissionRequests { get; } = [];
    public bool HasPendingPermissionRequests => PendingPermissionRequests.Count > 0;
    public bool HasSeveralPendingPermissionRequests => PendingPermissionRequests.Count > 1;

    /// <summary>Approve-all is offered for two or more requests it can answer; sandbox escapes keep their own cards.</summary>
    public bool CanAllowAllPendingApprovals => PendingPermissionRequests.Count(card => card.CanAllowInBulk) > 1;

    public string ApprovalsWaitingText => PendingPermissionRequests.Count > 1
        ? Loc.Get("Approval_WaitingMany", PendingPermissionRequests.Count)
        : Loc.Get("Approval_WaitingOne");

    public string AllowAllApprovalsLabel => Loc.Get("Approval_AllowAll", PendingPermissionRequests.Count(card => card.CanAllowInBulk));

    /// <summary>The cards wait at the end of the chat.</summary>
    [RelayCommand]
    private void ReviewPendingApprovals() => ScrollToEndRequested?.Invoke();

    ICommand IApprovalsWaiting.ReviewPendingApprovalsCommand => ReviewPendingApprovalsCommand;
    ICommand IApprovalsWaiting.AllowAllPendingApprovalsCommand => AllowAllPendingApprovalsCommand;

    private Project? ApprovalProject(Chat? chat)
    {
        var projectId = chat is null ? _pendingProjectId ?? ActiveProjectFilterId : chat.ProjectId;
        return projectId is { } id ? _dataStore.Data.Projects.FirstOrDefault(project => project.Id == id) : null;
    }

    private (ApprovalMode Mode, ApprovalModeSource Source) ResolveApprovalMode(Chat? chat)
    {
        if (chat is null && _draftApprovalMode is { } draft)
            return (draft, ApprovalModeSource.Chat);
        return ApprovalPolicy.ResolveMode(chat, ApprovalProject(chat), _dataStore.Data.Settings);
    }

    /// <summary>A chat that needs the command sandbox can only run where there is one.</summary>
    private bool CanSandbox(Chat? chat, AgentCapabilities capabilities) => capabilities.HasSandbox
        || !SandboxPolicy.IsActive(_dataStore.Data.Settings, ApprovalProject(chat), IsSandboxTurnedOff(chat));

    public ApprovalMode CurrentApprovalMode => ResolveApprovalMode(CurrentChat).Mode;
    public ApprovalModeOption CurrentApprovalModeOption
        => ApprovalModeOptions.First(option => option.Mode == CurrentApprovalMode);
    public bool IsFullAccessMode => CurrentApprovalMode == ApprovalMode.FullAccess;

    public StrataTheme.Controls.StrataModeTone ApprovalModeTone => CurrentApprovalMode switch
    {
        ApprovalMode.AskFirst => StrataTheme.Controls.StrataModeTone.Caution,
        ApprovalMode.AutoReview => StrataTheme.Controls.StrataModeTone.Accent,
        _ => StrataTheme.Controls.StrataModeTone.Neutral
    };

    public string ApprovalModeToolTip => Loc.Get(IsSandboxOn ? "ApprovalMode_ToolTipSandboxed" : "ApprovalMode_ToolTip",
        CurrentApprovalModeOption.Title);

    /// <summary>Where the chat's mode comes from, as the mode picker explains it.</summary>
    public string ApprovalModeOrigin
    {
        get
        {
            var (_, source) = ResolveApprovalMode(CurrentChat);
            return source switch
            {
                ApprovalModeSource.Chat => Loc.Get("ApprovalMode_Origin_Chat"),
                ApprovalModeSource.Project => Loc.Get("ApprovalMode_Origin_Project", ApprovalProject(CurrentChat)?.Name ?? ""),
                _ => Loc.Get("ApprovalMode_Origin_Default")
            };
        }
    }

    public bool HasOwnApprovalMode => ResolveApprovalMode(CurrentChat).Source == ApprovalModeSource.Chat;

    public int ApprovalRuleCount
        => ApprovalPolicy.EffectiveRules(_dataStore.Data.Settings, ApprovalProject(CurrentChat), CurrentChat).Count;

    public string ApprovalRulesSummary => ApprovalRuleCount switch
    {
        0 => Loc.Get("ApprovalMode_NoRules"),
        1 => Loc.Get("ApprovalMode_OneRule"),
        var count => Loc.Get("ApprovalMode_Rules", count)
    };

    /// <summary>Raised when the mode picker asks to open Settings → Permissions.</summary>
    public event Action? ManageApprovalsRequested;

    /// <summary>A card remembered an approval: every open chat and the Settings and Projects lists take it on.</summary>
    public event Action? ApprovalsRemembered;

    [RelayCommand]
    private void ManageApprovals() => ManageApprovalsRequested?.Invoke();

    [RelayCommand]
    private void SelectApprovalMode(ApprovalModeOption? option)
    {
        if (option is null)
            return;
        if (CurrentChat is { } chat)
        {
            chat.ApprovalMode = option.Mode;
            QueueSaveChatIndex(chat);
            _ = ApplyApprovalPolicyAsync(chat);
        }
        else
            _draftApprovalMode = option.Mode;
        NotifyPermissionPropertiesChanged();
    }

    /// <summary>Lets the chat follow its project or the default again.</summary>
    [RelayCommand]
    private void FollowDefaultApprovalMode()
    {
        if (CurrentChat is { } chat)
        {
            chat.ApprovalMode = null;
            QueueSaveChatIndex(chat);
            _ = ApplyApprovalPolicyAsync(chat);
        }
        else
            _draftApprovalMode = null;
        NotifyPermissionPropertiesChanged();
    }

    internal void NotifyPermissionPropertiesChanged()
    {
        if (AgentRuntimeRegistry.IsAgentModel(SelectedModel))
            OnPropertyChanged(nameof(AgentNotice));
        OnPropertyChanged(nameof(CurrentApprovalMode));
        OnPropertyChanged(nameof(CurrentApprovalModeOption));
        OnPropertyChanged(nameof(IsFullAccessMode));
        OnPropertyChanged(nameof(ApprovalModeTone));
        OnPropertyChanged(nameof(ApprovalModeToolTip));
        OnPropertyChanged(nameof(ApprovalModeOrigin));
        OnPropertyChanged(nameof(HasOwnApprovalMode));
        OnPropertyChanged(nameof(ApprovalRuleCount));
        OnPropertyChanged(nameof(ApprovalRulesSummary));
        NotifySandboxPropertiesChanged();
    }

    /// <summary>Settings or a project's approvals or sandbox changed: every live session takes them on.</summary>
    internal void OnApprovalPolicyChanged()
    {
        NotifyPermissionPropertiesChanged();
        foreach (var chatId in _sessionCache.Keys.ToList())
            if (_dataStore.Data.Chats.Find(chat => chat.Id == chatId) is { } chat)
                ApplyPoliciesToLiveSession(chat);
    }

    /// <summary>The chat's live session, if it has one, takes on the approvals and sandbox the chat has now.</summary>
    internal void ApplyPoliciesToLiveSession(Chat chat)
    {
        if (CachedSession(chat.Id) is { } session && !CanSandbox(chat, session.Capabilities))
        {
            _ = StopIncompatibleSessionAsync(chat, session);
            return;
        }
        _ = ApplyApprovalPolicyAsync(chat);
        _ = ApplySandboxPolicyAsync(chat);
    }

    private async Task StopIncompatibleSessionAsync(Chat chat, IAgentSession session)
    {
        // Stop also retires any pending question/approval. Do not reconnect just to abort,
        // or release a replacement that opened while the old turn acknowledged cancellation.
        if (IsChatRuntimeActive(chat.Id))
        {
            var error = await StopGenerationWithIntentAsync(chat, resolvePendingSteersAsFailed: true,
                preservePause: false, resumeForAbort: false);
            if (error is not null)
                ApplyStopError(chat.Id, error);
        }
        if (ReferenceEquals(CachedSession(chat.Id), session))
            ReleaseAttachedSession(chat.Id);
    }

    // ── Native application ──────────────────────────────

    private Func<string, string> ConnectorKeys(Guid chatId)
        => _sessionMcpPlans.TryGetValue(chatId, out var plan) ? plan.ResolveRuntimeKey : static name => name;

    private Func<string, string> ConnectorNames(Guid chatId)
        => _activeMcpDisplayNames.TryGetValue(chatId, out var names)
            ? key => names.TryGetValue(key, out var name) ? name : key
            : static key => key;

    private List<ApprovalRule> EffectiveApprovalRules(Chat chat)
        => ApprovalPolicy.EffectiveRules(_dataStore.Data.Settings, ApprovalProject(chat), chat);

    /// <summary>The native Ask layer for a session about to start. It is fixed for the session's life.</summary>
    private ManagedSettings? BuildApprovalAskLayer(Chat chat, McpSessionPlan plan)
        => ApprovalPolicy.BuildAskLayer(EffectiveApprovalRules(chat), plan.ResolveRuntimeKey);

    /// <summary>
    /// The native mode for the chat's. Auto-review's reviewer is a Copilot request, which "Use only your own accounts" rules
    /// out, or the agent's own, which may not know the chat's rules.
    /// </summary>
    private PermissionMode NativeApprovalMode(Chat chat, AgentCapabilities capabilities) => ApprovalPolicy.ToNativeMode(
        ResolveApprovalMode(chat).Mode, withoutReviewer: capabilities.AcceptsAccountModels && _dataStore.Data.Settings.UseBYOKOnly
            || !capabilities.ReviewerFollowsRules && EffectiveApprovalRules(chat).Any(static rule => rule.Action != ApprovalRuleAction.Allow));

    /// <summary>A session with startup-only Always-ask rules can have others than the chat has by now.</summary>
    private bool HasCurrentAskLayer(Chat chat)
        => !_sessionAskLayers.TryGetValue(chat.Id, out var applied) || applied == ApprovalPolicy.AskLayerSignature(
            _sessionMcpPlans.TryGetValue(chat.Id, out var plan) ? BuildApprovalAskLayer(chat, plan) : null);

    private Func<PermissionRequest, PermissionInvocation, Task<PermissionDecision>> BuildApprovalHandler(Chat chat)
        => SessionConfigBuilder.BuildPermissionHandler(() => ResolveApprovalMode(chat).Mode);

    /// <summary>
    /// Installs the chat's mode and rules on a session. A stricter mode that cannot be installed
    /// fails the session rather than let it act with more freedom than the user chose.
    /// </summary>
    internal async Task PrepareSessionPermissionsAsync(IAgentSession session, Chat chat, ManagedSettings? askLayer, CancellationToken ct)
    {
        try
        {
            await session.RequirePermissionsAsync(ct);
            await ApplyNativeApprovalPolicyAsync(session, chat, ct);
            _sessionAskLayers[chat.Id] = ApprovalPolicy.AskLayerSignature(askLayer);
        }
        catch
        {
            // Never cache a session whose requested policy could not be installed.
            _ = TrackSessionRelease(chat.Id, session);
            throw;
        }
    }

    private async Task ApplyNativeApprovalPolicyAsync(IAgentSession session, Chat chat, CancellationToken ct)
    {
        var mode = ResolveApprovalMode(chat).Mode;
        var native = NativeApprovalMode(chat, session.Capabilities);
        var result = await session.SetPermissionModeAsync(native, ct);
        if (!result.Success || result.Mode != native)
        {
            // Full access keeps working through the approving handler, exactly as before modes existed.
            // Auto-review without its reviewer (disabled by policy, or a runtime without it) asks instead.
            var acceptable = mode == ApprovalMode.FullAccess
                || (mode == ApprovalMode.AutoReview && result.Mode == PermissionMode.Manual);
            if (!acceptable)
                throw new InvalidOperationException(Loc.Get("Approval_PolicyNotApplied"));
            Trace.TraceInformation("[Approvals] {0} ran as {1} in chat {2}.", native.Value, result.Mode.Value, chat.Id);
        }

        // "Allow for this chat" answers live apart from the rules. Each is also saved as a rule and
        // installed below, so clearing them first is what makes a forgotten one stop applying.
        await session.ResetApprovalsAsync(ct);
        var rules = ApprovalPolicy.BuildSessionRules(EffectiveApprovalRules(chat), ConnectorKeys(chat.Id));
        // Copilot's own apps read files without asking in every mode; Lumi matches them.
        await session.ConfigurePermissionsAsync(mode == ApprovalMode.FullAccess, chat.LocalApiKeyId is null, rules, ct);
    }

    /// <summary>Applies a changed mode or rule to the chat's live session, if it has one.</summary>
    internal async Task ApplyApprovalPolicyAsync(Chat chat)
    {
        NotifyPermissionPropertiesChanged();
        if (CachedSession(chat.Id) is not { } session)
            return;
        try
        {
            // A host enforcing Ask itself needs the new layer before it checks whether the live process can honor it.
            if (!HasCurrentAskLayer(chat) && _sessionMcpPlans.TryGetValue(chat.Id, out var plan))
            {
                var layer = BuildApprovalAskLayer(chat, plan);
                if (session.TryUpdateAskLayer(layer))
                    _sessionAskLayers[chat.Id] = ApprovalPolicy.AskLayerSignature(layer);
            }
            await ApplyNativeApprovalPolicyAsync(session, chat, CancellationToken.None);
        }
        catch (Exception error) when (!_isDisposed)
        {
            Trace.TraceWarning("[Approvals] Live update failed for chat {0}: {1}", chat.Id, error.Message);
            if (!ReferenceEquals(CachedSession(chat.Id), session))
                return; // Another session took the chat over, with the approvals it has now.
            // It can't go on under a policy it didn't take. The next turn opens a session with it, or says why not.
            var wasWorking = IsChatRuntimeActive(chat.Id);
            await StopIncompatibleSessionAsync(chat, session);
            if (wasWorking)
                // The stop still has the unfinished reply to write.
                Dispatcher.UIThread.Post(() => AppendSendBlockedMessage(chat, error.Message));
            return;
        }

        if (!HasCurrentAskLayer(chat))
            InvalidateSessionConfiguration(chat);
    }

    // ── Requests ────────────────────────────────────────

    private bool HasPendingPermissionRequest(Guid chatId)
        => _permissionRequests.Values.Any(request => request.ChatId == chatId && request.IsPending);

    /// <summary>The chat's requests as another screen shows them: the latest this turn got an answer to, then those that wait.</summary>
    internal IReadOnlyList<PermissionRequestViewModel> GetPermissionRequests(Guid chatId) =>
    [
        .. _answeredPermissionRequests.GetValueOrDefault(chatId) ?? [],
        .. _permissionRequests.Values.Where(request => request.ChatId == chatId && request.IsPending)
    ];

    private void RefreshPermissionRequests(bool showInTranscript = true)
    {
        var displayed = _permissionRequests.Values
            .Where(request => request.ChatId == CurrentChat?.Id && request.IsPending).ToList();
        for (var index = PendingPermissionRequests.Count - 1; index >= 0; index--)
            if (!displayed.Contains(PendingPermissionRequests[index]))
                PendingPermissionRequests.RemoveAt(index);
        foreach (var request in displayed)
            if (!PendingPermissionRequests.Contains(request))
            {
                PendingPermissionRequests.Add(request);
                if (showInTranscript)
                    _transcriptBuilder.AddApprovalToTranscript(request);
            }
        OnPropertyChanged(nameof(HasPendingPermissionRequests));
        OnPropertyChanged(nameof(HasSeveralPendingPermissionRequests));
        OnPropertyChanged(nameof(CanAllowAllPendingApprovals));
        OnPropertyChanged(nameof(ApprovalsWaitingText));
        OnPropertyChanged(nameof(AllowAllApprovalsLabel));
    }

    /// <summary>Puts the chat's waiting requests back into its transcript after the transcript is rebuilt.</summary>
    private void RestoreApprovalCardsToTranscript()
    {
        RefreshPermissionRequests(showInTranscript: false);
        foreach (var request in PendingPermissionRequests)
            _transcriptBuilder.AddApprovalToTranscript(request);
    }

    private bool IsPermissionSessionCurrent(Guid chatId, IAgentSession session)
        => !_isDisposed && ReferenceEquals(CachedSession(chatId), session);

    private static PermissionDecisionContext DecisionContext(
        PermissionDecisionSource source, PermissionDecisionOutcome outcome, PermissionResponseCapability capability) => new()
    {
        Source = source,
        Outcome = outcome,
        ResponseCapability = capability,
        Surface = PermissionDecisionSurface.Sdk
    };

    /// <summary>A native <c>permission.requested</c> event for the chat's live session.</summary>
    private void PresentNativePermissionRequest(Chat chat, IAgentSession session, PermissionRequestedData data)
    {
        if (data.ResolvedByHook == true || !IsPermissionSessionCurrent(chat.Id, session))
            return;
        var decide = NativeDecider(chat, session, data.RequestId);
        var managed = data.PermissionRequest?.ManagedApprovalRequired == true;
        if (data.PermissionRequest is { } request && !SessionConfigBuilder.NeedsPerson(ResolveApprovalMode(chat).Mode, request))
        {
            // The handler approved it. If the mode loosened after the handler declined, this settles it.
            _ = decide(PermissionDecision.ApproveOnce(),
                DecisionContext(PermissionDecisionSource.HostPolicy, PermissionDecisionOutcome.AutoApproved, PermissionResponseCapability.Interactive),
                CancellationToken.None);
            return;
        }

        if (data.PromptRequest is { } prompt)
            PresentPermissionRequest(chat, session.SessionId, data.RequestId, prompt, managed, decide,
                SandboxEscape.Of(data.PermissionRequest, prompt), NativeSandbox(chat, session, data.RequestId));
    }

    /// <summary>Answers one pending request in its own session: false when that session moved on or the runtime no longer has it.</summary>
    private NativeApprovalDecider NativeDecider(Chat chat, IAgentSession session, string requestId)
        => async (decision, context, ct) => IsPermissionSessionCurrent(chat.Id, session)
            && await session.DecidePermissionAsync(requestId, decision, context, ct);

    /// <summary>Settles one pending sandbox escape in its own session's sandbox.</summary>
    private NativeSandboxDecider NativeSandbox(Chat chat, IAgentSession session, string requestId)
        => async (answer, context, ct) => IsPermissionSessionCurrent(chat.Id, session) && answer switch
        {
            SandboxAnswer.GrantPath => await session.GrantPathAsync(requestId, context, ct),
            _ => await session.DisableSandboxAsync(requestId, context, ct)
        };

    /// <summary>
    /// A request that needs a decision, in the chat that owns it. Auto-review settles what the reviewer
    /// approved, an unattended turn may skip it, and anything else becomes a card the user answers.
    /// A sandbox escape is never settled without a person.
    /// </summary>
    internal PermissionRequestViewModel? PresentPermissionRequest(
        Chat chat, string sessionId, string requestId, PermissionPromptRequest prompt, bool managed, NativeApprovalDecider decide,
        SandboxEscape? escape = null, NativeSandboxDecider? sandboxDecide = null)
    {
        var key = (chat.Id, sessionId, requestId);
        if (_isDisposed || _retiredPermissionRequests.Contains(key) || _permissionRequests.ContainsKey(key))
            return null;

        var info = ApprovalRequestReader.Read(prompt, managed, ConnectorNames(chat.Id), escape);
        // The card's subject shows at most eight lines. A command that may run past them, and any a client
        // supplied, can be read in full behind its details.
        if (info is { Kind: ApprovalCardKind.Command, Detail: null, Subject: { } command }
            && (chat.LocalApiKeyId is not null || command.Length > 600 || command.AsSpan().Count('\n') > 7))
            info = info with { Detail = command };
        var mode = ResolveApprovalMode(chat).Mode;
        if (mode == ApprovalMode.AutoReview && info is { IsAlwaysAsk: false, IsEscalation: false, IsRecognized: true }
            && info.Recommendation == AssistedApprovalRecommendation.Approve)
        {
            _retiredPermissionRequests.Add(key);
            _ = decide(PermissionDecision.ApproveOnce(),
                DecisionContext(PermissionDecisionSource.AssistedApproval, PermissionDecisionOutcome.AutoApproved, PermissionResponseCapability.Interactive),
                CancellationToken.None);
            AddApprovalReceipt(chat, sessionId, requestId, info, ApprovalOutcome.ReviewerApproved);
            return null;
        }

        if (_unattendedTurns.Contains(chat.Id) && _dataStore.Data.Settings.AwayApprovalBehavior == AwayApprovalBehavior.Skip)
        {
            _retiredPermissionRequests.Add(key);
            _ = decide(PermissionDecision.UserNotAvailable(),
                DecisionContext(PermissionDecisionSource.UnattendedFallback, PermissionDecisionOutcome.AutopilotDenied, PermissionResponseCapability.Headless),
                CancellationToken.None);
            AddApprovalReceipt(chat, sessionId, requestId, info, ApprovalOutcome.Skipped);
            return null;
        }

        var card = new PermissionRequestViewModel(chat.Id, sessionId, requestId, info, ApprovalProject(chat)?.Name,
            (vm, choice, feedback, ct) => RespondToApprovalAsync(chat, decide, sandboxDecide, vm, choice, feedback, ct));
        _permissionRequests.Add(key, card);
        RefreshInputWaitingState(chat);
        RefreshPermissionRequests();
        NotifyQuestionAsked(new ChatAttention(
            chat.Id,
            ChatAttentionKind.Approval,
            info.Title + (info.Subject is { Length: > 0 } subject ? " · " + subject : ""),
            requestId));
        ChatUpdated?.Invoke();
        return card;
    }

    /// <summary>Shows a decision Lumi made without the user as a settled card, so nothing happens unseen.</summary>
    private void AddApprovalReceipt(Chat chat, string sessionId, string requestId, ApprovalRequestInfo info, ApprovalOutcome outcome)
    {
        if (CurrentChat?.Id != chat.Id)
            return;
        var receipt = new PermissionRequestViewModel(chat.Id, sessionId, requestId, info, null,
            static (_, _, _, _) => Task.FromResult(false));
        receipt.Settle(outcome);
        _transcriptBuilder.AddApprovalToTranscript(receipt);
    }

    private async Task<bool> RespondToApprovalAsync(
        Chat chat, NativeApprovalDecider decide, NativeSandboxDecider? sandboxDecide,
        PermissionRequestViewModel card, ApprovalChoice choice, string? feedback, CancellationToken ct)
    {
        if (!_permissionRequests.ContainsKey((chat.Id, card.SessionId, card.RequestId)))
            return false;

        _unattendedTurns.Remove(chat.Id);
        var info = card.Info;
        var context = DecisionContext(PermissionDecisionSource.HumanResponse, PermissionDecisionOutcome.PromptedUser, PermissionResponseCapability.Interactive);
        var sandboxAnswer = choice switch
        {
            ApprovalChoice.TurnOffSandbox when card.CanTurnOffSandbox => SandboxAnswer.TurnOff,
            ApprovalChoice.AllowForChat or ApprovalChoice.AllowForProject when card.IsSandboxGrant => SandboxAnswer.GrantPath,
            _ => (SandboxAnswer?)null
        };
        var remember = sandboxAnswer is null && choice is ApprovalChoice.AllowForChat or ApprovalChoice.AllowForProject && info.CanRemember;

        bool applied;
        if (sandboxAnswer is { } answer)
            applied = sandboxDecide is not null && await sandboxDecide(answer, context, ct);
        else
        {
            PermissionDecision decision = choice switch
            {
                ApprovalChoice.Deny => PermissionDecision.Reject(string.IsNullOrWhiteSpace(feedback)
                    ? "The user denied this permission request." : feedback),
                _ when remember => new PermissionDecisionApproveForSession { Approval = info.SessionApproval },
                _ => new PermissionDecisionApproveOnce { ApprovedInteractively = true }
            };
            applied = await decide(decision, context, ct);
        }

        // Saved only once the runtime took the answer, so a failed or late one never leaves a standing rule.
        if (applied && remember)
            Remember(chat, info.RememberRules, choice == ApprovalChoice.AllowForProject);
        var rememberedSandbox = applied && sandboxAnswer is not null
            && RememberSandboxAnswer(chat, sandboxAnswer.Value, card.SandboxGrant, choice == ApprovalChoice.AllowForProject);
        CompletePermissionRequest(chat.Id, card.SessionId, card.RequestId, !applied ? ApprovalOutcome.Expired : choice switch
        {
            ApprovalChoice.Deny => ApprovalOutcome.Denied,
            ApprovalChoice.AllowForChat => ApprovalOutcome.AllowedForChat,
            ApprovalChoice.AllowForProject => ApprovalOutcome.AllowedForProject,
            ApprovalChoice.TurnOffSandbox => ApprovalOutcome.SandboxTurnedOff,
            _ => ApprovalOutcome.Allowed
        });
        if ((applied && remember) || rememberedSandbox)
            ApprovalsRemembered?.Invoke();
        return applied;
    }

    /// <summary>Saves the rules so the approval outlives this session: the runtime forgets it on resume.</summary>
    private void Remember(Chat chat, IReadOnlyList<ApprovalRule> rules, bool forProject)
    {
        var project = forProject ? ApprovalProject(chat) : null;
        var target = project?.ApprovalRules ?? chat.ApprovalRules;
        foreach (var rule in rules)
            if (!target.Any(existing => ApprovalPolicy.IsSameRule(existing, rule)))
                target.Add(rule);
        if (project is not null)
            _ = _dataStore.SaveAsync();
        else
            QueueSaveChatIndex(chat);
    }

    [RelayCommand]
    private async Task AllowAllPendingApprovals()
    {
        foreach (var card in PendingPermissionRequests.Where(card => card.CanAllowInBulk).ToList())
            await card.RespondAsync(ApprovalChoice.AllowOnce, null);
    }

    internal void CompletePermissionRequest(Guid chatId, string sessionId, string requestId, ApprovalOutcome outcome = ApprovalOutcome.Expired)
    {
        var key = (chatId, sessionId, requestId);
        _retiredPermissionRequests.Add(key);
        _chatEvents.ResolveAttention(chatId, requestId);
        if (_permissionRequests.Remove(key, out var request))
        {
            request.Settle(outcome);
            if (!_answeredPermissionRequests.TryGetValue(chatId, out var answered))
                _answeredPermissionRequests[chatId] = answered = [];
            answered.Add(request);
            if (answered.Count > MaxAnsweredPermissionRequests)
                answered.RemoveAt(0);
        }
        if ((_dataStore.Data.Chats.Find(chat => chat.Id == chatId)
             ?? (CurrentChat?.Id == chatId ? CurrentChat : null)) is { } chat)
            RefreshInputWaitingState(chat);
        RefreshPermissionRequests();
        ScheduleQueuedBusySendDrain(chatId);
        OnPropertyChanged(nameof(IsSessionActive));
    }

    /// <summary>The runtime settled a request: answered here, by another client, or cancelled by a stop.</summary>
    private void OnNativePermissionCompleted(Chat chat, IAgentSession session, PermissionCompletedData data)
    {
        if (!IsPermissionSessionCurrent(chat.Id, session)
            || !_permissionRequests.TryGetValue((chat.Id, session.SessionId, data.RequestId), out var card)
            || card.IsResponding)
            return;
        CompletePermissionRequest(chat.Id, session.SessionId, data.RequestId, data.Result switch
        {
            PermissionResultApproved or PermissionResultApprovedForLocation or PermissionResultApprovedReadOnlyForSession => ApprovalOutcome.Allowed,
            PermissionResultApprovedForSession => ApprovalOutcome.AllowedForChat,
            PermissionResultDeniedInteractivelyByUser or PermissionResultDeniedByRules
                or PermissionResultDeniedByPermissionRequestHook or PermissionResultDeniedByContentExclusionPolicy => ApprovalOutcome.Denied,
            PermissionResultDeniedNoApprovalRuleAndCouldNotRequestFromUser => ApprovalOutcome.Skipped,
            _ => ApprovalOutcome.Expired
        });
    }

    internal void CancelPermissionRequests(Guid chatId)
    {
        foreach (var request in _permissionRequests.Values.Where(request => request.ChatId == chatId).ToList())
            CompletePermissionRequest(chatId, request.SessionId, request.RequestId);
    }

    /// <summary>Requests a resumed session was still waiting on, rebuilt from its own event history.</summary>
    private async Task RestorePendingPermissionsAsync(IAgentSession session, Chat chat, CancellationToken ct)
    {
        try
        {
            var pending = await session.PendingPermissionsAsync(ct);
            // A file read's or write's escape is only on its full request, which the session's history keeps.
            var history = pending.Items.Any(SandboxEscape.NeedsHistory) ? await session.GetEventsAsync(ct) : null;
            var requests = pending.Items.Select(request => (Request: request, Escape: SandboxEscape.OfPending(request, history))).ToList();
            if (!IsPermissionSessionCurrent(chat.Id, session))
                return;
            foreach (var (request, escape) in requests)
                PresentPermissionRequest(chat, session.SessionId, request.RequestId, request.Request, managed: false,
                    NativeDecider(chat, session, request.RequestId), escape, NativeSandbox(chat, session, request.RequestId));
        }
        catch
        {
            ReleaseSessionResources(chat.Id, cancelActiveRequest: true);
            throw;
        }
    }

    /// <summary>A turn begins that a job or another chat drives, so nobody may be there to answer.</summary>
    internal void MarkTurnUnattended(Guid chatId)
    {
        _answeredPermissionRequests.Remove(chatId);
        _unattendedTurns.Add(chatId);
    }

    /// <summary>A turn begins that the user drives.</summary>
    internal void MarkTurnAttended(Guid chatId)
    {
        _answeredPermissionRequests.Remove(chatId);
        _unattendedTurns.Remove(chatId);
    }
}
