using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.UI;
using Microsoft.Copilot;

namespace Lumi.ViewModels;

public partial class ChatViewModel : IContinuation
{
    internal static IReadOnlySet<string> CollectCopilotSubagentModelNames(IEnumerable<ModelInfo> copilotModels)
        => copilotModels
            .SelectMany(static model => new[] { model.Id, CopilotAccountSelection.ModelOf(model.Id), model.Name })
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name!)
            .Append("auto")
            .Append("fusion")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static SessionHooks BuildSessionHooks(
        IReadOnlyList<ByokModel>? registeredByokModels = null,
        bool allowBareSubagentAliases = true,
        IReadOnlySet<string>? copilotModelNames = null) => new()
    {
        OnPreToolUse = async (input, _) =>
        {
            var output = new PreToolUseHookOutput();
            if (registeredByokModels is { Count: > 0 } && input.ToolName == "task"
                && input.ToolArgs is JsonElement { ValueKind: JsonValueKind.Object } args
                && args.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
                && ByokConfigHelper.ResolveSubagentModel(
                    registeredByokModels, model.GetString(), allowBareSubagentAliases, copilotModelNames) is { } registered)
            {
                var modified = JsonObject.Create(args)!;
                modified["model"] = registered;
                output.ModifiedArgs = modified;
            }
            return output;
        },
        OnPostToolUse = (input, _) => AddImagePresentationGuidance(input),
        OnErrorOccurred = async (input, _) =>
        {
            if (input.Recoverable || CopilotService.IsTransientServerAuthError(input.Error))
                return new ErrorOccurredHookOutput { ErrorHandling = "retry", RetryCount = 3 };
            return new ErrorOccurredHookOutput { ErrorHandling = "abort" };
        }
    };

    private async Task SendPauseAwareAsync(
        Chat chat, IAgentSession agent, MessageOptions options, CancellationToken cancellationToken,
        bool useStoredModelOptions = false, Action? validateBeforeSubmit = null,
        ChatRunOptions runOptions = ChatRunOptions.None, ChatMessage? startingMessage = null)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        try
        {
            options = await PrepareTurnAsync(chat, runtime, agent, options,
                startingMessage, useStoredModelOptions, runOptions, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Policy may have changed since setup, including while the model was being selected.
            var model = runtime.ActiveModelId ?? ResolveSelectedModelForChat(chat);
            if (IsModelBlockedByByokOnlyFlag(model))
                throw new InvalidOperationException(Loc.Byok_Error_ByokOnly);
            if (RuntimeBlockReason(chat, model, runOptions) is { } reason)
                throw new InvalidOperationException(reason);
            validateBeforeSubmit?.Invoke();
            runtime.LastSessionActivityUtc = DateTimeOffset.UtcNow;

            var configuration = agent.ModelOptions;
            // From here the session may record the message. A parallel run's message can't carry its ID.
            NoteHandOff(chat, agent, (runOptions & ChatRunOptions.Parallel) == 0 ? options.ClientTurnId : null);
            await SubmitComposerRunAsync(runtime, agent, options, runOptions, cancellationToken);
            ClearPendingInput(chat, startingMessage);
            // An agent that saves nothing before the first message can reject it (e.g. an unsupported
            // attachment). Only a submitted prompt establishes that session and consumes its replay.
            if (ReferenceEquals(CachedSession(chat.Id), agent)
                && (chat.NeedsCompanionHandover || !agent.Capabilities.PersistsOnCreate && chat.RuntimeSessionId != agent.SessionId))
            {
                chat.RuntimeSessionId = agent.SessionId;
                chat.NeedsCompanionHandover = false;
                QueueSaveChatIndex(chat);
            }
            if (agent.ModelOptions != configuration)
                UpdateAgentOptions(runtime, agent);
        }
        catch when (ReferenceEquals(CachedSession(chat.Id), agent) && (!agent.IsConnected || chat.RuntimeSessionId is null))
        {
            CancelPermissionRequests(chat.Id);
            MarkToolsStopped(chat, EmptyRunningBackgroundShells);
            InvalidateLocalSessionCache(chat);
            throw;
        }
    }

    private async Task<MessageOptions> PrepareTurnAsync(
        Chat chat, ChatRuntimeState runtime, IAgentSession session, MessageOptions options, ChatMessage? startingMessage,
        bool useStoredModelOptions, ChatRunOptions runOptions, CancellationToken cancellationToken)
    {
        runtime.IsPreparingModelForTurn = true;
        try
        {
            while (true)
            {
                await runtime.PauseGate.WaitAsync(cancellationToken);
                // A queued switch follows the live picker only within this runtime.
                TurnModelSelection? selection = session.Capabilities.HasModelQueue
                    ? ReadTurnModelSelection(chat, useStoredModelOptions, startingMessage) : null;
                bool PickChanged() => selection.HasValue && selection.Value != ReadTurnModelSelection(chat, useStoredModelOptions, startingMessage);
                var ready = true;
                if (selection is { } pick)
                    ready = await PrepareSessionModelForTurnAsync(chat, session, pick, cancellationToken);
                else
                    await ApplyAgentModelAsync(chat, runtime, session, startingMessage, cancellationToken);
                if (chat.IsPaused || PickChanged())
                    continue;
                if (!ready)
                {
                    // Only poll while Copilot has a queued model switch; leave background work and prompts alone.
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                    continue;
                }

                var prepared = await PrepareComposerRunAsync(chat, runtime, session, options, runOptions, cancellationToken);
                if (chat.IsPaused)
                    await runtime.PauseGate.WaitAsync(cancellationToken);
                await session.ApplyTurnOptionsAsync(cancellationToken);
                if (chat.IsPaused || PickChanged())
                    continue;

                cancellationToken.ThrowIfCancellationRequested();
                if (!CanSubmitToCachedSession(chat.Id, selection?.Model ?? runtime.ActiveModelId))
                    throw new InvalidOperationException(Loc.Get("ModelSwitch_CannotUse", DescribeModelSelection(chat)));
                if (selection?.Model is { Length: > 0 } model)
                    runtime.ActiveModelId = model;
                return prepared;
            }
        }
        finally
        {
            runtime.IsPreparingModelForTurn = false;
        }
    }

    public bool IsPaused => CurrentChat?.IsPaused == true;
    public bool IsPausePending => CurrentChat?.IsPausePending == true;
    public bool IsResumePending
        => CurrentChat is { } chat
           && _runtimeStates.TryGetValue(chat.Id, out var runtime)
           && runtime.IsResuming;
    public bool IsContinuationPending => IsPausePending || IsResumePending;
    public bool CanPauseChat => SelectedCapabilities.CanPause && CurrentChat is not null && (IsBusy || IsSessionActive) && !IsPaused && !IsCurrentChatSwitchingModel;
    // My Lumi is never "busy" to type to: Enter always sends (steering what it is doing), as texting does.
    public bool IsComposerBusy => !IsCompanionChat && ((IsBusy && !IsPaused) || IsCurrentChatSwitchingModel);
    /// <summary>The pause bar, except while "Switch now" passes through a pause on its way to the new model.</summary>
    public bool ShowPauseStatus => IsPaused && !IsCurrentChatSwitchingModel;
    public bool ShowContinuationStatus =>
        CurrentChat is { } chat && DescribeContinuation(chat).State != RemoteContinuation.None;
    public bool IsTranscriptStreaming => IsStreaming && !IsPaused;
    public string PauseStatusTitle => _pauseTarget is { NeedsResume: true } target && !IsResumePending
        ? target.InterruptedTitle : ComposerWords.PauseTitle(IsPaused, IsPausePending, IsResumePending);
    public string PauseStatusDescription => PauseStatusDetail
        ?? (_pauseTarget is { NeedsResume: true } target && !IsResumePending ? target.InterruptedDescription
            : ComposerWords.PauseDescription(IsPaused, IsPausePending, IsResumePending));

    /// <summary>What is particular about this pause: the step a resume is at, or why the last change failed.</summary>
    private string? PauseStatusDetail => CurrentChat is { } chat ? DescribeContinuation(chat).Detail : null;

    /// <summary>How a chat whose work is held or broke off stands, for its bar here and on another device.</summary>
    internal (RemoteContinuation State, string? Detail) DescribeContinuation(Chat chat)
    {
        _runtimeStates.TryGetValue(chat.Id, out var runtime);
        if (runtime?.IsSwitchingModel == true)
            return default;
        if (runtime?.IsResuming == true)
            return (RemoteContinuation.Resuming, string.IsNullOrWhiteSpace(runtime.StatusText) ? null : runtime.StatusText);
        var state = chat.IsPausePending ? RemoteContinuation.Pausing
            : chat.IsPaused ? RemoteContinuation.Paused
            : CanResumeInterruptedTurn(chat) || ConfigurationFor(chat)?.PauseTarget?.NeedsResume == true
                || CanResumeInbox(chat) ? RemoteContinuation.Interrupted
            : RemoteContinuation.None;
        return (state, state != RemoteContinuation.None && ReferenceEquals(CurrentChat, chat) ? PauseError : null);
    }
    ICommand IContinuation.PauseChatCommand => TogglePauseCommand;
    ICommand IContinuation.StopGenerationCommand => StopGenerationCommand;
    ICommand IContinuation.ResumeChatCommand => ResumeChatCommand;
    ICommand? IContinuation.SkipConnectorStartupCommand => SkipConnectorStartupCommand;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    [CommunityToolkit.Mvvm.ComponentModel.NotifyPropertyChangedFor(nameof(PauseStatusDescription))]
    private string? _pauseError;

    [RelayCommand]
    private Task TogglePause() => SetCurrentChatPausedAsync(!IsPaused);

    private async Task SetCurrentChatPausedAsync(bool paused)
    {
        if (_pauseTarget is { } target)
            PauseError = await target.SetPausedAsync(paused);
        else if (CurrentChat is { } chat)
            await TrySetChatPausedAsync(chat, paused);
    }

    [RelayCommand]
    private async Task ResumeChat()
    {
        if (CurrentChat is not { } chat)
            return;
        if (chat.IsPaused || _pauseTarget?.NeedsResume == true)
        {
            await SetCurrentChatPausedAsync(false);
            return;
        }

        await ResumeInterruptedTurnAsync(chat);
    }

    /// <summary>Goes on with a reply that was cut off, or with the messages that wait for one.</summary>
    internal async Task<string?> ResumeInterruptedTurnAsync(Chat chat)
    {
        if (CanResumeInterruptedTurn(chat))
        {
            // Keep another send from taking the chat while its original session reconnects.
            using var reservation = TryReserveExternalSend(chat.Id);
            if (reservation is not null)
                return await TrySetChatPausedAsync(chat, paused: false, reservation: reservation);
        }
        else if (ChatQueue.Next(chat) is not null)
            ScheduleQueuedBusySendDrain(chat.Id);

        return null;
    }

    private bool CanResumeInterruptedTurn(Chat chat)
        => !chat.IsPaused && HasUnfinishedSession(chat)
           && !chat.IsRunning
           && ((!chat.IsSessionActive && !IsChatRuntimeActive(chat.Id))
               // Commands Copilot kept running through the stop don't hold the interrupted reply.
               || (_runtimeStates.TryGetValue(chat.Id, out var runtime) && runtime.KeepsOnlyDetachedCommands
                   && !HasPendingQuestion(chat.Id) && !HasPendingPermissionRequest(chat.Id)))
           && !_dataStore.Data.Settings.MyLumi.IsAsleep(chat);

    private bool CanResumeInbox(Chat chat) => !chat.IsRunning && !chat.IsSessionActive
        && chat.WaitingSends.Exists(static message => message.ReplyToSender || ChatQueue.IsAvailableActivity(message))
        && !IsChatRuntimeActive(chat.Id)
        && !IsExternalSendReserved(chat.Id) && !_dataStore.Data.Settings.MyLumi.IsAsleep(chat);

    private static bool HasUnfinishedSession(Chat chat)
        => chat is { UnfinishedTurn: not UnfinishedChatTurn.None, RuntimeSessionId.Length: > 0 } && !AgentRuntimeRegistry.Moves(chat);

    private void SetUnfinishedTurn(Chat chat, UnfinishedChatTurn turn)
    {
        if (chat.UnfinishedTurn == turn)
            return;
        chat.UnfinishedTurn = turn;
        QueueSaveChatIndex(chat);
    }

    internal Task<string?> TrySetChatPausedAsync(Chat chat, bool paused)
        => TrySetChatPausedAsync(chat, paused, reservation: null);

    private Task<string?> TrySetChatPausedAsync(Chat chat, bool paused, ExternalSendReservation? reservation)
    {
        // Leaving a paused conversation for another agent only releases Lumi's queue, not a turn on that agent.
        if (!CapabilitiesFor(chat).CanPause && (paused || !AgentRuntimeRegistry.Moves(chat)))
            return Task.FromResult<string?>(Loc.Get("AgentRuntime_Incompatible"));
        var runtime = GetOrCreateRuntimeState(chat.Id);
        if (runtime.StopOperation is { IsCompleted: false } stopping)
            return SetPauseAfterTransitionAsync(chat, paused, reservation, stopping);
        if (runtime.PauseResumeOperation is { IsCompleted: false } pending)
        {
            // A second Pause can arrive during reconnect or model preparation, before the continuation is submitted.
            if (paused && runtime.ResumeSetup is { } setup)
                setup.Cancel();
            else if (paused && runtime.IsContinuationTurn)
                ReleaseChatCancellation(chat.Id, cancel: true);
            return SetPauseAfterTransitionAsync(chat, paused, reservation, pending);
        }

        Task<string?>? operation = null;
        operation = runtime.PauseResumeOperation = RunAsync();
        return operation;

        async Task<string?> RunAsync()
        {
            string? result = null;
            var completedSuccessfully = false;
            try
            {
                result = await SetChatPausedCoreAsync(chat, runtime, paused, reservation);
                completedSuccessfully = true;
                return result;
            }
            finally
            {
                if (ReferenceEquals(runtime.PauseResumeOperation, operation))
                    runtime.PauseResumeOperation = null;
                runtime.ResumeSetup = null;
                if (!_isDisposed)
                {
                    void FinishOnUi()
                    {
                        if (_isDisposed)
                            return;
                        OnPropertyChanged(nameof(IsSessionActive));
                        RefreshChatPauseState(runtime);
                        // A quick continuation can reach idle before the resume operation releases its guard.
                        if (!paused && completedSuccessfully && result is null)
                            ScheduleQueuedBusySendDrain(chat.Id);
                    }

                    if (Dispatcher.UIThread.CheckAccess())
                        FinishOnUi();
                    else
                        Dispatcher.UIThread.Post(FinishOnUi);
                }
            }
        }
    }

    private async Task<string?> SetPauseAfterTransitionAsync(
        Chat chat, bool paused, ExternalSendReservation? reservation, Task<string?> pending)
    {
        var error = await pending;
        return error ?? await TrySetChatPausedAsync(chat, paused, reservation);
    }

    private async Task<string?> SetChatPausedCoreAsync(
        Chat chat, ChatRuntimeState runtime, bool paused, ExternalSendReservation? reservation)
    {
        var resumeInterrupted = reservation is not null;
        if (resumeInterrupted ? !CanResumeInterruptedTurn(chat) : chat.IsPaused == paused)
            return null;

        PauseError = null;
        var continuationStarted = false;
        var resumeToken = reservation?.CancellationToken ?? CancellationToken.None;
        try
        {
            if (paused)
            {
                var hasSubmittedTurn = HasSubmittedCopilotTurn(runtime) && !runtime.PauseGate.IsWaiting;
                chat.PauseNeedsContinuation = hasSubmittedTurn;
                chat.PauseContinuesAutopilot = hasSubmittedTurn && runtime.IsComposerAutopilot;
                SetChatPaused(chat, true);
                if (!hasSubmittedTurn)
                    return null;

                if (CachedSession(chat.Id) is { } session)
                    await session.SetDrainPausedAsync(true);
                var stopError = await StopGenerationWithIntentAsync(
                    chat, resolvePendingSteersAsFailed: true, preservePause: true);
                if (stopError is not null)
                    throw new InvalidOperationException(stopError);
                RefreshChatPauseState(runtime);
                return null;
            }

            if (!resumeInterrupted && (!chat.PauseNeedsContinuation || AgentRuntimeRegistry.Moves(chat)))
            {
                chat.PauseNeedsContinuation = false;
                chat.PauseContinuesAutopilot = false;
                SetChatPaused(chat, false);
                return null;
            }

            if (string.IsNullOrWhiteSpace(chat.RuntimeSessionId) || _pendingSessionInvalidations.Contains(chat.Id))
                throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);
            var service = _agentRuntimes.ForChat(chat).RequireService();
            var reopens = _pendingSessionReconfigurations.Contains(chat.Id) || HasPromptDetailMismatch(chat);
            // Reconfiguring releases the old session's cancellation source, not this pending resume.
            using var setup = !service.IsConnected || reopens || NeedsSessionSetup(chat)
                ? CancellationTokenSource.CreateLinkedTokenSource(resumeToken) : null;
            if (setup is not null)
            {
                runtime.ResumeSetup = setup;
                resumeToken = setup.Token;
                SetSessionSetupStatus(chat, !service.IsConnected ? Loc.Status_Connecting : Loc.Status_Resuming);
                if (CurrentChat?.Id == chat.Id)
                    NotifyChatPausePropertiesChanged();
            }
            if (!service.IsConnected)
                await service.ConnectAsync(resumeToken);
            if (_pendingSessionReconfigurations.Contains(chat.Id) || HasPromptDetailMismatch(chat))
                ReconfigureSession(chat);
            var restored = !NeedsSessionSetup(chat)
                || await EnsureSessionAsync(chat, resumeToken, allowCreateFallback: false);
            resumeToken.ThrowIfCancellationRequested();
            if (!restored || CachedSession(chat.Id) is not { } resumedSession)
                throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);

            var cancellation = new CancellationTokenSource();
            _ctsSources[chat.Id] = cancellation;
            // Stop cancels and disposes this source, including during a same-ID account reload.
            resumeToken = cancellation.Token;
            ClearManualStopRequested(chat.Id);
            BeginChatLifecycleTurn(chat);
            continuationStarted = true;
            runtime.IsContinuationTurn = true;
            runtime.IsComposerAutopilot = resumeInterrupted
                ? chat.UnfinishedTurn == UnfinishedChatTurn.Autopilot : chat.PauseContinuesAutopilot;
            runtime.ResumeSetup = null;
            MarkRuntimeActive(runtime, Loc.Status_Thinking);
            reservation?.Dispose();
            if (!resumeInterrupted)
            {
                chat.PauseNeedsContinuation = false;
                SetChatPaused(chat, false);
            }
            if (CurrentChat?.Id == chat.Id)
            {
                ApplyDisplayedRuntimeState(runtime);
                NotifyChatPausePropertiesChanged();
            }
            await AcquireByokRateSlotAsync(chat, resumeToken);
            // The interruption dropped a switch queued for the end of the turn: the work goes on with the pick.
#pragma warning disable GHCP001
            var selection = ReadTurnModelSelection(chat);
            try
            {
                await PrepareSessionModelForTurnAsync(
                    chat, resumedSession, selection, resumeToken, waitForDeferred: false);
            }
            catch (Exception ex) when (CopilotService.IsManagedPolicySettlementRace(ex)
                || ex is CopilotAccountReloadRequiredException)
            {
                resumeToken.ThrowIfCancellationRequested();
                EvictSessionHandleForSameIdResume(chat, ex);
                if (!await EnsureSessionAsync(chat, resumeToken, allowCreateFallback: false)
                    || CachedSession(chat.Id) is not { } reattached)
                    throw;
                resumedSession = reattached;
                selection = ReadTurnModelSelection(chat);
                await PrepareSessionModelForTurnAsync(
                    chat, resumedSession, selection, resumeToken, waitForDeferred: false);
            }
            await resumedSession.ApplyTurnOptionsAsync(resumeToken);
            await resumedSession.SetDrainPausedAsync(false, resumeToken);
            while (selection != ReadTurnModelSelection(chat))
            {
                selection = ReadTurnModelSelection(chat);
                await PrepareSessionModelForTurnAsync(
                    chat, resumedSession, selection, resumeToken, waitForDeferred: false);
            }
            resumeToken.ThrowIfCancellationRequested();
            if (!CanSubmitToCachedSession(chat.Id))
                throw new InvalidOperationException(Loc.Get("ModelSwitch_CannotUse", DescribeModelSelection(chat)));
            if (!string.IsNullOrWhiteSpace(selection.Model))
                runtime.ActiveModelId = selection.Model;
            if (runtime.IsComposerAutopilot)
            {
                // An empty batch can resume the agent loop, but it does not start a native Autopilot run.
                runtime.ExpectTurnStartUserEcho = true;
                await resumedSession.SendAsync(new MessageOptions
                {
                    Prompt = "Continue the interrupted work in this conversation. Use the existing plan and verify the result.",
                    AgentMode = AgentMode.Autopilot,
                    Source = MessageSource.Automation("lumi-resume")
                }, resumeToken);
            }
            else
                await resumedSession.ContinueAsync(resumeToken);
#pragma warning restore GHCP001
            chat.PauseContinuesAutopilot = false;
            QueueSaveChatIndex(chat);
            return null;
        }
        catch (OperationCanceledException) when (resumeToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning($"[Chat] {(paused ? "Pause" : "Resume")} failed for {chat.Id}: {error}");
            if (paused)
            {
                chat.PauseNeedsContinuation = false;
                chat.PauseContinuesAutopilot = false;
                SetChatPaused(chat, false);
                if (CachedSession(chat.Id) is { } session)
                {
                    try { await session.SetDrainPausedAsync(false); }
                    catch (Exception releaseError)
                    {
                        System.Diagnostics.Trace.TraceWarning($"[Chat] Could not release queue pause for {chat.Id}: {releaseError}");
                    }
                }
            }
            else if (!resumeInterrupted || continuationStarted)
            {
                ReleaseChatCancellation(chat.Id, cancel: true);
                MarkRuntimeTerminal(runtime);
                if (!resumeInterrupted)
                {
                    chat.PauseNeedsContinuation = true;
                    SetChatPaused(chat, true);
                }
                if (CurrentChat?.Id == chat.Id)
                    ApplyDisplayedRuntimeState(runtime);
            }
            PauseError = Loc.Get(paused ? "Chat_PauseFailed" : "Chat_ResumeFailed", error.Message);
            runtime.StatusText = PauseError;
            if (CurrentChat?.Id == chat.Id)
                StatusText = PauseError;
            return PauseError;
        }
    }

    internal void SetChatPaused(Chat chat, bool paused)
    {
        chat.IsPaused = paused;
        if (_runtimeStates.TryGetValue(chat.Id, out var runtime))
        {
            runtime.PauseGate.SetPaused(paused);
            RefreshChatPauseState(runtime);
        }
        else
            chat.IsPausePending = false;

        // A turn paused before hand-off waits on the live gate. After a restart only the paused queue remains.
        if (_sentTurns.TryGetValue(chat.Id, out var turn) && !turn.IsHandedOff
            && chat.Messages.FindLast(message => message.Id == turn.MessageId) is { ReplyToSender: true } opening
            && opening.IsPendingPausedSend != paused)
        {
            opening.IsPendingPausedSend = paused;
            QueueSaveChat(chat, saveIndex: false);
        }

        // "Switch now" resumes at once, so the messages queued for after the reply stay queued.
        if (paused && runtime?.IsSwitchingModel != true)
            HoldWaitingSendsForPause(chat);
        if (_queuedBusySendPrompts.TryGetValue(chat.Id, out var queued))
        {
            foreach (var message in queued)
            {
                if (paused)
                    message.IsPendingPausedSend = true;
                var canSendNow = !paused && IsChatRuntimeActive(chat.Id);
                message.CanSendNowWhenQueued = canSendNow;
                if (ResolveQueuedViewModel(message) is { } viewModel)
                    viewModel.CanSendNowWhenQueued = canSendNow;
            }
            if (paused)
                QueueSaveChat(chat, saveIndex: false);
        }
        QueueSaveChatIndex(chat);
        if (!paused)
            ScheduleQueuedBusySendDrain(chat.Id);
    }

    private void RefreshChatPauseState(ChatRuntimeState runtime)
    {
        if (_isDisposed || runtime.Chat is not { } chat)
            return;

        chat.IsPausePending = chat.IsPaused
                              && (runtime.StopOperation is { IsCompleted: false }
                                  // A command Copilot kept running through the pause doesn't hold it up.
                                  || (runtime.IsSessionActive && !runtime.PauseGate.IsWaiting
                                      && runtime.KeptDetachedShellIds.Count == 0));
        if (CurrentChat?.Id == chat.Id)
            NotifyChatPausePropertiesChanged();
    }

    private void NotifyChatPausePropertiesChanged()
    {
        OnPropertyChanged(nameof(CanSubmitInteractions));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(IsPausePending));
        OnPropertyChanged(nameof(IsResumePending));
        OnPropertyChanged(nameof(IsContinuationPending));
        OnPropertyChanged(nameof(ShowPauseStatus));
        OnPropertyChanged(nameof(ShowContinuationStatus));
        OnPropertyChanged(nameof(CanPauseChat));
        OnPropertyChanged(nameof(IsComposerBusy));
        OnPropertyChanged(nameof(IsTranscriptStreaming));
        OnPropertyChanged(nameof(PauseStatusTitle));
        OnPropertyChanged(nameof(PauseStatusDescription));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(HasBackgroundActivity));
        NotifyHeaderRunningChanged();
        NotifyContextActionAvailabilityChanged();
        RefreshModelSwitchNotice();
        if (IsPaused)
            _transcriptBuilder.HideTypingIndicator();
        else if (IsBusy && !IsAwaitingInput && !IsOpenChatJobRunQuiet())
            _transcriptBuilder.ShowTypingIndicator(StatusText);
    }

    private void TrackChatPauseGate(ChatRuntimeState runtime)
    {
        runtime.PauseGate.SetPaused(runtime.Chat?.IsPaused == true);
        runtime.PauseGate.WaitingChanged += () =>
        {
            if (_isDisposed)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (!_isDisposed && runtime.Chat is { } chat
                    && _runtimeStates.GetValueOrDefault(chat.Id) == runtime)
                    RefreshChatPauseState(runtime);
            });
        };
    }
}
