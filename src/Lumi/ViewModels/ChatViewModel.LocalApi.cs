using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.LocalApi;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    internal IEnumerable<string> LocalModelsFor(Chat chat)
    {
        var models = CurrentChat == chat ? ComposerModels() : NewChatModels;
        return models.Where(model => !string.IsNullOrWhiteSpace(model)
            && _modelOptionMetadata.GetValueOrDefault(model)?.RequiresOptIn != true
            && !IsModelBlockedByByokOnlyFlag(model) && !ResolveModelRouteForChat(model).IsInvalidByok
            && RuntimeBlockReason(chat, model, ChatRunOptions.None) is null);
    }

    internal Task ApplyLocalModelAsync(Chat chat)
    {
        // A pick by an editor must never change the user's new-chat defaults.
        if (CurrentChat == chat && !IsEditingMessage)
        {
            CancelPendingMidSessionModelSync();
            ApplyModelSelection(chat.LastModelUsed, chat.LastReasoningEffortUsed, chat.LastContextWindowTierUsed);
        }
        return SwitchChatModelMidSessionAsync(chat, chat.LastModelUsed, chat.LastReasoningEffortUsed, chat.LastContextWindowTierUsed);
    }

    internal Task CloseLocalSessionAsync(Chat chat, CancellationToken ct)
    {
        // The adapter has already cancelled its own prompt. Another client or the desktop may have taken over.
        if (!_runtimeStates.TryGetValue(chat.Id, out var runtime) || runtime.LocalTurn is not null
            || chat.IsPaused || IsChatBusyForSend(chat.Id))
            return Task.CompletedTask;

        if (runtime.HasActiveWork)
        {
            runtime.ReleaseLocalSessionWhenIdle = true;
            return Task.CompletedTask;
        }
        ReleaseCachedSessionForSameIdResume(chat);
        return AwaitPendingSessionReleaseAsync(chat.Id, ct);
    }

    internal async Task<LocalChatReply> SendLocalTurnAsync(LocalChatTurn turn, string prompt, Action validate)
    {
        var chat = turn.Chat;
        var runtime = GetOrCreateRuntimeState(chat.Id);
        using var reservation = TryReserveExternalSend(chat.Id) ?? throw LocalChatTurn.Busy();
        var project = _dataStore.Data.Projects.Find(p => p.Id == chat.ProjectId);
        if (turn.Connectors.Length > 0)
        {
            if (runtime.HasActiveWork)
                throw LocalChatTurn.Busy();
            InvalidateSessionConfiguration(chat);
        }

        void CheckAdmission()
        {
            validate();
            // A queued send would have no turn of its own to observe or cancel.
            if (turn.Sequence == 0 && HasActiveSessionConfigurationConflict(chat, ResolveSelectedModelForChat(chat)))
                throw LocalChatTurn.Busy();
        }

        try
        {
            var options = CapabilitiesFor(chat, ResolveSelectedModelForChat(chat)).HasRunOptions
                ? chat.LocalApiRunOptions : ChatRunOptions.None;
            await SendExternalMessageAsync(chat, prompt, "API", turn.Token, runOptions: options,
                reservationToken: reservation.Token, reservedProjectId: chat.ProjectId,
                reservedProjectDirectory: project?.WorkingDirectory, validateBeforeSend: CheckAdmission,
                onTurnStarted: () =>
                {
                    runtime.LocalTurn = turn;
                    turn.Start(runtime.LifecycleTurnSequence);
                    if (turn.WaitForInput)
                        MarkTurnAttended(chat.Id);
                });
            if (turn.Sequence == 0)
                throw LocalChatTurn.Busy();

            // SendExternalMessageAsync can reconnect and retry during submission. Only
            // the session it returns with is responsible for delivering the answer.
            turn.AwaitingReply = true;
            if (!_sessionCache.ContainsKey(chat.Id))
                turn.Fail();
            return await turn.Completion.WaitAsync(turn.Token)
                ?? throw TurnFailed();
        }
        catch (OperationCanceledException) when (turn.Token.IsCancellationRequested || runtime.ManualStopRequested)
        {
            if (runtime.LocalTurn == turn && runtime.LifecycleTurnSequence == turn.Sequence
                && !turn.Completion.IsCompleted && runtime.IsBusy && !runtime.ManualStopRequested)
            {
                if (await StopGenerationWithIntentAsync(chat, resolvePendingSteersAsFailed: true,
                        preservePause: false, mainTurnOnly: true) is { } error)
                    throw new LocalApiException(502, "stop_failed", error);
            }
            if (turn.Interruption is { } reason)
                throw reason;
            return new(chat.Id, "", "cancelled");
        }
        catch (OperationCanceledException)
        {
            throw TurnFailed();
        }
        finally
        {
            if (runtime.LocalTurn == turn)
            {
                runtime.LocalTurn = null;
                // Setup can end before there's a session to emit idle (e.g. a connector was denied).
                if (runtime.LifecycleTurnSequence == turn.Sequence && !_sessionCache.ContainsKey(chat.Id))
                    ReleaseChatCancellation(chat.Id, cancel: false);
                if (turn.Connectors.Length > 0)
                    ReleaseLocalConnectors(chat, runtime);
            }
        }

        static LocalApiException TurnFailed() =>
            new(502, "turn_failed", "Lumi could not finish this turn. Check the chat for details.");
    }

    private void ReleaseLocalConnectors(Chat chat, ChatRuntimeState runtime)
    {
        if (runtime.ReleaseLocalSessionWhenIdle && !runtime.HasActiveWork)
        {
            runtime.ReleaseLocalSessionWhenIdle = false;
            ReleaseCachedSessionForSameIdResume(chat);
            return;
        }
        if (chat.LocalApiKeyId is null || !_sessionMcpPlans.TryGetValue(chat.Id, out var plan) || plan.Servers.Count == 0)
            return;

        // The answer can precede session.idle. Never evict attached work, but don't leave
        // a client program and its environment in the idle session cache either.
        if (runtime.IsSessionActive || runtime.HasPendingBackgroundWork)
            _pendingSessionReconfigurations.Add(chat.Id);
        else
            ReleaseCachedSessionForSameIdResume(chat);
    }

    // Starting a connector runs a program before any of its tools are called. A client cannot
    // consent to that itself. Show the argument boundaries and variable names, never their values.
    private async Task<McpSessionPlan> PrepareLocalConnectorsAsync(Chat chat, string workDir, CancellationToken ct)
    {
        if (_runtimeStates.GetValueOrDefault(chat.Id)?.LocalTurn is not { Connectors.Length: > 0 } turn)
            return McpSessionPlan.Empty;

        var sessionId = $"local-{turn.Id:N}";
        foreach (var server in turn.Connectors)
        {
            ct.ThrowIfCancellationRequested();
            var requestId = Guid.NewGuid().ToString("N");
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var prompt = new PermissionPromptRequestCommands
            {
                FullCommandText = JsonSerializer.Serialize([server.Command, .. server.Args], AppDataJsonContext.Default.StringArray),
                Intention = Loc.Get("LocalApi_Launch", server.Name, workDir),
                Warning = Loc.Get("LocalApi_LaunchWarning",
                    JsonSerializer.Serialize(server.Env.Select(e => e.Name).ToArray(), AppDataJsonContext.Default.StringArray)),
                CommandIdentifiers = [],
                CanOfferSessionApproval = false
            };
            var card = PresentPermissionRequest(chat, sessionId, requestId, prompt, managed: true,
                (answer, _, _) => Task.FromResult(decision.TrySetResult(
                    answer is PermissionDecisionApproveOnce { ApprovedInteractively: true })));
            try
            {
                if (card is null || !await decision.Task.WaitAsync(ct))
                    throw new LocalApiException(403, "connector_denied", Loc.Get("LocalApi_LaunchDenied"));
            }
            finally
            {
                if (card is { IsPending: true })
                    CompletePermissionRequest(chat.Id, sessionId, requestId);
            }
        }
        ct.ThrowIfCancellationRequested();
        return McpSessionPlanner.ForLocalClient(turn.Connectors, workDir, _dataStore.Data.Settings.McpToolTimeoutSeconds);
    }
}
