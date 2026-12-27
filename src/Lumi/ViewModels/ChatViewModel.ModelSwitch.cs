using System.Diagnostics;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.UI;
using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

/// <summary>What the bar above the composer says about a model picked while Lumi works.</summary>
public enum ModelSwitchNotice
{
    None,
    /// <summary>
    /// The pick waits for the running reply to end. "Switch now" can move the work over at once, unless a
    /// session refresh is already pending (e.g. account/policy settings changed mid-reply), in which case
    /// the next message applies it.
    /// </summary>
    Pending,
    /// <summary>"Switch now" is moving the running work to the pick.</summary>
    Switching,
    /// <summary>For a moment after the running work took the pick: a new reasoning effort, or "Switch now".</summary>
    Applied
}

/// <summary>
/// Changing the model or reasoning effort while Lumi works. The runtime applies a new reasoning effort from
/// the running turn's next step, but switches models only between turns, so a model picked mid-reply waits
/// in its queue. The bar above the composer says when the pick takes over and offers "Switch now", which
/// interrupts the running step the way Pause does and resumes the same work on the new model.
/// </summary>
public partial class ChatViewModel : IModelSwitchNotice
{
    private static readonly TimeSpan ModelSwitchAppliedDuration = TimeSpan.FromSeconds(4);

    /// <summary>Serializes switching a session's model, so a newer pick always replaces the one queued.</summary>
    private readonly SemaphoreSlim _modelSwitchGate = new(1, 1);
    private (Guid ChatId, string Selection)? _modelSwitchApplied;
    private CancellationTokenSource? _modelSwitchAppliedCts;

    internal event Action<Guid>? ModelSwitchStateChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModelSwitchNotice), nameof(IsModelSwitchPending),
        nameof(IsModelSwitchInProgress), nameof(IsModelSwitchApplied))]
    private ModelSwitchNotice _modelSwitchNotice;

    [ObservableProperty] private string _modelSwitchNoticeText = "";
    [ObservableProperty] private string _switchModelNowToolTip = "";

    /// <summary>A pick waits for the reply and can take over the running work now.</summary>
    [ObservableProperty] private bool _canSwitchModelNow;

    public bool HasModelSwitchNotice => ModelSwitchNotice != ModelSwitchNotice.None;
    public bool IsModelSwitchPending => ModelSwitchNotice == ModelSwitchNotice.Pending;
    public bool IsModelSwitchInProgress => ModelSwitchNotice == ModelSwitchNotice.Switching;
    public bool IsModelSwitchApplied => ModelSwitchNotice == ModelSwitchNotice.Applied;
    ICommand IModelSwitchNotice.SwitchModelNowCommand => SwitchModelNowCommand;

    /// <summary>"Switch now" passes through a pause, which the chat on screen shouldn't show as one.</summary>
    private bool IsCurrentChatSwitchingModel
        => CurrentChat is { } chat && _runtimeStates.TryGetValue(chat.Id, out var runtime) && runtime.IsSwitchingModel;

    /// <summary>
    /// Switches the chat's live session to a pick and remembers whether the runtime queued it until the
    /// running turn ends. A newer pick replaces the one waiting, so the queue never holds two.
    /// </summary>
    private async Task<bool> SwitchSessionModelAsync(
        Chat chat,
        IAgentSession session,
        SessionModelRoute route,
        SetModelOptions options,
        CancellationToken selectionToken)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        await _modelSwitchGate.WaitAsync(selectionToken);
        try
        {
            if (runtime.PendingModelSwitch is { } waiting)
                await session.RemoveQueuedSwitchAsync(waiting.QueueIds);
            runtime.PendingModelSwitch = null;
            var sessionModelId = route.SessionModelId
                ?? throw new InvalidOperationException(Loc.Byok_Error_StaleModel);
            if (!route.IsByok)
            {
                if (runtime.HasActiveWork && session.WouldChangeAccount(route.SelectionToken))
                {
                    runtime.PendingModelSwitch = new PendingModelSwitch(sessionModelId, [],
                        SelectionToken: route.SelectionToken);
                    return true;
                }
                await session.SelectAccountAsync(route.SelectionToken, selectionToken);
            }
            var result = await session.SwitchModelAsync(route, options, selectionToken);
            if (result.Deferred)
                runtime.PendingModelSwitch = new PendingModelSwitch(sessionModelId, result.QueueIds,
                    SelectionToken: route.SelectionToken);
            else if (runtime.IsBusy && !chat.IsPaused)
                ShowModelSwitchApplied(chat);
            return true;
        }
        finally
        {
            _modelSwitchGate.Release();
            NotifyModelSwitchChanged(chat.Id);
        }
    }

    /// <summary>
    /// When a session refresh is already pending (for example after changing account or policy settings
    /// mid-reply), defer the model pick to the next message's refreshed session without offering Switch now.
    /// </summary>
    private async Task WaitForSessionRebuildAsync(
        Chat chat, string sessionModelId, string modelSelection, CancellationToken selectionToken)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        await _modelSwitchGate.WaitAsync(selectionToken);
        try
        {
            if (runtime.PendingModelSwitch is { } waiting && CachedSession(chat.Id) is { } session)
                await session.RemoveQueuedSwitchAsync(waiting.QueueIds);
            runtime.PendingModelSwitch = runtime.IsBusy
                ? new PendingModelSwitch(sessionModelId, [], NeedsNewSession: true, SelectionToken: modelSelection)
                : null;
        }
        finally
        {
            _modelSwitchGate.Release();
            NotifyModelSwitchChanged(chat.Id);
        }
    }

    private readonly record struct TurnModelSelection(string? Model, string? Effort, string? Tier, bool FromMessage = false);

    // Copilot normally follows the live picker. A My Lumi send held for a new runtime keeps the
    // account it was accepted for, even if the next pick is another account on that runtime.
    private static string? AcceptedTurnModel(Chat? chat, ChatMessage? message) =>
        message?.Model is { } model && (AgentRuntimeRegistry.IsAgentModel(model)
            || chat is { IsCompanion: true } && (message.RequiresFreshTurn || AgentRuntimeRegistry.IsAgentModel(chat.LastModelUsed)))
            ? model : null;

    private TurnModelSelection ReadTurnModelSelection(Chat chat, bool useStoredModelOptions = false, ChatMessage? startingMessage = null)
    {
        if (startingMessage is not null && AcceptedTurnModel(chat, startingMessage) is { } accepted)
            return new(accepted, ResolveReasoningEffortForModel(startingMessage.ReasoningEffort, accepted),
                ResolveContextWindowTierForModel(startingMessage.ContextWindowTier, accepted), FromMessage: true);

        var model = ResolveSelectedModelForChat(chat);
        return new(
            model,
            useStoredModelOptions
                ? ResolveReasoningEffortForModel(chat.LastReasoningEffortUsed, model)
                : ResolvePersistedReasoningEffortForChat(chat, model),
            useStoredModelOptions
                ? ResolveContextWindowTierForModel(chat.LastContextWindowTierUsed, model)
                : ResolveSelectedContextWindowTierForChat(chat, model));
    }

    // False means the send must recheck a newer pick or wait for a queued switch. No prompt has been sent.
    private async Task<bool> PrepareSessionModelForTurnAsync(
        Chat chat, IAgentSession session, TurnModelSelection selection, CancellationToken cancellationToken,
        bool waitForDeferred = true)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        await _modelSwitchGate.WaitAsync(cancellationToken);
        var pending = runtime.PendingModelSwitch;
        try
        {
            var route = ResolveModelRouteForChat(selection.Model);
            if (route.IsInvalidByok)
                throw new InvalidOperationException(Loc.Byok_Error_StaleModel);
            if (string.IsNullOrWhiteSpace(route.SessionModelId))
                return true;

            try
            {
                if (!IsCachedSessionReadyForUse(chat.Id, selection.Model))
                    throw new InvalidOperationException("The session must be refreshed before using this model.");

                if (!route.IsByok)
                    await session.SelectAccountAsync(route.SelectionToken, cancellationToken);

                var capabilities = ByokConfigHelper.BuildModelCapabilitiesOverride(route.ByokModel, selection.Tier);
                var options = SessionConfigBuilder.CreateSetModelOptions(
                    route.SelectionToken, selection.Effort, selection.Tier, capabilities, route.ByokModel);
#pragma warning disable GHCP001
                async Task<bool> IsSelectedModelLiveAsync(bool defaultAutoRequested = false)
                {
                    var live = await session.GetCurrentModelAsync(cancellationToken);
                    var autoTier = live.PendingAutoTier ?? live.ActivatingAutoTier ?? live.AutoTier;
                    return route.MatchesRuntimeModel(live.ModelId, live.ProviderId)
                        && (options.ReasoningEffort is null
                            || string.Equals(options.ReasoningEffort, live.ReasoningEffort, StringComparison.OrdinalIgnoreCase))
                        && (options.ContextTier is null || options.ContextTier == (live.ContextTier ?? ContextTier.Default))
                        // Auto preferences can legitimately be staged for activation by this very send.
                        && (options.AutoTier is null || options.AutoTier == autoTier)
                        // The SDK projects a staged reset and an absent pending value both as null.
                        // If there is a committed tier, explicitly request the reset before submitting.
                        && (!options.ResetAutoTier || defaultAutoRequested || autoTier is null);
                }

                if (pending is { NeedsNewSession: false, QueueIds.Count: > 0 }
                    && waitForDeferred
                    && string.Equals(pending.SessionModelId, route.SessionModelId, StringComparison.OrdinalIgnoreCase))
                {
                    if (await session.HasQueuedSwitchAsync(pending.QueueIds, cancellationToken))
                        return false;
                }
#pragma warning restore GHCP001

                if (pending is not null)
                {
                    await session.RemoveQueuedSwitchAsync(pending.QueueIds);
                    runtime.PendingModelSwitch = null;
                }

                var isLive = await IsSelectedModelLiveAsync();
                // The switch gate serializes RPCs, not picker changes while the live model is being read.
                if (waitForDeferred && !selection.FromMessage && selection.Model != ResolveSelectedModelForChat(chat))
                    return false;

                if (isLive)
                {
                    if (!string.Equals(runtime.ActiveModelId, route.SelectionToken, StringComparison.OrdinalIgnoreCase))
                        ApplySessionModelState(chat, runtime, route.SelectionToken, selection.Effort, selection.Tier,
                            updateDisplayed: CurrentChat?.Id == chat.Id);
                    return true;
                }

                var result = await session.SwitchModelAsync(route, options, cancellationToken);
                if (result.Deferred)
                {
                    runtime.PendingModelSwitch = new PendingModelSwitch(route.SessionModelId, result.QueueIds,
                        SelectionToken: route.SelectionToken);
                    if (waitForDeferred && result.QueueIds.Count > 0)
                        return false;
                }

                if (result.Deferred || !await IsSelectedModelLiveAsync(defaultAutoRequested: options.ResetAutoTier))
                    throw new InvalidOperationException("The runtime did not apply the requested model.");
                return true;
            }
            catch (Exception ex) when (ex is CopilotAccountUnavailableException
                or CopilotAccountReloadRequiredException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && session.Service.GetSendRecovery(ex) == SendRecovery.None)
            {
                Trace.TraceWarning("[Chat] Could not use the requested model {0}: {1}", route.SessionModelId, ex.Message);
                throw new InvalidOperationException(
                    Loc.Get("ModelSwitch_CannotUse", FormatModelDisplay(selection.Model) ?? route.SessionModelId), ex);
            }
        }
        finally
        {
            _modelSwitchGate.Release();
            if (pending is not null || runtime.PendingModelSwitch is not null)
                NotifyModelSwitchChanged(chat.Id);
            else if (CurrentChat?.Id == chat.Id)
                RefreshModelSwitchNotice();
        }
    }

    /// <summary>The runtime applied the queued switch when the reply ended: the pick no longer waits.</summary>
    private void ConfirmModelSwitch(
        Chat chat, ChatRuntimeState runtime, IAgentSession session, string? newModel, string? newProviderId = null)
    {
        if (runtime.PendingModelSwitch is not { NeedsNewSession: false } pending)
            return;

        var targetSelection = pending.SelectionToken
            ?? CopilotModelCatalog.GetSessionModelSelection(pending.SessionModelId, autoTier: null);
        if (!ResolveModelRouteForChat(targetSelection).MatchesRuntimeModel(newModel, newProviderId)
            || (!ByokConfigHelper.IsByokModel(targetSelection)
                && session.WouldChangeAccount(pending.SelectionToken)))
            return;

        runtime.PendingModelSwitch = null;
        NotifyModelSwitchChanged(chat.Id);
    }

    /// <summary>
    /// Moves the running work to the picked model now. The runtime switches models only between turns, so
    /// this interrupts the running step as Pause does (dropping the queued switch) and resumes the same work:
    /// the resume applies the pick first, and the agent picks the interrupted step up on the new model.
    /// </summary>
    [RelayCommand]
    private async Task SwitchModelNow()
    {
        if (CurrentChat is { } chat)
            await TrySwitchModelNowAsync(chat, ResolveSelectedModelForChat(chat));
    }

    internal async Task<string?> TrySwitchModelNowAsync(Chat chat, string? expectedModel)
    {
        var model = ResolveSelectedModelForChat(chat);
        if (string.IsNullOrWhiteSpace(expectedModel) || !string.Equals(model, expectedModel, StringComparison.OrdinalIgnoreCase)
            || GetModelSwitchState(chat) != RemoteModelSwitchState.AfterReply
            || !_runtimeStates.TryGetValue(chat.Id, out var runtime)
            || !string.Equals(runtime.PendingModelSwitch?.SessionModelId, ResolveModelRouteForChat(model).SessionModelId,
                StringComparison.OrdinalIgnoreCase))
        {
            return Loc.Get("ModelSwitch_NoLongerPending");
        }

        SetModelSwitching(chat, runtime, switching: true);
        string? error;
        try
        {
            error = await TrySetChatPausedAsync(chat, paused: true);
            // A Stop pressed during the switch ends the work instead.
            if (error is null && chat.IsPaused)
                error = await TrySetChatPausedAsync(chat, paused: false);
        }
        finally
        {
            SetModelSwitching(chat, runtime, switching: false);
        }

        if (chat.IsPaused)
        {
            // The work couldn't resume, so the chat stays paused and holds its queued messages as a pause does.
            SetChatPaused(chat, paused: true);
            return error;
        }

        if (error is null && runtime is { PendingModelSwitch: null, IsBusy: true })
            ShowModelSwitchApplied(chat);
        return error;
    }

    private void SetModelSwitching(Chat chat, ChatRuntimeState runtime, bool switching)
    {
        runtime.IsSwitchingModel = switching;
        if (CurrentChat?.Id == chat.Id)
            NotifyChatPausePropertiesChanged();
        ModelSwitchStateChanged?.Invoke(chat.Id);
    }

    /// <summary>For a moment, says the running work now uses the chat's pick.</summary>
    private void ShowModelSwitchApplied(Chat chat)
    {
        _modelSwitchAppliedCts?.Cancel();
        _modelSwitchAppliedCts?.Dispose();
        var previousChatId = _modelSwitchApplied?.ChatId;
        var cancellation = _modelSwitchAppliedCts = new CancellationTokenSource();
        _modelSwitchApplied = (chat.Id, DescribeModelSelection(chat));
        if (previousChatId is { } previousId && previousId != chat.Id)
            NotifyModelSwitchChanged(previousId);
        _ = Task.Delay(ModelSwitchAppliedDuration, cancellation.Token).ContinueWith(
            _ =>
            {
                if (_isDisposed || cancellation.IsCancellationRequested)
                    return;

                Dispatcher.UIThread.Post(() =>
                {
                    if (_isDisposed || !ReferenceEquals(_modelSwitchAppliedCts, cancellation))
                        return;

                    _modelSwitchApplied = null;
                    NotifyModelSwitchChanged(chat.Id);
                });
            },
            cancellation.Token,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);
        NotifyModelSwitchChanged(chat.Id);
    }

    private void NotifyModelSwitchChanged(Guid chatId)
    {
        if (CurrentChat?.Id == chatId)
            RefreshModelSwitchNotice();
        ModelSwitchStateChanged?.Invoke(chatId);
    }

    internal RemoteModelSwitchState GetModelSwitchState(Chat chat)
    {
        var runtime = _runtimeStates.GetValueOrDefault(chat.Id);
        if (runtime is { IsSwitchingModel: true })
            return RemoteModelSwitchState.Switching;
        var selectedModel = ResolveSelectedModelForChat(chat);
        if (IsModelBlockedByByokOnlyFlag(selectedModel))
            return RemoteModelSwitchState.None;
        if (runtime is { PendingModelSwitch: { } pending, IsBusy: true } && !chat.IsPaused
            && (pending.SelectionToken is null || string.Equals(
                pending.SelectionToken, selectedModel, StringComparison.OrdinalIgnoreCase)))
        {
            return pending.NeedsNewSession || runtime.IsPreparingModelForTurn
                ? RemoteModelSwitchState.NextMessage
                : RemoteModelSwitchState.AfterReply;
        }
        return _modelSwitchApplied is { } applied && applied.ChatId == chat.Id
            && applied.Selection == DescribeModelSelection(chat)
            ? RemoteModelSwitchState.Applied
            : RemoteModelSwitchState.None;
    }

    /// <summary>The chat's pick as the picker names it: the model, and its reasoning effort when it has one.</summary>
    private string DescribeModelSelection(Chat chat)
    {
        var model = ResolveSelectedModelForChat(chat);
        var name = FormatModelDisplay(model) ?? "";
        var effort = ResolvePersistedReasoningEffortForChat(chat, model);
        return string.IsNullOrWhiteSpace(effort)
            ? name
            : $"{name} · {ModelSelectionHelper.EffortToDisplay(effort)}";
    }

    /// <summary>Recomputes the bar above the composer for the chat on screen.</summary>
    private void RefreshModelSwitchNotice()
    {
        var notice = ModelSwitchNotice.None;
        var text = "";
        var toolTip = "";
        var canSwitchNow = false;
        if (CurrentChat is { } chat)
        {
            switch (GetModelSwitchState(chat))
            {
                case RemoteModelSwitchState.Switching:
                    notice = ModelSwitchNotice.Switching;
                    text = Loc.Get(nameof(Loc.ModelSwitch_Switching), DescribeModelSelection(chat));
                    break;
                case RemoteModelSwitchState.AfterReply:
                    var selection = DescribeModelSelection(chat);
                    notice = ModelSwitchNotice.Pending;
                    canSwitchNow = true;
                    text = Loc.Get(nameof(Loc.ModelSwitch_Pending), selection);
                    toolTip = Loc.Get(nameof(Loc.ModelSwitch_SwitchNowToolTip), selection);
                    break;
                case RemoteModelSwitchState.NextMessage:
                    notice = ModelSwitchNotice.Pending;
                    text = Loc.Get(nameof(Loc.ModelSwitch_NextMessage), DescribeModelSelection(chat));
                    break;
                case RemoteModelSwitchState.Applied:
                    notice = ModelSwitchNotice.Applied;
                    text = Loc.Get(nameof(Loc.ModelSwitch_Applied), DescribeModelSelection(chat));
                    break;
            }
        }

        ModelSwitchNoticeText = text;
        SwitchModelNowToolTip = toolTip;
        CanSwitchModelNow = canSwitchNow;
        ModelSwitchNotice = notice;
    }
}
