using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

internal sealed class AssistantTurnBoundaryTracker
{
    private readonly object _sync = new();
    private readonly HashSet<string> _topLevelTurnIds = new(StringComparer.Ordinal);

    public bool Begin(string? turnId, int activeSubagentDepth)
    {
        if (string.IsNullOrWhiteSpace(turnId) || !ChatViewModel.IsTopLevelAssistantTurn(activeSubagentDepth))
            return false;

        lock (_sync)
            _topLevelTurnIds.Add(turnId);

        return true;
    }

    public bool End(string? turnId)
    {
        if (string.IsNullOrWhiteSpace(turnId))
            return false;

        lock (_sync)
            return _topLevelTurnIds.Remove(turnId);
    }
}

/// <summary>
/// Copilot session subscription, runtime restoration, and per-chat session cleanup.
/// </summary>
public partial class ChatViewModel
{
    private const int StreamingUiUpdateThrottleMs = 50;

    internal static string? GetNativeMcpServerName(ToolExecutionStartData tool)
    {
        if (tool.McpTransport != McpServerTransport.Stdio)
            return null;

        var name = string.IsNullOrWhiteSpace(tool.McpConfigServerName)
            ? tool.McpServerName
            : tool.McpConfigServerName;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    internal static async Task RestartNativeMcpServerAfterSessionLossAsync(
        ToolExecutionCompleteData tool,
        ConcurrentDictionary<string, string> nativeServersByToolCallId,
        Dictionary<string, long> restartTimes,
        Func<string, Task> restartServerAsync)
    {
        if (!nativeServersByToolCallId.TryRemove(tool.ToolCallId, out var serverName)
            || tool.Success == true
            || !McpStdioServerConnection.IsRecoverableSessionLossMessage(tool.Error?.Message))
        {
            return;
        }

        lock (restartTimes)
        {
            var now = Environment.TickCount64;
            if (restartTimes.TryGetValue(serverName, out var lastRestart)
                && now - lastRestart < 30_000)
            {
                return;
            }

            restartTimes[serverName] = now;
        }

        try
        {
            // Repair the bridge, never replay the failed business call or replace the chat session.
            await restartServerAsync(serverName).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                "[Chat] Native MCP server '{0}' restart after session loss failed: {1}",
                serverName,
                ex.Message);
        }
    }

    /// <summary>
    /// Declines an MCP server's request to borrow the chat's model (MCP sampling). Lumi can't run it:
    /// the SDK's typed <see cref="SamplingRequestedData"/> omits the CreateMessage payload that
    /// <c>mcp.executeSampling</c> needs. Unanswered, the runtime waits forever and the server's tool
    /// call hangs the turn; declined, servers fall back (Azure MCP returns its command list instead).
    /// </summary>
    internal static async Task DeclineMcpSamplingAsync(CopilotSession session, SamplingRequestedData request)
    {
        try
        {
            await session.Rpc.Ui.HandlePendingSamplingAsync(request.RequestId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                "[Chat] Declining MCP sampling from '{0}' failed: {1}",
                request.ServerName,
                ex.Message);
        }
    }

    internal static string? CaptureTurnModelId(string? currentTurnModelId, string? selectedModelId)
        => currentTurnModelId ?? selectedModelId;

    private string? ResolveReportedReplyModel(string? turnModelId, string? reportedModel)
        => string.IsNullOrWhiteSpace(reportedModel)
            || (ByokConfigHelper.IsByokModel(turnModelId)
                && ByokConfigHelper.MatchesWireModelId(_dataStore.Data.Settings, turnModelId, reportedModel))
            ? turnModelId
            : CopilotAccountSelection.AccountOf(turnModelId) is { } account
                ? CopilotAccountSelection.For(account, reportedModel) : reportedModel;

    internal static string? ResetTurnModelIdForTurnStartEcho(bool isTurnStartEcho, string? currentTurnModelId)
        => isTurnStartEcho ? null : currentTurnModelId;

    internal static string? ResolveFinalAssistantContent(
        string? finalEventContent,
        string? streamedContent,
        string? existingStreamingContent)
    {
        var finalContent = NormalizeAssistantContent(finalEventContent);
        if (!string.IsNullOrWhiteSpace(finalContent))
            return finalContent;

        var streamContent = NormalizeAssistantContent(streamedContent);
        if (!string.IsNullOrWhiteSpace(streamContent))
            return streamContent;

        var existingContent = NormalizeAssistantContent(existingStreamingContent);
        return string.IsNullOrWhiteSpace(existingContent) ? null : existingContent;
    }

    internal static bool ShouldIgnoreSessionWarning(SessionWarningEvent warn)
        => string.Equals(warn.Data.WarningType, "telemetry", StringComparison.OrdinalIgnoreCase)
            || (warn.Data.WarningType == "image_limit"
                && warn.Data.Remediation is null
                && string.IsNullOrWhiteSpace(warn.Data.Url));

    internal static bool IsManagedPolicyPausedWarning(SessionWarningEvent warn)
        => string.Equals(warn.Data.WarningType, "managed_plugins", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(warn.Data.Message)
            && (warn.Data.Message.Contains("remain paused", StringComparison.OrdinalIgnoreCase)
                || warn.Data.Message.Contains("could not be applied", StringComparison.OrdinalIgnoreCase));

    internal static bool ShouldDeferAssistantMessageEvent(
        string? finalEventContent, string? phase, bool? ephemeral = null)
        => ephemeral == true
            || (string.IsNullOrWhiteSpace(finalEventContent) && string.IsNullOrWhiteSpace(phase));

    internal void ApplyAutoTierSwitchFailure(
        Chat chat, ChatRuntimeState runtime, SessionAutoTierSwitchFailedData failure, bool updateDisplayed)
    {
        System.Diagnostics.Trace.TraceWarning(
            "[Chat] Auto tier switch failed ({0}): requested={1}, effective={2}",
            failure.Reason, failure.RequestedAutoTier, failure.EffectiveAutoTier);
        var effectiveModel = CopilotModelCatalog.GetSessionModelSelection("auto", failure.EffectiveAutoTier)!;
        var account = CopilotAccountSelection.AccountOf(runtime.ActiveModelId);
        if (account is not null)
            effectiveModel = CopilotAccountSelection.For(account, effectiveModel);
        if (CopilotModelCatalog.IsAutoSelection(chat.LastModelUsed)
            && CopilotAccountSelection.AccountOf(chat.LastModelUsed) == account
            && CopilotModelCatalog.GetAutoTier(chat.LastModelUsed)?.Value == failure.RequestedAutoTier?.Value)
        {
            chat.LastModelUsed = effectiveModel;
            if (updateDisplayed)
                ApplyModelSelection(effectiveModel, chat.LastReasoningEffortUsed, chat.LastContextWindowTierUsed);
        }

        if (CopilotModelCatalog.IsAutoSelection(runtime.ActiveModelId))
        {
            runtime.ActiveModelId = effectiveModel;
            if (updateDisplayed)
                OnPropertyChanged(nameof(ActiveSessionModelId));
        }

        var warning = new ChatMessage
        {
            Role = "system",
            Author = Loc.Author_Warning,
            Content = Loc.Get("ModelPicker_FusionSwitchFailed",
                CopilotModelCatalog.FormatAutoTierLevel(
                    CopilotModelCatalog.GetSessionModelSelection("auto", failure.RequestedAutoTier))
                    ?? Loc.ContextWindow_Default,
                CopilotModelCatalog.FormatAutoTierLevel(effectiveModel) ?? Loc.ContextWindow_Default)
        };
        chat.Messages.Add(warning);
        if (updateDisplayed)
        {
            Messages.Add(new ChatMessageViewModel(warning));
            ScrollToEndRequested?.Invoke();
        }
        QueueSaveChat(chat, saveIndex: true, releaseIfInactive: CurrentChat?.Id != chat.Id);
    }

    internal static bool FinalizeTerminalAssistantMessage(Chat chat, ChatMessage streamingMessage)
    {
        streamingMessage.Content = NormalizeAssistantContent(streamingMessage.Content) ?? string.Empty;
        streamingMessage.IsStreaming = false;
        if (string.IsNullOrWhiteSpace(streamingMessage.Content))
            return false;

        if (!chat.Messages.Any(message => message.Id == streamingMessage.Id))
            chat.Messages.Add(streamingMessage);

        return true;
    }

    internal static void FinalizeTerminalReasoningMessage(ChatMessage reasoningMessage)
        => reasoningMessage.IsStreaming = false;

    /// <summary>Restyles the earlier pieces of a split reply once a later piece revealed them as progress.</summary>
    private void RefreshDemotedAssistantPieces(Chat chat, List<ChatMessage> demoted)
    {
        if (demoted.Count > 0 && CurrentChat?.Id == chat.Id)
            _transcriptBuilder.RefreshAssistantProgress(demoted);
    }

    internal static string? NormalizeAssistantContent(string? content)
        => content?.Trim('\n', '\r');

    private static ChatMessage? AttachSourcesToFinalAssistantMessage(
        Chat chat,
        IReadOnlyList<SearchSource> fetchedSources)
    {
        if (fetchedSources.Count == 0)
            return null;

        ChatMessage? target = null;
        for (var i = chat.Messages.Count - 1; i >= 0; i--)
        {
            var message = chat.Messages[i];
            if (message.Role == "assistant")
            {
                target = message;
                break;
            }

            if (message.Role == "user")
                break;
        }

        if (target is null)
            return null;

        var added = false;
        foreach (var source in fetchedSources)
        {
            if (target.Sources.Any(existing => string.Equals(existing.Url, source.Url, StringComparison.OrdinalIgnoreCase)))
                continue;

            target.Sources.Add(source);
            added = true;
        }

        if (added)
            target.MarkChanged();
        return added ? target : null;
    }

    // A successful task-tool completion only means the wrapper spawned the sub-agent.
    // Keep the card live until the authoritative subagent.completed/subagent.failed event.
    internal static string ResolveToolStartStatus(string? toolName, string? completedStatus)
        => ToolDisplayHelper.IsSubagentTool(toolName) && completedStatus == "Completed"
            ? "InProgress"
            : completedStatus ?? "InProgress";

    internal static bool ShouldApplyToolExecutionCompletionStatus(string? toolName, bool success)
        => !success || !ToolDisplayHelper.IsSubagentTool(toolName);

    /// <summary>
    /// Whether an <c>assistant.turn.end</c> may settle the chat's still-running sub-agent tools.
    /// A sub-agent's own nested turns raise that event too, so reconciling while one is executing
    /// marks the running agent Completed and freezes its duration at its first inner turn — and
    /// because <see cref="ChatMessage.MarkToolFinished"/> is one-shot, the real duration is then
    /// lost for good. Settling a sub-agent belongs to its authoritative
    /// <c>subagent.completed</c>/<c>subagent.failed</c> event; <c>session.idle</c> is the terminal
    /// safety net for a run whose event never arrived.
    /// </summary>
    internal static bool ShouldReconcileSubagentToolsOnTurnEnd(int activeSubagentExecutionDepth)
        => IsTopLevelAssistantTurn(activeSubagentExecutionDepth);

    internal static bool IsTopLevelAssistantTurn(int activeSubagentExecutionDepth)
        => activeSubagentExecutionDepth <= 0;

    internal static IReadOnlyList<ChatMessage> SetInProgressSubagentStatuses(
        Chat chat,
        string terminalStatus,
        Func<ChatMessage, bool>? include = null)
    {
        if (terminalStatus is not ("Completed" or "Failed" or "Stopped" or "Interrupted"))
            throw new ArgumentOutOfRangeException(nameof(terminalStatus), terminalStatus, "Expected a terminal tool status.");

        var changed = new List<ChatMessage>();
        var terminalAt = DateTimeOffset.UtcNow;
        foreach (var message in chat.Messages)
        {
            if (!string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(message.ToolStatus, "InProgress", StringComparison.OrdinalIgnoreCase)
                || !ToolDisplayHelper.IsSubagentTool(message.ToolName)
                || include?.Invoke(message) == false)
            {
                continue;
            }

            message.MarkToolFinished(terminalAt);
            message.ToolStatus = terminalStatus;
            changed.Add(message);
        }

        return changed;
    }

    private static bool HasInProgressSubagentTools(Chat chat)
        => chat.Messages.Any(message =>
            string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase)
            && string.Equals(message.ToolStatus, "InProgress", StringComparison.OrdinalIgnoreCase)
            && ToolDisplayHelper.IsSubagentTool(message.ToolName));

    private void ReconcileInProgressSubagentTools(
        Chat chat,
        string terminalStatus,
        bool updateDisplayedChatUi = true)
    {
        var changed = SetInProgressSubagentStatuses(chat, terminalStatus, message => !_resumedSubagents.Values.Contains(message));
        if (changed.Count == 0 || !updateDisplayedChatUi || CurrentChat?.Id != chat.Id)
            return;

        foreach (var message in changed)
        {
            var viewModel = Messages.FirstOrDefault(candidate =>
                ReferenceEquals(candidate.Message, message) || candidate.Message.Id == message.Id);
            viewModel?.NotifyToolStatusChanged();

            if (terminalStatus == "Interrupted")
                RefreshSubagentCard(chat, message);
            else if (!string.IsNullOrWhiteSpace(message.ToolCallId))
                _transcriptBuilder.UpdateSubagentToolStatus(message.ToolCallId, terminalStatus, message.ToolDurationMs, message.ToolOutput);
        }
    }

    /// <summary>Subscribes to events on a CopilotSession. Each subscription captures its own
    /// streaming state via closures and always updates the Chat model. UI updates are gated
    /// on _activeSession so only the displayed chat's events touch the UI.
    /// Returns <c>false</c> when this surface was disposed while the session was being
    /// created/resumed: the incoming session is released (not subscribed) and callers must NOT
    /// publish it as <c>_activeSession</c> or send on it.</summary>
    private bool SubscribeToSession(
        CopilotSession session,
        Chat chat,
        string workDir,
        Action<Task>? rejectedReleaseStarted = null)
    {
        // Dispose previous subscription for this chat (e.g., session was resumed)
        if (_sessionSubs.TryGetValue(chat.Id, out var oldSub))
            oldSub.Dispose();

        // A resume/create for this chat can hand us a new CopilotSession object for a *different*
        // server session than the one still cached here (the send guard only re-enters session setup
        // when the cached handle's id no longer matches, and create assigns a brand-new id).
        // Overwriting the cache entry would drop that old session WITHOUT sending session.destroy,
        // orphaning its host process and MCP subprocesses forever — GC never reaps them because
        // CopilotSession's finalizer only calls RemoveFromClient. Release it explicitly. We guard on
        // the server id: a same-id handle shares the one server session (and its MCP) with the
        // incoming one, so destroying it would tear down the session we are about to use.
        if (_sessionCache.TryGetValue(chat.Id, out var previousSession)
            && !ReferenceEquals(previousSession, session))
        {
            if (!string.Equals(previousSession.SessionId, session.SessionId, StringComparison.Ordinal))
            {
                _sessionCache.Remove(chat.Id);
                TrackSessionRelease(chat.Id, previousSession);
            }
            else
            {
                AdoptMcpProxyLease(chat.Id, previousSession, session);
            }
        }

        // Invalidation detached the old handle from the SDK registry but retained it here so an
        // abandoned server session could still be destroyed. A successful same-ID resume adopts that
        // server session, so the old handle can now be dropped without destroy. A different-ID
        // replacement abandons the old server session and must release it to reap its MCP processes.
        if (_sessionsPendingResume.Remove(chat.Id, out var pendingSession)
            && !ReferenceEquals(pendingSession, session))
        {
            if (!string.Equals(pendingSession.SessionId, session.SessionId, StringComparison.Ordinal))
                TrackSessionRelease(chat.Id, pendingSession);
            else
                AdoptMcpProxyLease(chat.Id, pendingSession, session);
        }

        // This surface may have been disposed while the session was being created/resumed (the user
        // switched away and the pool evicted us mid-await). Dispose() already swept _sessionCache, so
        // caching now would strand this session: nothing would ever release it, leaking its MCP
        // subprocesses. Release it immediately instead of subscribing.
        if (_isDisposed)
        {
            var releaseTask = TrackSessionRelease(chat.Id, session);
            rejectedReleaseStarted?.Invoke(releaseTask);
            return false;
        }

        _sessionCache[chat.Id] = session;

        // Per-session streaming state — captured by closure, independent per subscription
        ChatMessage? streamingMsg = null;
        ChatMessage? reasoningMsg = null;
        string? turnModelId = null;

        string? AccountModel(string? model)
        {
            if (string.IsNullOrWhiteSpace(model) || ByokConfigHelper.IsByokModel(model))
                return model;
            var native = CopilotAccountSelection.ModelOf(model)!;
            return _copilotService.GetAppliedAccountId(session) is { } account
                ? CopilotAccountSelection.For(account, native) : native;
        }
        var agentName = chat.AgentId.HasValue
            ? _dataStore.Data.Agents.FirstOrDefault(agent => agent.Id == chat.AgentId.Value)?.Name ?? Loc.Author_Lumi
            : Loc.Author_Lumi;
        var runtime = GetOrCreateRuntimeState(chat.Id);
        runtime.LastSessionActivityUtc = DateTimeOffset.UtcNow;
        var sessionTurnSequence = runtime.LifecycleTurnSequence;
        (long Sequence, string Summary)? autopilotCompletion = null;
        var capabilities = GetCapabilities(chat, workDir);
        var nativeMcpServersByToolCallId = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var appServersByToolCallId = new Dictionary<string, string>(StringComparer.Ordinal);
        var nativeMcpRestartTimes = new Dictionary<string, long>(StringComparer.Ordinal);
        var toolParentById = new Dictionary<string, string?>(StringComparer.Ordinal);
        var terminalRootByToolCallId = new Dictionary<string, string>(StringComparer.Ordinal);
        var externalToolCallIdByRequestId = new Dictionary<string, string>(StringComparer.Ordinal);
        var completedToolStatusesByCallId = new Dictionary<string, string>(StringComparer.Ordinal);
        var completedToolOutputsByCallId = new Dictionary<string, string>(StringComparer.Ordinal);
        var assistantTurnBoundaries = new AssistantTurnBoundaryTracker();
        StreamingTextAccumulator? assistantStream = null;
        StreamingTextAccumulator? reasoningStream = null;
        var subagentStateGate = new object();
        var activeSubagentToolCallIds = new List<string>();
        var subagentToolCallIdsByAgentId = new Dictionary<string, string>(StringComparer.Ordinal);
        var subagentAssistantStreams = new Dictionary<string, StreamingTextAccumulator>(StringComparer.Ordinal);
        var subagentReasoningStreams = new Dictionary<string, StreamingTextAccumulator>(StringComparer.Ordinal);
        var pendingFetchedSources = new List<SearchSource>();
        var pendingFetchedSkillRefs = new List<SkillReference>();
        // The agent's SQL plan (session.todos_changed): the root query whose call changed the todos, the
        // latest read of them, and the steps this turn has shown (ToolDisplayHelper.BuildSqlPlanSnapshot).
        string? runningRootSqlToolCallId = null;
        string? lastRootSqlToolCallId = null;
        var sqlPlanReadSequence = 0;
        var sqlPlanShownIds = new HashSet<string>(StringComparer.Ordinal);
        var sqlPlanShownTurnSequence = sessionTurnSequence - 1;
        // File tool calls whose arguments are still streaming in (assistant.tool_call_delta).
        var streamingToolCalls = new Dictionary<string, StreamingToolCall>(StringComparer.Ordinal);
        // Live shell output so far, by tool call (tool.shell_output arrives in chunks).
        var shellOutputByToolCallId = new Dictionary<string, LiveShellOutput>(StringComparer.Ordinal);
        var shellOutputSequencesByCallId =
            new Dictionary<string, Dictionary<ToolShellOutputStream, long>>(StringComparer.Ordinal);

        async Task ReadSqlPlanAsync(string toolCallId, int readSequence)
        {
            IReadOnlyList<SqlTodoRow> rows;
            try
            {
                var todos = await session.Rpc.Plan.ReadSqlTodosWithDependenciesAsync(CancellationToken.None).ConfigureAwait(false);
                rows = todos.Rows.Select(static row => new SqlTodoRow(row.Id, row.Title, row.Status, row.CreatedAt)).ToList();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("[Chat] Could not read the agent's plan: {0}", ex.Message);
                return;
            }

            // Reads can finish out of order; only the latest is the plan as it stands.
            if (readSequence == Volatile.Read(ref sqlPlanReadSequence))
                Dispatcher.UIThread.Post(() => ApplySqlPlan(toolCallId, rows));
        }

        void ApplySqlPlan(string toolCallId, IReadOnlyList<SqlTodoRow> rows)
        {
            var toolMsg = chat.Messages.LastOrDefault(m => m.ToolCallId == toolCallId);
            if (toolMsg is null)
                return;

            // Each turn shows its own plan: steps it has shown stay in view, earlier finished work does not.
            if (sqlPlanShownTurnSequence != sessionTurnSequence)
            {
                sqlPlanShownIds.Clear();
                sqlPlanShownTurnSequence = sessionTurnSequence;
            }

            var turnStartedAt = chat.Messages.LastOrDefault(m => m.Role == "user")?.Timestamp;
            var snapshot = ToolDisplayHelper.BuildSqlPlanSnapshot(rows, turnStartedAt, sqlPlanShownIds);
            if (snapshot is null || snapshot == toolMsg.PlanSnapshot)
                return;

            toolMsg.PlanSnapshot = snapshot;
            QueueSaveChat(chat, saveIndex: false);
            if (IsDisplayedSession() && Messages.LastOrDefault(m => m.Message.ToolCallId == toolCallId) is { } toolVm)
                _transcriptBuilder.ApplyPlanSnapshot(toolVm);
        }

        void TrackStreamingToolCall(AssistantToolCallDeltaData delta)
        {
            if (!streamingToolCalls.TryGetValue(delta.ToolCallId, out var call))
            {
                // Only a file tool takes long enough to write to be worth showing before it starts.
                if (delta.ToolName is not { } name || !ToolDisplayHelper.IsFileEditTool(name))
                    return;

                call = new StreamingToolCall(name, DateTimeOffset.UtcNow);
                streamingToolCalls[delta.ToolCallId] = call;
            }

            if (!call.Append(delta.InputDelta))
                return;

            var toolCallId = delta.ToolCallId;
            var toolName = call.ToolName;
            var filePath = call.FilePath;
            var length = call.Length;
            var startedAt = call.StartedAt;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsDisplayedSession())
                    _transcriptBuilder.ShowToolDraft(toolCallId, toolName, filePath, length, startedAt);
            });
        }

        void ClearStreamingToolCalls()
        {
            if (streamingToolCalls.Count == 0)
                return;

            streamingToolCalls.Clear();
            Dispatcher.UIThread.Post(() =>
            {
                if (IsDisplayedSession())
                    _transcriptBuilder.ClearToolDrafts();
            });
        }

        // Live output of a running command (or the read of one), shown on its terminal row. Output that no
        // longer starts where the command's did (the latest part of a long one) replaces what the row shows.
        void ApplyLiveTerminalOutput(string toolCallId, string? text, bool replaceExistingOutput = false)
        {
            if (!IsDisplayedSession())
                return;

            var toolName = chat.Messages.LastOrDefault(m => m.ToolCallId == toolCallId)?.ToolName;
            if (!ToolDisplayHelper.IsTerminalStreamingTool(toolName)
                && !terminalRootByToolCallId.ContainsKey(toolCallId))
                return;

            var rootToolCallId = ToolDisplayHelper.ResolveRootTerminalToolCallId(toolCallId, toolParentById, terminalRootByToolCallId);
            var output = ToolDisplayHelper.CleanTerminalOutput(text);
            if (string.IsNullOrWhiteSpace(output))
                return;

            ApplyTerminalOutputAndNotify(chat, rootToolCallId, output, replaceExistingOutput);
            _transcriptBuilder.UpdateTerminalOutput(rootToolCallId, output, replaceExistingOutput);
        }

        static void AddPendingSource(List<SearchSource> sources, SearchSource source)
        {
            if (sources.Any(existing => string.Equals(existing.Url, source.Url, StringComparison.OrdinalIgnoreCase)))
                return;

            sources.Add(source);
        }

        void AttachPendingSourcesToFinalAssistantMessage()
        {
            if (pendingFetchedSources.Count == 0)
                return;

            var updatedMessage = AttachSourcesToFinalAssistantMessage(chat, pendingFetchedSources);
            pendingFetchedSources.Clear();

            if (updatedMessage is not null && IsDisplayedSession())
            {
                // Update the sources section in place. A full RebuildTranscript() here would
                // re-parse the entire mounted tail's markdown (heavy for long answers), which is
                // the stutter felt when a web-search chat finishes writing. Fall back to a rebuild
                // only if the live assistant item can't be found.
                if (!_transcriptBuilder.RefreshAssistantSources(updatedMessage))
                    RebuildTranscript();
            }
        }

        bool IsDisplayedSession() => CurrentChat?.Id == chat.Id && _activeSession == session;

        // A reload can replace the displayed message while its SDK stream continues.
        ChatMessageViewModel? DisplayedStream(ChatMessage? message)
        {
            if (message is null)
                return null;
            for (var i = Messages.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(Messages[i].Message, message))
                    return Messages[i];
            }
            return null;
        }

        bool IsAuthoritativeSession()
            => _dataStore.Data.Chats.Contains(chat)
               && _sessionCache.TryGetValue(chat.Id, out var cachedSession)
               && ReferenceEquals(cachedSession, session);

        // Subscribe to CLI process exit — fires instantly when the process is killed,
        // unlike SDK events which go silent on crash.
        var cliExitGeneration = _copilotService.ConnectionGeneration;
        var cliExitHandled = 0;
        void OnCliProcessExited(long exitedGeneration)
        {
            if (exitedGeneration != cliExitGeneration) return;
            if (Interlocked.CompareExchange(ref cliExitHandled, 1, 0) != 0) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (!runtime.HasActiveWork
                    && streamingMsg is null
                    && reasoningMsg is null
                    && !HasInProgressSubagentTools(chat))
                    return;

                var shouldUpdateDisplayedChatUi = CurrentChat?.Id == chat.Id
                    && (!_sessionCache.TryGetValue(chat.Id, out var cachedSession)
                        || ReferenceEquals(cachedSession, session));

                ClearPendingTurnTracking(chat.Id);
                ClearManualStopRequested(chat.Id);
                assistantStream?.CancelPending();
                reasoningStream?.CancelPending();
                FlushAssistantDelta();

                if (streamingMsg is not null)
                {
                    _inProgressMessages.Remove(chat.Id);
                    streamingMsg.IsInterrupted = true;
                    if (FinalizeTerminalAssistantMessage(chat, streamingMsg))
                    {
                        if (shouldUpdateDisplayedChatUi)
                            DisplayedStream(streamingMsg)?.NotifyStreamingEnded();
                    }
                    else if (shouldUpdateDisplayedChatUi && DisplayedStream(streamingMsg) is { } streamingVm)
                    {
                        Messages.Remove(streamingVm);
                    }

                    streamingMsg = null;
                }
                assistantStream?.Clear();

                if (reasoningMsg is not null)
                {
                    reasoningMsg.IsStreaming = false;
                    if (shouldUpdateDisplayedChatUi)
                        DisplayedStream(reasoningMsg)?.NotifyStreamingEnded();
                    reasoningMsg = null;
                }
                reasoningStream?.Clear();

                if (IsAuthoritativeSession())
                {
                    SettleDetachedResumedAgents();
                    ReconcileInProgressSubagentTools(chat, "Interrupted");
                    StopAbandonedToolCalls(chat);
                    SettleInterruptedInteractionReceipt(runtime);
                }
                MarkSessionEnded(runtime);
                if (IsAuthoritativeSession())
                {
                    PublishTerminalChatLifecycleEventOnce(
                        chat,
                        ChatLifecycleEventTypes.Error,
                        Loc.Status_ConnectionLost);
                }
                var wasActive = _activeSession == session;
                if (shouldUpdateDisplayedChatUi)
                {
                    IsBusy = false;
                    IsStreaming = false;
                    StatusText = "";
                    _transcriptBuilder.HideTypingIndicator();
                    _transcriptBuilder.CloseCurrentToolGroup();
                    _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
                    _transcriptBuilder.FlushPendingFileEdits();

                    _transcriptBuilder.AddConnectionLostError(
                        Loc.Status_ConnectionLost,
                        new RelayCommand(() => _ = RetryAfterConnectionLossAsync()));
                    ScrollToEndRequested?.Invoke();
                }

                DetachSessionAfterRemoteShutdown(chat, wasActive: wasActive);
                QueueSaveChat(chat, saveIndex: true, releaseIfInactive: CurrentChat?.Id != chat.Id, touchIndex: true);

                // Reconnect is handled by CopilotService.AutoReconnectAndNotifyAsync —
                // no need to call ForceReconnectAsync from per-session handlers.
            });
        }
        _copilotService.CliProcessExited += OnCliProcessExited;


        string? GetSubagentOutputToolCallId(SessionEvent evt)
        {
            if (IsRootAgentEvent(evt))
                return null;

            if (ResumedSubagent(session, evt.AgentId)?.ToolCallId is { } resumedCall)
                return resumedCall;

            lock (subagentStateGate)
            {
                if (subagentToolCallIdsByAgentId.TryGetValue(evt.AgentId!, out var toolCallId))
                    return toolCallId;
            }

            System.Diagnostics.Trace.TraceWarning(
                $"[Chat] Cannot route {evt.Type} from unknown subagent {evt.AgentId} in chat {chat.Id}.");
            return null;
        }

        void RegisterActiveSubagent(string? toolCallId, string? agentId)
        {
            if (string.IsNullOrWhiteSpace(toolCallId))
                return;

            lock (subagentStateGate)
            {
                activeSubagentToolCallIds.Add(toolCallId);
                if (!string.IsNullOrEmpty(agentId))
                    subagentToolCallIdsByAgentId[agentId] = toolCallId;
            }
        }

        bool UnregisterActiveSubagent(string? toolCallId)
        {
            if (string.IsNullOrWhiteSpace(toolCallId))
                return false;

            lock (subagentStateGate)
            {
                var removed = false;
                for (var i = activeSubagentToolCallIds.Count - 1; i >= 0; i--)
                {
                    if (!string.Equals(activeSubagentToolCallIds[i], toolCallId, StringComparison.Ordinal))
                        continue;

                    activeSubagentToolCallIds.RemoveAt(i);
                    removed = true;
                    break;
                }

                return removed;
            }
        }

        StreamingTextAccumulator GetOrCreateSubagentStream(
            Dictionary<string, StreamingTextAccumulator> streams,
            string toolCallId,
            int initialCapacity,
            Action<string> flushAction)
        {
            lock (subagentStateGate)
            {
                if (!streams.TryGetValue(toolCallId, out var stream))
                {
                    stream = new StreamingTextAccumulator(
                        initialCapacity,
                        TimeSpan.FromMilliseconds(StreamingUiUpdateThrottleMs),
                        () => flushAction(toolCallId));
                    streams[toolCallId] = stream;
                }

                return stream;
            }
        }

        StreamingTextAccumulator? GetSubagentStream(
            Dictionary<string, StreamingTextAccumulator> streams,
            string toolCallId)
        {
            lock (subagentStateGate)
                return streams.TryGetValue(toolCallId, out var stream) ? stream : null;
        }

        void DisposeSubagentStream(
            Dictionary<string, StreamingTextAccumulator> streams,
            string toolCallId)
        {
            StreamingTextAccumulator? stream = null;
            lock (subagentStateGate)
            {
                if (streams.TryGetValue(toolCallId, out stream))
                    streams.Remove(toolCallId);
            }

            stream?.Dispose();
        }

        void UpdateSubagentCardContent(
            string toolCallId,
            bool updateTranscript = false,
            string? transcript = null,
            bool updateReasoning = false,
            string? reasoning = null,
            SubagentRunEntryKind? appendEntryKind = null,
            string? appendEntryText = null)
        {
            // Stamped when the event arrives rather than when the UI thread applies it: the tool calls
            // that follow a finalized message are stamped on arrival too, and the run page orders the
            // agent's messages against its tool calls by these clocks.
            var entryStampedAt = DateTimeOffset.Now;

            void Apply()
            {
                var toolMsg = chat.Messages.LastOrDefault(m => m.ToolCallId == toolCallId)
                    ?? _resumedSubagents.Where(entry => ReferenceEquals(entry.Key.Session, session))
                        .Select(entry => entry.Value).FirstOrDefault(message => message.ToolCallId == toolCallId);
                if (toolMsg is null)
                    return;

                // One parse for the whole payload: this runs on every streaming flush, and the
                // payload grows with the run.
                var payload = SubagentPayload.Parse(toolMsg.Content);

                var agentName = payload.AgentName;
                if (string.IsNullOrWhiteSpace(agentName)
                    && toolMsg.ToolName?.StartsWith("agent:", StringComparison.Ordinal) == true)
                {
                    agentName = toolMsg.ToolName["agent:".Length..];
                }

                var agentDisplayName = payload.AgentDisplayName
                    ?? toolMsg.Author
                    ?? agentName
                    ?? Loc.Chat_BackgroundAgent;
                var nextTranscript = updateTranscript ? transcript ?? string.Empty : payload.Transcript;
                var nextReasoning = updateReasoning ? reasoning ?? string.Empty : payload.Reasoning;

                var entriesJson = payload.EntriesJson;
                if (appendEntryKind is { } entryKind)
                {
                    entriesJson = SubagentRunLog.Append(
                        entriesJson,
                        entryKind,
                        appendEntryText,
                        entryStampedAt);
                }

                var nextContent = BuildSubagentPayloadJson(
                    payload.Description,
                    agentName,
                    agentDisplayName,
                    payload.AgentDescription,
                    payload.Mode,
                    payload.Model,
                    nextTranscript,
                    nextReasoning,
                    payload.Prompt,
                    entriesJson);

                if (string.Equals(toolMsg.Content, nextContent, StringComparison.Ordinal))
                    return;

                toolMsg.Content = nextContent;
                if (IsDisplayedSession())
                {
                    var vm = Messages.LastOrDefault(m => m.Message.ToolCallId == toolCallId);
                    vm?.NotifyContentChanged();
                    if (vm is null && SelectedSubagentRun?.ToolCallId == toolCallId)
                        RefreshSubagentCard(chat, toolMsg);
                }
            }

            // Stream finalization is already marshalled to the UI thread. Applying inline there
            // keeps the final payload update ordered before idle reconciliation and QueueSaveChat,
            // instead of inserting a second dispatcher hop that could persist the stale payload.
            if (Dispatcher.UIThread.CheckAccess())
                Apply();
            else
                Dispatcher.UIThread.Post(Apply);
        }

        void FlushSubagentAssistantDelta(string toolCallId)
        {
            var stream = GetSubagentStream(subagentAssistantStreams, toolCallId);
            var currentContent = stream?.SnapshotOrNull();
            if (currentContent is null)
                return;

            if (IsDisplayedSession())
                _transcriptBuilder.UpdateSubagentTranscriptText(toolCallId, currentContent);
            // Persist to ChatMessage JSON for transcript rebuilds
            UpdateSubagentCardContent(toolCallId, updateTranscript: true, transcript: currentContent);
        }

        void FlushSubagentReasoningDelta(string toolCallId)
        {
            var stream = GetSubagentStream(subagentReasoningStreams, toolCallId);
            var currentContent = stream?.SnapshotOrNull();
            if (currentContent is null)
                return;

            if (IsDisplayedSession())
                _transcriptBuilder.UpdateSubagentReasoningText(toolCallId, currentContent);
            UpdateSubagentCardContent(toolCallId, updateReasoning: true, reasoning: currentContent);
        }

        void CompleteSubagentStreams(string? toolCallId)
        {
            if (string.IsNullOrWhiteSpace(toolCallId))
                return;

            // This runs on the SDK callback thread (SubagentCompleted/Failed finalize their streams
            // before posting), and the flush mutates the sub-agent's bound run timeline. Snapshot the
            // buffers here, dispose them, then marshal the UI work like every other mutation in this
            // handler — flushing inline would touch bound collections off the UI thread.
            var assistantSubagentStream = GetSubagentStream(subagentAssistantStreams, toolCallId);
            assistantSubagentStream?.CancelPending();
            var finalTranscript = assistantSubagentStream?.SnapshotOrNull();
            DisposeSubagentStream(subagentAssistantStreams, toolCallId);

            var reasoningSubagentStream = GetSubagentStream(subagentReasoningStreams, toolCallId);
            reasoningSubagentStream?.CancelPending();
            var finalReasoning = reasoningSubagentStream?.SnapshotOrNull();
            DisposeSubagentStream(subagentReasoningStreams, toolCallId);

            if (finalTranscript is null && finalReasoning is null)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (finalTranscript is not null)
                {
                    if (IsDisplayedSession())
                        _transcriptBuilder.UpdateSubagentTranscriptText(toolCallId, finalTranscript);
                    UpdateSubagentCardContent(toolCallId, updateTranscript: true, transcript: finalTranscript);
                }

                if (finalReasoning is not null)
                {
                    if (IsDisplayedSession())
                        _transcriptBuilder.UpdateSubagentReasoningText(toolCallId, finalReasoning);
                    UpdateSubagentCardContent(toolCallId, updateReasoning: true, reasoning: finalReasoning);
                }
            });
        }

        /// <summary>
        /// Finalizes any sub-agent text still buffered when the session reaches a terminal boundary,
        /// then clears every routing hint. This is especially important for the idle safety-net path:
        /// if a subagent.completed event was lost, its tool-call id would otherwise remain "active"
        /// and route the next top-level assistant reply into the already-finished agent card.
        /// </summary>
        void CompleteAndResetSubagentOutputState()
        {
            List<string> toolCallIds;
            lock (subagentStateGate)
            {
                toolCallIds = activeSubagentToolCallIds
                    .Concat(subagentAssistantStreams.Keys)
                    .Concat(subagentReasoningStreams.Keys)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }

            foreach (var toolCallId in toolCallIds)
                CompleteSubagentStreams(toolCallId);

            ResetSubagentOutputState();
        }

        void ResetSubagentOutputState()
        {
            Volatile.Write(ref runtime.ActiveSubagentExecutionDepth, 0);
            List<StreamingTextAccumulator> streamsToDispose = [];
            lock (subagentStateGate)
            {
                activeSubagentToolCallIds.Clear();
                subagentToolCallIdsByAgentId.Clear();
                streamsToDispose.AddRange(subagentAssistantStreams.Values);
                streamsToDispose.AddRange(subagentReasoningStreams.Values);
                subagentAssistantStreams.Clear();
                subagentReasoningStreams.Clear();
            }

            foreach (var stream in streamsToDispose)
                stream.Dispose();
        }

        void FlushAssistantDelta()
        {
            var currentContent = assistantStream!.SnapshotOrNull();
            if (currentContent is null)
                return;

            runtime.StatusText = Loc.Status_Generating;
            if (streamingMsg is null)
            {
                streamingMsg = new ChatMessage
                {
                    Role = "assistant",
                    Author = agentName,
                    Content = currentContent,
                    IsStreaming = true,
                    Model = turnModelId ?? runtime.ActiveModelId ?? ResolveSelectedModelForChat(chat)
                };
                _inProgressMessages[chat.Id] = streamingMsg;
                if (IsDisplayedSession())
                {
                    Messages.Add(new ChatMessageViewModel(streamingMsg));
                    StatusText = runtime.StatusText;
                    ScrollToEndRequested?.Invoke();
                }

                return;
            }

            if (string.Equals(streamingMsg.Content, currentContent, StringComparison.Ordinal))
                return;

            streamingMsg.Content = currentContent;
            if (IsDisplayedSession())
            {
                DisplayedStream(streamingMsg)?.NotifyContentChanged();
                StatusText = runtime.StatusText;
                ScrollToEndRequested?.Invoke();
            }
        }

        void FlushReasoningDelta()
        {
            var currentReasoning = reasoningStream!.SnapshotOrNull();
            if (currentReasoning is null)
                return;

            runtime.StatusText = Loc.Status_Reasoning;
            if (reasoningMsg is null)
            {
                reasoningMsg = new ChatMessage
                {
                    Role = "reasoning",
                    Author = Loc.Author_Thinking,
                    Content = currentReasoning,
                    IsStreaming = true
                };
                chat.Messages.Add(reasoningMsg);
                if (IsDisplayedSession())
                {
                    Messages.Add(new ChatMessageViewModel(reasoningMsg));
                    StatusText = runtime.StatusText;
                    ScrollToEndRequested?.Invoke();
                }

                return;
            }

            if (string.Equals(reasoningMsg.Content, currentReasoning, StringComparison.Ordinal))
                return;

            reasoningMsg.Content = currentReasoning;
            if (IsDisplayedSession())
            {
                DisplayedStream(reasoningMsg)?.NotifyContentChanged();
                StatusText = runtime.StatusText;
                ScrollToEndRequested?.Invoke();
            }
        }

        void FinalizeCompletedTurnStreams(bool shouldUpdateDisplayedChatUi, bool interrupted)
        {
            FlushAssistantDelta();
            if (streamingMsg is not null)
            {
                _inProgressMessages.Remove(chat.Id);
                streamingMsg.IsInterrupted = interrupted;
                if (FinalizeTerminalAssistantMessage(chat, streamingMsg))
                {
                    if (shouldUpdateDisplayedChatUi)
                        DisplayedStream(streamingMsg)?.NotifyStreamingEnded();
                }
                else if (shouldUpdateDisplayedChatUi && DisplayedStream(streamingMsg) is { } streamingVm)
                {
                    Messages.Remove(streamingVm);
                }

                streamingMsg = null;
            }
            assistantStream.Clear();

            FlushReasoningDelta();
            if (reasoningMsg is not null)
            {
                FinalizeTerminalReasoningMessage(reasoningMsg);
                if (shouldUpdateDisplayedChatUi)
                    DisplayedStream(reasoningMsg)?.NotifyStreamingEnded();

                reasoningMsg = null;
            }
            reasoningStream.Clear();
        }

        void CompleteAssistantResponse(bool updateDisplayed, bool aborted, bool keepContinuation = false)
        {
            var stoppedByUser = runtime.ManualStopRequested;
            SetInteractionReceiptStatus(runtime, stoppedByUser ? "Stopped" : "ReplyReady");
            var wasBusy = runtime.IsBusy;
            if (wasBusy && !aborted && !stoppedByUser && !keepContinuation)
                SetUnfinishedTurn(chat, UnfinishedChatTurn.None);
            FinalizeCompletedTurnStreams(updateDisplayed, interrupted: aborted || stoppedByUser);
            AttachPendingSourcesToFinalAssistantMessage();
            ResolvePendingSteersAsDelivered(chat.Id);
            MarkAssistantIdle(runtime);
            if (updateDisplayed)
            {
                _transcriptBuilder.AppendModelLabel(turnModelId);
                _transcriptBuilder.FlushPendingFileEdits();
                ApplyDisplayedRuntimeState(runtime);
                if (runtime.IsSessionActive)
                    EnsureBackgroundShellMonitorRunning();
                RebuildWorkspacePanel();
                ScrollToEndRequested?.Invoke();
            }

            if (!wasBusy || chat.IsPaused)
                return;

            // A job run with quiet delivery announces its reply only if it turns out to be news.
            if (TryHoldJobRunAnnouncement(chat, stoppedByUser, () => AnnounceReply(aborted, stoppedByUser)))
                return;

            AnnounceReply(aborted, stoppedByUser);
        }

        void AnnounceReply(bool aborted, bool stoppedByUser)
        {
            // My Lumi chose to say nothing (NO_REPLY after a reminder, a thanks): nothing new to read or hear, though
            // what the user told it, news it answered with a reaction, may be worth remembering.
            if (chat.IsCompanion && !stoppedByUser && LatestAnswerText(chat) is null)
            {
                QueueAutonomousMemoryCheckpoint(chat);
                return;
            }

            chat.ReplyAwaitsInput = !aborted && !stoppedByUser
                && InteractiveResponseState.FindInputTitle(LatestAnswerText(chat)) is not null;
            if (!DesktopPresence.IsViewingChat(chat.Id, _dataStore.Data.Settings.PhoneNotificationAwayMinutes))
                chat.HasUnreadMessages = true;
            if (_dataStore.Data.Settings.NotificationsEnabled)
            {
                var body = string.IsNullOrWhiteSpace(chat.Title)
                    ? Loc.Notification_ResponseReady
                    : $"{chat.Title} — {Loc.Notification_ResponseReady}";
                NotificationService.ShowIfInactive(agentName, body, chat.Id);
            }
            // Whoever stopped the turn is already looking at it.
            if (!stoppedByUser)
            {
                _chatEvents.PublishAttention(new ChatAttention(
                    chat.Id,
                    ChatAttentionKind.Reply,
                    LatestAnswerText(chat) ?? ""));
            }
            QueueChatCompletionFollowUps(chat);
        }

        assistantStream = new StreamingTextAccumulator(
            4096,
            TimeSpan.FromMilliseconds(StreamingUiUpdateThrottleMs),
            FlushAssistantDelta);
        reasoningStream = new StreamingTextAccumulator(
            1024,
            TimeSpan.FromMilliseconds(StreamingUiUpdateThrottleMs),
            FlushReasoningDelta);

        void HandleSessionEvent(SessionEvent evt)
        {
            runtime.LastSessionActivityUtc = DateTimeOffset.UtcNow;
            try
            {
            switch (evt)
            {
                case SessionCanvasOpenedEvent canvasOpened:
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsAuthoritativeSession())
                            OnCanvasOpened(chat, session.SessionId, new Microsoft.Copilot.Rpc.OpenCanvasInstance
                            {
                                InstanceId = canvasOpened.Data.InstanceId,
                                CanvasId = canvasOpened.Data.CanvasId,
                                ExtensionId = canvasOpened.Data.ExtensionId,
                                ExtensionName = canvasOpened.Data.ExtensionName,
                                Title = canvasOpened.Data.Title,
                                Url = canvasOpened.Data.Url,
                                Input = canvasOpened.Data.Input
                            }, show: IsDisplayedSession());
                    });
                    break;
                case SessionCanvasClosedEvent canvasClosed:
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsAuthoritativeSession())
                            OnCanvasClosed(chat, canvasClosed.Data.InstanceId);
                    });
                    break;
                case SessionCanvasUnavailableEvent canvasUnavailable:
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsAuthoritativeSession())
                            OnCanvasClosed(chat, canvasUnavailable.Data.InstanceId);
                    });
                    break;
                case AssistantTurnStartEvent turnStart when IsRootAgentEvent(evt):
                    // Empty-batch continuations have no user.message echo to establish their epoch.
                    var startsContinuation = runtime.IsContinuationTurn
                        && sessionTurnSequence != runtime.LifecycleTurnSequence;
                    if (runtime.IsContinuationTurn)
                        sessionTurnSequence = runtime.LifecycleTurnSequence;
                    Volatile.Write(ref runtime.AssistantTurnStarted, true);
                    var isTopLevelTurnStart = assistantTurnBoundaries.Begin(
                        turnStart.Data.TurnId,
                        activeSubagentDepth: 0);
                    var startedTurnSequence = sessionTurnSequence;
                    Dispatcher.UIThread.Post(() =>
                    {
                        // A turn Copilot starts by itself once the stopped turn has gone idle (to report a
                        // command it kept running, say) is a new one, not the turn the user stopped.
                        if (runtime.ManualStopRequested && runtime.StoppedTurnIdle && !runtime.IsStopping)
                            ClearManualStopRequested(chat.Id);

                        // Capture the model once per top-level user turn. Subsequent agentic turns within
                        // that turn must NOT overwrite this — if the user
                        // changed the model picker while a turn is streaming, the in-flight session still
                        // uses the ORIGINAL model, and the label must reflect that, not the new selection.
                        // A resumed continuation is a turn of its own, which may run on a model picked while
                        // it was interrupted ("Switch now").
                        if (startsContinuation)
                            turnModelId = null;
                        turnModelId = CaptureTurnModelId(turnModelId, AccountModel(ResolveSelectedModelForChat(chat)));
                        MarkRuntimeActive(runtime, Loc.Status_Thinking);
                        if (IsAuthoritativeSession() && isTopLevelTurnStart)
                        {
                            if (runtime.LifecycleTurnSequence == startedTurnSequence)
                                SetUnfinishedTurn(chat, runtime.IsComposerAutopilot
                                    ? UnfinishedChatTurn.Autopilot : UnfinishedChatTurn.Interactive);
                            MarkChatCopilotUsagePending(chat, session.SessionId, runtime);
                            PublishTerminalChatLifecycleEventOnce(
                                chat,
                                ChatLifecycleEventTypes.TurnStart);
                        }
                        if (IsDisplayedSession())
                        {
                            ApplyDisplayedRuntimeState(runtime);
                            // The turn has the user's messages: in My Lumi their ticks turn to seen.
                            _transcriptBuilder.MarkCompanionSeen();
                        }
                        if (runtime.SendQueuedNowWhenTurnStarts)
                        {
                            // "Send now" was clicked while session/MCP setup was still in progress.
                            // Setup is complete and a real SDK turn now exists, so interrupt it without
                            // recreating the session and let the normal queued-send drain run.
                            _ = SendQueuedNowAfterTurnStartAsync(chat.Id);
                        }
                        else
                        {
                            // A message typed in the gap between turns had no live turn to steer into.
                            // This turn is steerable, so deliver it now rather than making the user wait.
                            _ = FlushQueuedBusySendsAsSteerAsync(chat.Id);
                        }
                    });
                    break;

                case AssistantMessageDeltaEvent delta:
                    var activeSubagentToolCallIdForAssistantDelta =
                        GetSubagentOutputToolCallId(delta);
                    if (!string.IsNullOrWhiteSpace(activeSubagentToolCallIdForAssistantDelta))
                    {
                        GetOrCreateSubagentStream(
                            subagentAssistantStreams,
                            activeSubagentToolCallIdForAssistantDelta,
                            2048,
                            FlushSubagentAssistantDelta)
                            .Append(delta.Data.DeltaContent);
                        break;
                    }
                    if (!IsRootAgentEvent(delta))
                        break;
                    assistantStream.Append(delta.Data.DeltaContent);
                    break;

                case AssistantMessageEvent msg:
                    var activeSubagentToolCallIdForAssistantMessage =
                        GetSubagentOutputToolCallId(msg);
                    if (!string.IsNullOrWhiteSpace(activeSubagentToolCallIdForAssistantMessage))
                    {
                        var subagentAssistantStream = GetSubagentStream(
                            subagentAssistantStreams,
                            activeSubagentToolCallIdForAssistantMessage);
                        subagentAssistantStream?.CancelPending();
                        var capturedTranscript = ResolveFinalAssistantContent(
                            msg.Data.Content,
                            subagentAssistantStream?.SnapshotOrNull(),
                            existingStreamingContent: null) ?? string.Empty;
                        var capturedReasoning = msg.Data.ReasoningText;
                        var capturedToolCallId = activeSubagentToolCallIdForAssistantMessage;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!IsDisplayedSession())
                                return;

                            _transcriptBuilder.UpdateSubagentTranscriptText(capturedToolCallId, capturedTranscript);
                            if (!string.IsNullOrWhiteSpace(capturedReasoning))
                                _transcriptBuilder.UpdateSubagentReasoningText(capturedToolCallId, capturedReasoning);
                        });
                        // The reasoning that led to this message is committed first so the run
                        // transcript reads in the order the agent produced it.
                        if (!string.IsNullOrWhiteSpace(capturedReasoning))
                        {
                            UpdateSubagentCardContent(
                                activeSubagentToolCallIdForAssistantMessage,
                                updateReasoning: true,
                                reasoning: string.Empty,
                                appendEntryKind: SubagentRunEntryKind.Reasoning,
                                appendEntryText: capturedReasoning);
                        }

                        // Finalized text moves from the live streaming field into the ordered run log.
                        UpdateSubagentCardContent(
                            activeSubagentToolCallIdForAssistantMessage,
                            updateTranscript: true,
                            transcript: string.Empty,
                            appendEntryKind: SubagentRunEntryKind.Assistant,
                            appendEntryText: capturedTranscript);
                        subagentAssistantStream?.Clear();
                        break;
                    }
                    if (!IsRootAgentEvent(msg))
                        break;
                    // Fusion emits transient phase answers before committing one authoritative message.
                    // Empty legacy envelopes also wait for the substantive event or turn-end fallback.
                    if (ShouldDeferAssistantMessageEvent(msg.Data.Content, msg.Data.Phase, msg.Ephemeral))
                        break;
                    var capturedFinalContent = msg.Data.Content;
                    var capturedPhase = msg.Data.Phase;
                    var capturedRequestedTools = msg.Data.ToolRequests is { Length: > 0 };
                    var capturedApiCallId = msg.Data.ApiCallId;
                    var reportedModel = msg.Data.Model;
                    var capturedIsProgress = AssistantProgress.IsProgress(capturedPhase, capturedRequestedTools);
                    // A reply split around reasoning carries its tool requests on the last piece, which may
                    // have no text of its own; the earlier pieces it continues were progress too.
                    if (capturedRequestedTools)
                    {
                        Dispatcher.UIThread.Post(() => RefreshDemotedAssistantPieces(
                            chat,
                            AssistantProgress.DemoteEarlierPiecesOfCall(
                                chat.Messages, capturedPhase, capturedRequestedTools, capturedApiCallId)));
                    }
                    assistantStream.CancelPending();
                    Dispatcher.UIThread.Post(() =>
                    {
                        // Flush any buffered deltas that CancelPending() may have
                        // prevented from reaching the UI. Without this, a fast
                        // completion can cancel the throttled flush before it ever
                        // creates the streaming message, causing the entire response
                        // to appear at once instead of streaming.
                        turnModelId = ResolveReportedReplyModel(turnModelId ?? streamingMsg?.Model, reportedModel);
                        FlushAssistantDelta();

                        var finalContent = ResolveFinalAssistantContent(
                            capturedFinalContent,
                            assistantStream?.SnapshotOrNull(),
                            streamingMsg?.Content);
                        if (string.IsNullOrWhiteSpace(finalContent))
                        {
                            if (IsDisplayedSession() && DisplayedStream(streamingMsg) is { } streamingVm)
                                Messages.Remove(streamingVm);
                        }
                        else if (streamingMsg is null)
                        {
                            var completedMessage = new ChatMessage
                            {
                                Role = "assistant",
                                Author = agentName,
                                Content = finalContent,
                                IsStreaming = false,
                                IsProgress = capturedIsProgress,
                                ApiCallId = capturedApiCallId,
                                Model = turnModelId
                            };
                            if (pendingFetchedSkillRefs.Count > 0)
                            {
                                completedMessage.ActiveSkills.AddRange(pendingFetchedSkillRefs);
                                pendingFetchedSkillRefs.Clear();
                            }
                            chat.Messages.Add(completedMessage);
                            if (IsDisplayedSession())
                            {
                                Messages.Add(new ChatMessageViewModel(completedMessage));
                                StatusText = runtime.StatusText;
                                ScrollToEndRequested?.Invoke();
                            }
                        }
                        else
                        {
                            streamingMsg.Content = finalContent;
                            streamingMsg.IsProgress = capturedIsProgress;
                            streamingMsg.ApiCallId = capturedApiCallId;
                            streamingMsg.Model = turnModelId;
                            if (pendingFetchedSkillRefs.Count > 0)
                            {
                                streamingMsg.ActiveSkills.AddRange(pendingFetchedSkillRefs);
                                pendingFetchedSkillRefs.Clear();
                            }
                            FinalizeTerminalAssistantMessage(chat, streamingMsg);
                            if (IsDisplayedSession())
                                DisplayedStream(streamingMsg)?.NotifyStreamingEnded();
                        }

                        _inProgressMessages.Remove(chat.Id);
                        streamingMsg = null;
                        assistantStream?.Clear();
                    });
                    break;

                case AssistantReasoningDeltaEvent rd:
                    var activeSubagentToolCallIdForReasoningDelta = GetSubagentOutputToolCallId(rd);
                    if (!string.IsNullOrWhiteSpace(activeSubagentToolCallIdForReasoningDelta))
                    {
                        GetOrCreateSubagentStream(
                            subagentReasoningStreams,
                            activeSubagentToolCallIdForReasoningDelta,
                            1024,
                            FlushSubagentReasoningDelta)
                            .Append(rd.Data.DeltaContent);
                        break;
                    }

                    if (!IsRootAgentEvent(rd))
                        break;
                    reasoningStream.Append(rd.Data.DeltaContent);
                    break;

                case AssistantReasoningEvent r:
                    var activeSubagentToolCallIdForReasoning = GetSubagentOutputToolCallId(r);
                    if (!string.IsNullOrWhiteSpace(activeSubagentToolCallIdForReasoning))
                    {
                        var subagentReasoningStream = GetSubagentStream(
                            subagentReasoningStreams,
                            activeSubagentToolCallIdForReasoning);
                        subagentReasoningStream?.CancelPending();
                        var capturedReasoningContent = r.Data.Content;
                        var capturedReasoningToolCallId = activeSubagentToolCallIdForReasoning;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!IsDisplayedSession())
                                return;

                            _transcriptBuilder.UpdateSubagentReasoningText(capturedReasoningToolCallId, capturedReasoningContent);
                        });
                        UpdateSubagentCardContent(
                            activeSubagentToolCallIdForReasoning,
                            updateReasoning: true,
                            reasoning: string.Empty,
                            appendEntryKind: SubagentRunEntryKind.Reasoning,
                            appendEntryText: r.Data.Content);
                        subagentReasoningStream?.Clear();
                        break;
                    }

                    if (!IsRootAgentEvent(r))
                        break;
                    reasoningStream.CancelPending();
                    Dispatcher.UIThread.Post(() =>
                    {
                        FlushReasoningDelta();

                        var finalReasoning = r.Data.Content;
                        if (!string.IsNullOrWhiteSpace(finalReasoning) && reasoningMsg is null)
                        {
                            var completedReasoning = new ChatMessage
                            {
                                Role = "reasoning",
                                Author = Loc.Author_Thinking,
                                Content = finalReasoning,
                                IsStreaming = false
                            };
                            chat.Messages.Add(completedReasoning);
                            if (IsDisplayedSession())
                            {
                                Messages.Add(new ChatMessageViewModel(completedReasoning));
                                StatusText = runtime.StatusText;
                                ScrollToEndRequested?.Invoke();
                            }
                        }
                        else if (reasoningMsg is not null)
                        {
                            reasoningMsg.Content = finalReasoning;
                            reasoningMsg.IsStreaming = false;
                            if (IsDisplayedSession())
                            {
                                DisplayedStream(reasoningMsg)?.NotifyStreamingEnded();
                            }
                        }
                        reasoningMsg = null;
                        reasoningStream.Clear();
                    });
                    break;

                case ToolExecutionStartEvent toolStart:
                    if (toolStart.Data.McpServerName is { Length: > 0 } appServerName)
                        appServersByToolCallId[toolStart.Data.ToolCallId] = appServerName;
                    if (GetNativeMcpServerName(toolStart.Data) is { } nativeMcpServerName)
                        nativeMcpServersByToolCallId[toolStart.Data.ToolCallId] = nativeMcpServerName;
                    if (IsRootAgentEvent(toolStart))
                        AdjustPendingToolCount(chat.Id, 1);
                    if (IsRootAgentEvent(toolStart) && toolStart.Data.ToolName == "sql")
                        runningRootSqlToolCallId = lastRootSqlToolCallId = toolStart.Data.ToolCallId;
                    var endsStreamingToolCall = streamingToolCalls.Remove(toolStart.Data.ToolCallId);
                    // Stamp the start on the event thread, before the UI dispatch: queuing latency
                    // (which can be large while the UI thread is busy rendering a stream) must not
                    // be counted as command time.
                    var toolStartedAt = DateTimeOffset.UtcNow;
                    var parentToolCallId = GetSubagentOutputToolCallId(toolStart);
                    Dispatcher.UIThread.Post(() =>
                    {
                    var startToolCallId = toolStart.Data.ToolCallId;
                    if (endsStreamingToolCall && IsDisplayedSession())
                        _transcriptBuilder.EndToolDraft(startToolCallId);
                    toolParentById[startToolCallId] = parentToolCallId;
                    if (ToolDisplayHelper.IsShellCommandTool(toolStart.Data.ToolName))
                    {
                        terminalRootByToolCallId[startToolCallId] = startToolCallId;
                    }
                    else if (ToolDisplayHelper.IsTerminalStreamingTool(toolStart.Data.ToolName)
                             && !string.IsNullOrWhiteSpace(parentToolCallId))
                    {
                        terminalRootByToolCallId[startToolCallId] = ToolDisplayHelper.ResolveRootTerminalToolCallId(
                            parentToolCallId!, toolParentById, terminalRootByToolCallId);
                    }

                    var toolArguments = toolStart.Data.Arguments?.ToString();
                    var displaySkillName = toolStart.Data.ToolName == "skill"
                        && ToolDisplayHelper.ExtractJsonField(toolArguments, "skill") is { Length: > 0 } runtimeSkillName
                            ? FindSkillReferenceByName(runtimeSkillName, capabilities)?.Name
                            : null;
                    var displayName = ToolDisplayHelper.FormatToolStatusName(
                        toolStart.Data.ToolName, toolArguments, displaySkillName,
                        ToolDisplayHelper.GetToolTitle(toolStart.Data.ToolTitle, toolStart.Data.McpToolName));
                    if (IsRootAgentEvent(toolStart))
                        MarkRuntimeActive(runtime, ToolDisplayHelper.FormatProgressLabel(displayName), isStreaming: runtime.IsStreaming);
                    else
                        MarkSessionBackgroundActive(runtime);
                    var toolMsg = chat.Messages.LastOrDefault(m => m.ToolCallId == startToolCallId);
                    var toolStatus = ResolveToolStartStatus(
                        toolStart.Data.ToolName,
                        completedToolStatusesByCallId.GetValueOrDefault(startToolCallId));
                    var completedToolOutput = toolStatus == "Failed"
                        && completedToolOutputsByCallId.TryGetValue(startToolCallId, out var cachedCompletedToolOutput)
                            ? cachedCompletedToolOutput
                            : null;
                    var shouldSaveCachedFailureOutput = toolStatus == "Failed" && !string.IsNullOrWhiteSpace(completedToolOutput);
                    if (toolMsg is null)
                    {
                        toolMsg = new ChatMessage
                        {
                            Role = "tool",
                            ToolCallId = startToolCallId,
                            ParentToolCallId = parentToolCallId,
                            ToolName = toolStart.Data.ToolName,
                            ToolSkillName = displaySkillName,
                            ToolStatus = toolStatus,
                            ToolOutput = completedToolOutput,
                            Content = toolArguments ?? "",
                            Author = displayName
                        };
                        chat.Messages.Add(toolMsg);
                    }
                    else
                    {
                        toolMsg.ParentToolCallId = parentToolCallId;
                        toolMsg.ToolName = toolStart.Data.ToolName;
                        toolMsg.ToolSkillName = displaySkillName ?? toolMsg.ToolSkillName;
                        toolMsg.ToolStatus = toolStatus;
                        if (toolStatus == "Failed")
                            toolMsg.ToolOutput = completedToolOutput;

                        toolMsg.Content = toolArguments ?? "";
                        toolMsg.Author = displayName;
                    }

                    if (toolStatus == "InProgress")
                        toolMsg.MarkToolStarted(toolStartedAt);

                    if (shouldSaveCachedFailureOutput)
                        QueueSaveChat(chat, saveIndex: false);

                    if (IsDisplayedSession())
                    {
                        var vm = Messages.LastOrDefault(m => m.Message.ToolCallId == startToolCallId);
                        if (vm is null)
                        {
                            Messages.Add(new ChatMessageViewModel(toolMsg));
                            ScrollToEndRequested?.Invoke();
                        }
                        else
                        {
                            vm.NotifyContentChanged();
                            vm.NotifyToolStatusChanged();
                        }

                        ApplyDisplayedRuntimeState(runtime);
                    }
                    });
                    break;

                case ToolShellOutputEvent shellOutput:
                    // Live output arrives in chunks; the row shows it as it grows, or its latest part once long.
                    var shellToolCallId = shellOutput.Data.ToolCallId;
                    if (!shellOutputSequencesByCallId.TryGetValue(shellToolCallId, out var sequencesByStream))
                        shellOutputSequencesByCallId[shellToolCallId] =
                            sequencesByStream = new Dictionary<ToolShellOutputStream, long>();
                    var stream = shellOutput.Data.Stream ?? ToolShellOutputStream.Stdout;
                    if (sequencesByStream.TryGetValue(stream, out var lastSequence)
                        && shellOutput.Data.Sequence <= lastSequence)
                        break;
                    sequencesByStream[stream] = shellOutput.Data.Sequence;
                    if (!shellOutputByToolCallId.TryGetValue(shellToolCallId, out var shellText))
                        shellOutputByToolCallId[shellToolCallId] = shellText = new LiveShellOutput();
                    var shellSnapshot = shellText.Append(shellOutput.Data.Text);
                    var shellSnapshotIsTail = shellText.IsTail;
                    Dispatcher.UIThread.Post(() => ApplyLiveTerminalOutput(shellToolCallId, shellSnapshot, shellSnapshotIsTail));
                    break;

                case SessionTodosChangedEvent when IsRootAgentEvent(evt):
                    // The agent's plan changed: read it back and show it on the query that changed it.
                    if ((runningRootSqlToolCallId ?? lastRootSqlToolCallId) is { } planToolCallId)
                        _ = ReadSqlPlanAsync(planToolCallId, Interlocked.Increment(ref sqlPlanReadSequence));
                    break;

                case AssistantToolCallDeltaEvent toolCallDelta when IsRootAgentEvent(evt):
                    TrackStreamingToolCall(toolCallDelta.Data);
                    break;

                case ToolExecutionProgressEvent progress:
                    Dispatcher.UIThread.Post(() =>
                    {
                    if (!IsDisplayedSession())
                        return;

                    var progressToolCallId = progress.Data.ToolCallId;
                    var progressToolName = chat.Messages.LastOrDefault(m => m.ToolCallId == progressToolCallId)?.ToolName;
                    if (!ToolDisplayHelper.IsTerminalStreamingTool(progressToolName)
                        && !terminalRootByToolCallId.ContainsKey(progressToolCallId))
                    {
                        // Any other tool's progress (an MCP server's status, say) is its row's live detail.
                        _transcriptBuilder.UpdateToolProgress(progressToolCallId, progress.Data.ProgressMessage);
                        return;
                    }

                    var rootToolCallId = ToolDisplayHelper.ResolveRootTerminalToolCallId(progressToolCallId, toolParentById, terminalRootByToolCallId);
                    var output = ToolDisplayHelper.CleanTerminalOutput(progress.Data.ProgressMessage);
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        ApplyTerminalOutputAndNotify(
                            chat,
                            rootToolCallId,
                            output,
                            replaceExistingOutput: false);
                        _transcriptBuilder.UpdateTerminalOutput(rootToolCallId, output, false);
                    }
                    });
                    break;

                case ToolExecutionCompleteEvent toolEnd:
                    appServersByToolCallId.Remove(toolEnd.Data.ToolCallId, out var completedAppServer);
                    if (toolEnd.Data.ToolCallId == runningRootSqlToolCallId)
                        runningRootSqlToolCallId = null;
                    shellOutputByToolCallId.Remove(toolEnd.Data.ToolCallId, out var finishedShell);
                    shellOutputSequencesByCallId.Remove(toolEnd.Data.ToolCallId);
                    _ = RestartNativeMcpServerAfterSessionLossAsync(
                        toolEnd.Data,
                        nativeMcpServersByToolCallId,
                        nativeMcpRestartTimes,
                        serverName => session.Rpc.Mcp.RestartServerAsync(serverName, null));
                    var shouldReconcileAfterTool = IsRootAgentEvent(toolEnd)
                        && AdjustPendingToolCount(chat.Id, -1);
                    if (shouldReconcileAfterTool)
                        SchedulePostToolReconciliation(chat.Id);
                    // Captured on the event thread for the same reason as the start stamp.
                    var toolCompletedAt = DateTimeOffset.UtcNow;
                    var completedToolStatus = toolEnd.Data.Success == true ? "Completed" : "Failed";
                    completedToolStatusesByCallId[toolEnd.Data.ToolCallId] = completedToolStatus;
                    var completedToolOutput = toolEnd.Data.Success == true
                        ? null
                        : ToolDisplayHelper.ExtractFailedToolOutput(toolEnd.Data.Error, toolEnd.Data.Result);
                    var completedParentToolCallId = GetSubagentOutputToolCallId(toolEnd);
                    if (!string.IsNullOrWhiteSpace(completedToolOutput))
                        completedToolOutputsByCallId[toolEnd.Data.ToolCallId] = completedToolOutput;
                    else
                        completedToolOutputsByCallId.Remove(toolEnd.Data.ToolCallId);
                    Dispatcher.UIThread.Post(() =>
                    {
                    toolParentById[toolEnd.Data.ToolCallId] = completedParentToolCallId;

                    var success = toolEnd.Data.Success == true;
                    var toolMsg = chat.Messages.LastOrDefault(m => m.ToolCallId == toolEnd.Data.ToolCallId);
                    if (toolMsg is not null)
                    {
                        RecordMcpApp(chat, session, toolMsg, toolEnd.Data, completedAppServer, IsDisplayedSession());
                        if (!success)
                            toolMsg.ToolOutput = completedToolOutput;
                        // Before the status changes, so the step shows its images as it completes.
                        else if (RecordGeneratedImages(toolMsg, toolEnd.Data.Result?.Content + "\n" + toolEnd.Data.Result?.DetailedContent))
                            QueueSaveChat(chat, saveIndex: false);

                        if (ShouldApplyToolExecutionCompletionStatus(toolMsg.ToolName, success))
                        {
                            // Sub-agent tools deliberately stay InProgress here (the wrapper only
                            // spawned the agent) — their duration is frozen by subagent.completed.
                            toolMsg.MarkToolFinished(toolCompletedAt);
                            toolMsg.ToolStatus = completedToolStatus;
                            if (IsDisplayedSession())
                            {
                                var vm = Messages.LastOrDefault(m => m.Message.ToolCallId == toolEnd.Data.ToolCallId);
                                vm?.NotifyToolStatusChanged();
                                vm?.NotifyToolDetailsChanged();
                            }
                        }

                        var toolName = toolMsg.ToolName;
                        if (!success)
                        {
                            if (!string.IsNullOrWhiteSpace(completedToolOutput))
                            {
                                QueueSaveChat(chat, saveIndex: false);
                            }
                        }

                        if (success)
                        {
                            // Keep the git pill's change count live as the agent
                            // edits files, independent of the IsBusy turn lifecycle. This
                            // tool-completion signal is reliable; SessionWorkspaceFileChangedEvent
                            // is not always emitted. The shell tool is included because the agent
                            // frequently mutates the repo (git, builds, file moves) through it.
                            if (IsDisplayedSession()
                                && (ToolDisplayHelper.IsFileCreationTool(toolName) || ToolDisplayHelper.IsShellCommandTool(toolName)))
                            {
                                QueueLiveGitRefresh();
                            }

                            // fetch_skill tracking is handled by TranscriptBuilder.ProcessToolMessage()

                            if (ToolDisplayHelper.IsWebFetchTool(toolName)
                                && ToolDisplayHelper.ExtractFetchSource(toolMsg.Content) is { } fetchedSource)
                            {
                                AddPendingSource(pendingFetchedSources, fetchedSource);
                            }

                            if (IsDisplayedSession()
                                && (ToolDisplayHelper.IsFileCreationTool(toolName) || ToolDisplayHelper.IsShellCommandTool(toolName))
                                && toolEnd.Data.Result?.Contents is { Length: > 0 } contents)
                            {
                                foreach (var item in contents)
                                {
                                    if (item is ToolExecutionCompleteContentResourceLink rl
                                        && !string.IsNullOrEmpty(rl.Uri))
                                    {
                                        var fp = ToolDisplayHelper.UriToLocalPath(rl.Uri);
                                        _transcriptBuilder.AddDetectedFileChip(fp);
                                    }
                                }
                            }
                        }

                        if (success && ToolDisplayHelper.IsTerminalStreamingTool(toolName) && IsDisplayedSession())
                        {
                            var rootToolCallId = ToolDisplayHelper.ResolveRootTerminalToolCallId(
                                toolEnd.Data.ToolCallId, toolParentById, terminalRootByToolCallId);
                            var output = ToolDisplayHelper.ExtractTerminalOutput(toolEnd.Data.Result, finishedShell?.Snapshot());
                            if (!string.IsNullOrWhiteSpace(output))
                            {
                                ToolDisplayHelper.ApplyTerminalOutput(chat, rootToolCallId, output, replaceExistingOutput: true);
                                _transcriptBuilder.UpdateTerminalOutput(rootToolCallId, output, true);
                                QueueSaveChat(chat, saveIndex: false);
                            }

                            // An async shell's tool call returns in a fraction of a second while the OS
                            // process keeps running. Keep the card honestly "Running in background"
                            // (instead of flipping to "Completed") and let the Tasks-API monitor track it.
                            if (ToolDisplayHelper.IsShellCommandTool(toolName) && LooksLikeBackgroundShellArgs(toolMsg.Content))
                                TrackBackgroundShell(rootToolCallId);
                        }
                    }
                    });
                    break;


                case ExternalToolRequestedEvent externalToolRequest:
                    // Client-side external tools have their own request/completion lifecycle
                    // and may not emit tool.execution_start/tool.execution_complete events.
                    externalToolCallIdByRequestId[externalToolRequest.Data.RequestId] = externalToolRequest.Data.ToolCallId;
                    if (IsRootAgentEvent(externalToolRequest))
                        AdjustPendingToolCount(chat.Id, 1);
                    var externalToolStartedAt = DateTimeOffset.UtcNow;
                    // Linked like any other call, so the sub-agent's end can settle it when no completion comes.
                    var externalParentToolCallId = GetSubagentOutputToolCallId(externalToolRequest);
                    Dispatcher.UIThread.Post(() =>
                    {
                    var arguments = externalToolRequest.Data.Arguments?.ToString();
                    var displayName = ToolDisplayHelper.FormatToolStatusName(externalToolRequest.Data.ToolName, arguments);
                    if (IsRootAgentEvent(externalToolRequest))
                        MarkRuntimeActive(runtime, ToolDisplayHelper.FormatProgressLabel(displayName), isStreaming: runtime.IsStreaming);
                    else
                        MarkSessionBackgroundActive(runtime);

                    var toolMsg = chat.Messages.LastOrDefault(m => m.ToolCallId == externalToolRequest.Data.ToolCallId);
                    var toolStatus = completedToolStatusesByCallId.GetValueOrDefault(externalToolRequest.Data.ToolCallId) ?? "InProgress";
                    var completedToolOutput = toolStatus == "Failed"
                        && completedToolOutputsByCallId.TryGetValue(externalToolRequest.Data.ToolCallId, out var cachedCompletedToolOutput)
                            ? cachedCompletedToolOutput
                            : null;
                    var shouldSaveCachedFailureOutput = toolStatus == "Failed" && !string.IsNullOrWhiteSpace(completedToolOutput);
                    if (toolMsg is null)
                    {
                        toolMsg = new ChatMessage
                        {
                            Role = "tool",
                            ToolCallId = externalToolRequest.Data.ToolCallId,
                            ParentToolCallId = externalParentToolCallId,
                            ToolName = externalToolRequest.Data.ToolName,
                            ToolStatus = toolStatus,
                            ToolOutput = completedToolOutput,
                            Content = arguments ?? "",
                            Author = displayName
                        };
                        chat.Messages.Add(toolMsg);
                    }
                    else
                    {
                        toolMsg.ParentToolCallId ??= externalParentToolCallId;
                        toolMsg.ToolName = externalToolRequest.Data.ToolName;
                        toolMsg.ToolStatus = toolStatus;
                        if (toolStatus == "Failed")
                            toolMsg.ToolOutput = completedToolOutput;

                        toolMsg.Content = arguments ?? "";
                        toolMsg.Author = displayName;
                    }

                    if (toolStatus == "InProgress")
                        toolMsg.MarkToolStarted(externalToolStartedAt);

                    if (shouldSaveCachedFailureOutput)
                        QueueSaveChat(chat, saveIndex: false);

                    if (IsDisplayedSession())
                    {
                        var vm = Messages.LastOrDefault(m => m.Message.ToolCallId == externalToolRequest.Data.ToolCallId);
                        if (vm is null)
                        {
                            Messages.Add(new ChatMessageViewModel(toolMsg));
                            ScrollToEndRequested?.Invoke();
                        }
                        else
                        {
                            vm.NotifyContentChanged();
                            vm.NotifyToolStatusChanged();
                        }

                        ApplyDisplayedRuntimeState(runtime);
                    }
                    });
                    break;

                case ExternalToolCompletedEvent externalToolComplete:
                    var shouldReconcileAfterExternalTool = IsRootAgentEvent(externalToolComplete)
                        && AdjustPendingToolCount(chat.Id, -1);
                    if (shouldReconcileAfterExternalTool)
                        SchedulePostToolReconciliation(chat.Id);
                    var externalToolCompletedAt = DateTimeOffset.UtcNow;
                    if (externalToolCallIdByRequestId.TryGetValue(externalToolComplete.Data.RequestId, out var completedExternalToolCallId))
                        completedToolStatusesByCallId[completedExternalToolCallId] = "Completed";
                    Dispatcher.UIThread.Post(() =>
                    {
                    if (!externalToolCallIdByRequestId.TryGetValue(externalToolComplete.Data.RequestId, out var externalToolCallId))
                        return;

                    externalToolCallIdByRequestId.Remove(externalToolComplete.Data.RequestId);

                    foreach (var msg in chat.Messages.Where(m => m.ToolCallId == externalToolCallId))
                    {
                        msg.MarkToolFinished(externalToolCompletedAt);
                        msg.ToolStatus = "Completed";
                    }

                    if (IsDisplayedSession())
                    {
                        foreach (var vm in Messages.Where(m => m.Message.ToolCallId == externalToolCallId))
                            vm.NotifyToolStatusChanged();
                    }
                    });
                    break;

                case UserMessageEvent userMessage when IsRootAgentEvent(evt):
                    sessionTurnSequence = runtime.LifecycleTurnSequence;
                    // The SDK echoes a user message when the agent actually CONSUMES it at a step boundary.
                    // For an immediate-mode steer this is the authoritative "the agent has now seen your
                    // message" signal, so flip the pending steer badge from "Steering…" to "Steered into
                    // response" only now — never merely when SendAsync accepted the inject into the queue.
                    // Autopilot continuations are the SDK's own internal messages, not user steers, so they
                    // must not consume a pending steer.
                    if (userMessage.Data?.IsAutopilotContinuation != true)
                        Dispatcher.UIThread.Post(() =>
                        {
                            // The turn-start user message echoes here too. Skip exactly that first echo so it
                            // can't be mistaken for a steer being consumed; every UserMessageEvent after it in
                            // the turn is a genuine mid-turn steer.
                            if (runtime.ExpectTurnStartUserEcho)
                            {
                                runtime.ExpectTurnStartUserEcho = false;
                                turnModelId = ResetTurnModelIdForTurnStartEcho(
                                    isTurnStartEcho: true,
                                    turnModelId);
                                return;
                            }

                            ConfirmOldestPendingSteer(chat.Id);
                        });
                    break;

                case CommandQueuedEvent commandQueued:
                    Dispatcher.UIThread.Post(() =>
                    {
                    MarkRuntimeActive(runtime, Loc.Get(nameof(Loc.Status_CommandQueued), commandQueued.Data.Command), isStreaming: runtime.IsStreaming);
                    if (IsDisplayedSession())
                        ApplyDisplayedRuntimeState(runtime);
                    });
                    break;

                case AssistantTurnEndEvent turnEnd when IsRootAgentEvent(evt):
                    // A step that ends without starting a call it was writing will not start it.
                    ClearStreamingToolCalls();
                    // The stop intent is NOT cleared here. An aborted turn still ends, and clearing it
                    // at turn end made the AbortEvent handler below classify the user's own stop as a
                    // broken session. PreparePendingTurnTracking resets it when the next turn starts.
                    // Snapshot this before any cancellation work can interleave with a terminal
                    // sub-agent callback. The question is whether an agent was active when THIS
                    // turn-end arrived, not what the depth happens to be when the UI callback runs.
                    var activeSubagentDepthAtTurnEnd =
                        Volatile.Read(ref runtime.ActiveSubagentExecutionDepth);
                    var isTopLevelTurnEnd = assistantTurnBoundaries.End(turnEnd.Data.TurnId);
                    var shouldReconcileSubagentTools =
                        ShouldReconcileSubagentToolsOnTurnEnd(activeSubagentDepthAtTurnEnd);
                    var endedTurnSequence = sessionTurnSequence;
                    assistantStream.CancelPending();
                    reasoningStream.CancelPending();
                    if (shouldReconcileSubagentTools)
                        ResetSubagentOutputState();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (runtime.LifecycleTurnSequence != endedTurnSequence)
                            return;

                        var shouldUpdateDisplayedChatUi = IsDisplayedSession();
                        // A sub-agent's own nested turns raise this event too (the guard above exists
                        // for exactly that reason), and settling them here would mark a running agent
                        // Completed and irreversibly freeze its duration at its first inner turn.
                        // session.idle carries the safety net for a lost terminal event instead.
                        if (IsAuthoritativeSession() && shouldReconcileSubagentTools)
                            ReconcileInProgressSubagentTools(chat, "Completed");
                        FinalizeCompletedTurnStreams(shouldUpdateDisplayedChatUi, interrupted: runtime.ManualStopRequested);
                        if (IsAuthoritativeSession() && isTopLevelTurnEnd && !runtime.IsComposerAutopilot)
                        {
                            PublishTerminalChatLifecycleEventOnce(
                                chat,
                                ChatLifecycleEventTypes.TurnEnd);
                        }
                        DropCompletedTurnState(chat.Id, dropCancellation: false);
                        // Fallback: if any steered message never got an explicit consume echo, the turn
                        // ending means it's as delivered as it will ever be — resolve it so it can't stick
                        // on "Steering…" forever.
                        ResolvePendingSteersAsDelivered(chat.Id);
                        MarkRuntimeWaitingForSessionIdle(runtime);
                        if (runtime.IsBusy && !runtime.IsComposerAutopilot)
                            SchedulePostToolReconciliation(chat.Id, treatCompletedTurnAsIdle: true);
                        if (shouldUpdateDisplayedChatUi)
                        {
                            if (!runtime.IsBusy)
                            {
                                _transcriptBuilder.HideTypingIndicator();
                                _transcriptBuilder.CloseCurrentToolGroup();
                                _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
                            }

                            ApplyDisplayedRuntimeState(runtime);
                        }
                        QueueSaveChat(chat, saveIndex: true, touchIndex: true);
                    });
                    break;

                case AssistantIdleEvent assistantIdle when IsRootAgentEvent(evt):
                    ClearStreamingToolCalls();
                    var assistantIdleTurnSequence = sessionTurnSequence;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsAuthoritativeSession()
                            || runtime.LifecycleTurnSequence != assistantIdleTurnSequence
                            || (assistantIdle.Data.Aborted == true && !WasManualStopRequested(chat.Id)))
                        {
                            return;
                        }

                        if (runtime.IsComposerAutopilot && !runtime.ManualStopRequested)
                            return;

                        CompleteAssistantResponse(IsDisplayedSession(), aborted: assistantIdle.Data.Aborted == true);
                        QueueSaveChat(chat, saveIndex: false);
                        ScheduleQueuedBusySendDrain(chat.Id);

                        // The reply is done: a long session's older exchanges move to the history, as
                        // on reopening, even while work it started goes on in the background.
                        if (CurrentChat?.Id == chat.Id)
                            _ = RollTailIntoHistoryAsync(chat);
                    });
                    break;

                case SessionAutopilotStoppedEvent autopilotStopped when IsRootAgentEvent(evt):
                    var autopilotTurnSequence = sessionTurnSequence;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsAuthoritativeSession() || runtime.LifecycleTurnSequence != autopilotTurnSequence
                            || !runtime.IsComposerAutopilot || runtime.ManualStopRequested)
                            return;

                        var synthesizedAnswer = false;
                        if (autopilotStopped.Data.Reason == "task_complete"
                            && autopilotCompletion is { } completion && completion.Sequence == autopilotTurnSequence)
                        {
                            // Copilot can finish with only task_complete, without an assistant message.
                            // Keep that answer in the transcript instead of losing it with the status pill.
                            var lastReplyOrRequest = chat.Messages.FindLast(message => message.Role is "assistant" or "user");
                            var lastAnswer = streamingMsg?.Content
                                ?? (lastReplyOrRequest is { Role: "assistant" } ? lastReplyOrRequest.Content : null);
                            if (!string.Equals(lastAnswer?.Trim(), completion.Summary, StringComparison.Ordinal))
                            {
                                FinalizeCompletedTurnStreams(IsDisplayedSession(), interrupted: false);
                                var answer = new ChatMessage
                                {
                                    Role = "assistant",
                                    Author = agentName,
                                    Content = completion.Summary,
                                    Model = turnModelId ?? runtime.ActiveModelId
                                };
                                chat.Messages.Add(answer);
                                if (IsDisplayedSession())
                                    Messages.Add(new ChatMessageViewModel(answer));
                                synthesizedAnswer = true;
                            }
                            autopilotCompletion = null;
                        }

                        runtime.IsComposerAutopilot = false;
                        CompleteAssistantResponse(IsDisplayedSession(), aborted: false,
                            keepContinuation: autopilotStopped.Data.Reason != "task_complete");
                        if (!chat.IsPaused)
                            PublishTerminalChatLifecycleEventOnce(chat, ChatLifecycleEventTypes.TurnEnd);
                        QueueSaveChat(chat, saveIndex: synthesizedAnswer, touchIndex: synthesizedAnswer);
                        ScheduleQueuedBusySendDrain(chat.Id);
                        if (CurrentChat?.Id == chat.Id)
                            _ = RollTailIntoHistoryAsync(chat);
                    });
                    break;

                case SessionBackgroundTasksChangedEvent:
                    // SDK 0.2.2 emits this both when background work starts and again
                    // after session.idle when the background queue drains. Treat it as
                    // "pending" only while the current turn is still active locally.
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsAuthoritativeSession())
                            return;
                        _ = RefreshResumedAgentTasksAsync();
                        if (!ShouldMarkBackgroundWorkPending(runtime))
                            return;

                        MarkSessionBackgroundActive(runtime);
                        if (IsDisplayedSession())
                        {
                            EnsureBackgroundShellMonitorRunning();
                            ApplyDisplayedRuntimeState(runtime);
                        }
                    });
                    break;

                case SessionIdleEvent idle when IsRootAgentEvent(evt):
                    // Same as turn end: an abort drives the session idle too, so clearing the stop
                    // intent here would race the AbortEvent handler's classification.
                    var idleTurnSequence = sessionTurnSequence;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsAuthoritativeSession()
                            || runtime.LifecycleTurnSequence != idleTurnSequence
                            || (idle.Data.Aborted == true && !WasManualStopRequested(chat.Id)))
                        {
                            return;
                        }

                        if (runtime.IsComposerAutopilot && !runtime.ManualStopRequested
                            && idle.Data.Mode == SessionMode.Autopilot)
                            return;

                        ClearPendingTurnTracking(chat.Id);
                        DropCompletedTurnState(chat.Id, dropCancellation: true);
                        // A job's turn is over; whatever starts next is someone's own.
                        MarkTurnAttended(chat.Id);
                        assistantStream.CancelPending();
                        reasoningStream.CancelPending();
                        CompleteAndResetSubagentOutputState();
                        var shouldUpdateDisplayedChatUi = IsDisplayedSession();
                        _ = TryRestoreInteractiveModeAsync(runtime, session);
                        CompleteAssistantResponse(shouldUpdateDisplayedChatUi, aborted: idle.Data.Aborted == true);
                        // The turn has really ended: a job run still undecided is decided now.
                        DecideJobRunAtIdle(chat);

                        // In SDK 0.2.2+, session.idle is only emitted once background work is drained.
                        // Clearing IsBusy updates Chat.IsRunning, so keep it on the UI thread. The commands
                        // Copilot kept through a stop outlive this reply, stopped or not.
                        MarkRuntimeTerminal(runtime);
                        if (idle.Data.Aborted == true)
                            runtime.StoppedTurnIdle = true;
                        if (IsAuthoritativeSession() && !chat.IsPaused)
                        {
                            // Fallback for abort/recovery paths where no authoritative turn-end arrived.
                            PublishTerminalChatLifecycleEventOnce(chat, ChatLifecycleEventTypes.TurnEnd);
                            PublishTerminalChatLifecycleEventOnce(chat, ChatLifecycleEventTypes.Idle);
                        }

                        // Terminal safety net for sub-agent cards. Turn end deliberately defers this
                        // while an agent is executing, so a run whose authoritative
                        // subagent.completed/failed never arrived would otherwise keep its card
                        // spinning forever (and persist that way). Idle is the unambiguous place to
                        // settle it: MarkRuntimeTerminal above has just zeroed the execution depth,
                        // so nothing can still be running.
                        if (IsAuthoritativeSession())
                        {
                            _ = RefreshResumedAgentTasksAsync();
                            ReconcileInProgressSubagentTools(chat, "Completed");
                            // Likewise any other call that never reported back (a cancelled agent's,
                            // say): idle means nothing will. Shells still running in the background
                            // are settled just below.
                            StopAbandonedToolCalls(chat);
                        }

                        // Session idle == all attached background work has drained, so any terminal
                        // cards still shown "running in background" for this chat are now finished,
                        // unless Copilot kept their commands running through a stop.
                        if (shouldUpdateDisplayedChatUi && runtime.KeptDetachedShellIds.Count == 0)
                            CompleteAllBackgroundShellsAndStop();

                        if (shouldUpdateDisplayedChatUi)
                            ApplyDisplayedRuntimeState(runtime);

                        // Copilot's task list says whether those commands ended, without holding up the
                        // reply or the queued sends below.
                        _ = CheckKeptCommandsAsync(chat, runtime, session);

                        _ = SaveIdleChatAsync(chat, RefreshChatCopilotUsageAsync(chat, session));

                        // The chat is free again. This is the authoritative "chat is idle" signal —
                        // without it a deferred send only ever left the queue via Stop.
                        ScheduleQueuedBusySendDrain(chat.Id);

                        // A long session's older exchanges move to the history, as on reopening.
                        if (CurrentChat?.Id == chat.Id)
                            _ = RollTailIntoHistoryAsync(chat);
                    });
                    break;

                case SessionTitleChangedEvent:
                    // SDK session titles are based on the transport prompt. After resume
                    // or message editing that prompt can be a full transcript replay, so
                    // Lumi uses its own guarded title generator instead.
                    break;

                case SessionErrorEvent err when IsRootAgentEvent(evt):
                    ClearStreamingToolCalls();
                    ClearManualStopRequested(chat.Id);
                    ClearPendingTurnTracking(chat.Id);
                    assistantStream.CancelPending();
                    reasoningStream.CancelPending();
                    ResetSubagentOutputState();
                    Dispatcher.UIThread.Post(() =>
                    {
                        // The callback may already be queued when the session is replaced or the chat
                        // is deleted. Never let that stale event invalidate or recreate persisted data.
                        if (!IsAuthoritativeSession())
                            return;

                        var shouldUpdateDisplayedChatUi = IsDisplayedSession();
                        // Skip if CLI crash handler already claimed cleanup
                        if (Volatile.Read(ref cliExitHandled) == 1)
                        {
                            QueueSaveChat(chat, saveIndex: false, releaseIfInactive: CurrentChat?.Id != chat.Id);
                            return;
                        }
                        // Clean up any in-progress streaming message
                        if (streamingMsg is not null)
                        {
                            _inProgressMessages.Remove(chat.Id);
                            if (shouldUpdateDisplayedChatUi && DisplayedStream(streamingMsg) is { } streamingVm)
                                Messages.Remove(streamingVm);
                            streamingMsg = null;
                        }
                        assistantStream.Clear();
                        if (reasoningMsg is not null)
                        {
                            reasoningMsg.IsStreaming = false;
                            if (shouldUpdateDisplayedChatUi)
                            {
                                DisplayedStream(reasoningMsg)?.NotifyStreamingEnded();
                            }
                            reasoningMsg = null;
                        }
                        reasoningStream.Clear();

                        var isTransientServerError = CopilotService.IsTransientServerAuthError(
                            err.Data.StatusCode,
                            err.Data.ErrorType,
                            err.Data.Message);
                        if (isTransientServerError)
                            InvalidateLocalSessionCache(chat);

                        ReconcileInProgressSubagentTools(chat, "Failed");

                        // Retry on the same session unless structured evidence proves its history is
                        // poisoned or the session no longer exists.
                        var classification = isTransientServerError
                            ? new SendFailureClassification(
                                SessionFailureDisposition.RetrySameSession,
                                IsImageError: false)
                            : CopilotService.ClassifySendFailure(
                                err.Data.StatusCode,
                                err.Data.ErrorType,
                                err.Data.Message,
                                hasTerminalOverride: false);
                        var isImageError = classification.IsImageError;
                        var display = isTransientServerError
                            ? Loc.Status_TransientAuthRetry
                            : isImageError
                                ? Loc.Status_ImageRejectedReset
                                : string.Format(Loc.Status_Error, err.Data.Message);

                        if (classification.RequiresSessionRebuild)
                        {
                            _pendingSessionInvalidations.Add(chat.Id);
                            SetUnfinishedTurn(chat, UnfinishedChatTurn.None);
                        }

                        MarkRuntimeTerminal(runtime, display);
                        MarkTurnAttended(chat.Id);
                        PublishTerminalChatLifecycleEventOnce(
                            chat,
                            ChatLifecycleEventTypes.Error,
                            err.Data.Message);
                        // The turn errored out before consuming any in-flight steer — report it as not
                        // delivered rather than leaving it pending with no idle fallback to resolve it.
                        ResolvePendingSteersAsFailed(chat.Id);
                        // The user is being shown an error + retry, so flag their deferred sends rather
                        // than auto-firing them into a session that just failed.
                        FailQueuedBusySends(chat.Id);

                        var errorMsg = new ChatMessage
                        {
                            Role = "error",
                            Author = Loc.Author_Lumi,
                            Content = display,
                            FailureDisposition = classification.Disposition
                        };
                        chat.Messages.Add(errorMsg);

                        if (shouldUpdateDisplayedChatUi)
                        {
                            // Clean up typing indicator and tool groups
                            _transcriptBuilder.HideTypingIndicator();
                            _transcriptBuilder.CloseCurrentToolGroup();
                            _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
                            _transcriptBuilder.FlushPendingFileEdits();

                            StatusText = runtime.StatusText;
                            IsBusy = runtime.IsBusy;
                            IsStreaming = runtime.IsStreaming;

                            Messages.Add(new ChatMessageViewModel(errorMsg));
                            UpdateStuckChatRetryAffordance(classification);
                            ScrollToEndRequested?.Invoke();
                        }
                        QueueSaveChat(chat, saveIndex: false, releaseIfInactive: CurrentChat?.Id != chat.Id);
                    });
                    break;

                case SessionCompactionStartEvent compactionStart when IsRootAgentEvent(evt):
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsAuthoritativeSession())
                            MarkChatCopilotUsagePending(chat, session.SessionId, runtime);
                        MarkRuntimeCompacting(runtime);
                        var isDisplayed = IsDisplayedSession();
                        HandleContextCompactionStarted(chat, runtime, compactionStart.Data, isDisplayed);
                        if (isDisplayed)
                            ApplyDisplayedRuntimeState(runtime);
                    });
                    break;

                case SessionCompactionCompleteEvent compactionComplete when IsRootAgentEvent(evt):
                    Dispatcher.UIThread.Post(() =>
                    {
                        var isDisplayed = IsDisplayedSession();
                        HandleContextCompactionCompleted(chat, runtime, compactionComplete.Data, isDisplayed);
                        CompleteContextCompactionLifecycle(chat, runtime, isDisplayed);
                    });
                    break;

                case SessionTruncationEvent:
                    Dispatcher.UIThread.Post(() =>
                    {
                    runtime.StatusText = Loc.Status_Truncated;
                    if (IsDisplayedSession())
                        StatusText = runtime.StatusText;
                    });
                    break;

                case SessionWarningEvent warn:
                    if (ShouldIgnoreSessionWarning(warn))
                    {
                        System.Diagnostics.Trace.TraceInformation(
                            "[Chat] Session warning ({0}, not shown): {1}",
                            warn.Data.WarningType,
                            warn.Data.Message);
                        break;
                    }

                    var pausedByPolicy = IsManagedPolicyPausedWarning(warn);
                    Dispatcher.UIThread.Post(() =>
                    {
                    var wasDisplayed = IsDisplayedSession();
                    if (pausedByPolicy)
                    {
                        if (!IsAuthoritativeSession())
                            return;

                        // When Copilot latches a managed-policy failure, queued turns remain paused on this
                        // in-memory handle forever. Release the handle (keeping CopilotSessionId for clean
                        // resume on the next send) and settle an active turn so the chat never stays stuck.
                        var hadActiveTurn = runtime.IsBusy || runtime.HasActiveTurnWork;
                        if (hadActiveTurn)
                        {
                            runtime.StatusText = string.Format(Loc.Status_Warning, warn.Data.WarningType);
                            ClearPendingTurnTracking(chat.Id);
                            assistantStream.CancelPending();
                            reasoningStream.CancelPending();
                            ResetSubagentOutputState();
                            MarkRuntimeTerminal(runtime, runtime.StatusText);
                            MarkTurnAttended(chat.Id);
                            PublishTerminalChatLifecycleEventOnce(chat, ChatLifecycleEventTypes.Error, warn.Data.Message);
                            ResolvePendingSteersAsFailed(chat.Id);
                            FailQueuedBusySends(chat.Id);
                            if (wasDisplayed)
                            {
                                _transcriptBuilder.HideTypingIndicator();
                                _transcriptBuilder.CloseCurrentToolGroup();
                                _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
                                _transcriptBuilder.FlushPendingFileEdits();
                                IsBusy = runtime.IsBusy;
                                IsStreaming = runtime.IsStreaming;
                            }
                        }

                        ReleaseSessionResources(chat.Id, cancelActiveRequest: false);
                        if (!hadActiveTurn)
                        {
                            System.Diagnostics.Trace.TraceInformation(
                                "[Chat] Released idle session handle after managed-policy warning: {0}",
                                warn.Data.Message);
                            return;
                        }

                        var policyWarnMsg = new ChatMessage
                        {
                            Role = "system",
                            Author = Loc.Author_Warning,
                            Content = warn.Data.Message
                        };
                        chat.Messages.Add(policyWarnMsg);
                        QueueSaveChat(chat, saveIndex: false, releaseIfInactive: CurrentChat?.Id != chat.Id);
                        if (wasDisplayed || CurrentChat?.Id == chat.Id)
                        {
                            StatusText = runtime.StatusText;
                            Messages.Add(new ChatMessageViewModel(policyWarnMsg));
                            ScrollToEndRequested?.Invoke();
                        }
                        return;
                    }

                    runtime.StatusText = string.Format(Loc.Status_Warning, warn.Data.WarningType);
                    if (wasDisplayed)
                    {
                        StatusText = runtime.StatusText;
                        // Surface the warning as a visible chat message
                        var warnMsg = new ChatMessage
                        {
                            Role = "system",
                            Author = Loc.Author_Warning,
                            Content = warn.Data.Message
                        };
                        chat.Messages.Add(warnMsg);
                        Messages.Add(new ChatMessageViewModel(warnMsg));
                        ScrollToEndRequested?.Invoke();
                    }
                    });
                    break;

                case AbortEvent abort when IsRootAgentEvent(evt):
                    ClearStreamingToolCalls();
                    var wasUserStopRequested = WasManualStopRequested(chat.Id);
                    var abortedTurnSequence = sessionTurnSequence;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (runtime.LifecycleTurnSequence != abortedTurnSequence)
                            return;

                        ClearPendingTurnTracking(chat.Id);
                        assistantStream.CancelPending();
                        reasoningStream.CancelPending();
                        ResetSubagentOutputState();
                        var shouldUpdateDisplayedChatUi = CurrentChat?.Id == chat.Id
                            && (!_sessionCache.TryGetValue(chat.Id, out var cachedSession)
                                || ReferenceEquals(cachedSession, session));
                        if (Volatile.Read(ref cliExitHandled) == 1)
                        {
                            QueueSaveChat(chat, saveIndex: false, releaseIfInactive: CurrentChat?.Id != chat.Id);
                            return;
                        }

                        FlushAssistantDelta();
                        // Finalize any partial assistant content before classifying the abort.
                        if (streamingMsg is not null)
                        {
                            _inProgressMessages.Remove(chat.Id);
                            streamingMsg.IsInterrupted = true;
                            streamingMsg.IsStreaming = false;
                            if (!string.IsNullOrWhiteSpace(streamingMsg.Content))
                            {
                                chat.Messages.Add(streamingMsg);
                                if (shouldUpdateDisplayedChatUi)
                                {
                                    DisplayedStream(streamingMsg)?.NotifyStreamingEnded();
                                }
                            }
                            else
                            {
                                if (shouldUpdateDisplayedChatUi && DisplayedStream(streamingMsg) is { } streamingVm)
                                    Messages.Remove(streamingVm);
                            }
                            streamingMsg = null;
                        }
                        assistantStream.Clear();
                        if (reasoningMsg is not null)
                        {
                            reasoningMsg.IsStreaming = false;
                            if (shouldUpdateDisplayedChatUi)
                            {
                                DisplayedStream(reasoningMsg)?.NotifyStreamingEnded();
                            }
                            reasoningMsg = null;
                        }
                        reasoningStream.Clear();
                        if (wasUserStopRequested && IsAuthoritativeSession())
                        {
                            _ = RefreshResumedAgentTasksAsync();
                            ReconcileInProgressSubagentTools(chat, "Stopped");
                        }
                        if (wasUserStopRequested && runtime.IsStopping)
                            MarkAssistantIdle(runtime);
                        else
                            MarkRuntimeTerminal(runtime);

                        if (!wasUserStopRequested)
                        {
                            if (IsAuthoritativeSession())
                            {
                                // ApplyUnexpectedAbortState resolves any deferred sends.
                                ApplyUnexpectedAbortState(chat, GetUnexpectedAbortMessage(), updateDisplayedChatUi: shouldUpdateDisplayedChatUi);
                                PublishTerminalChatLifecycleEventOnce(
                                    chat,
                                    ChatLifecycleEventTypes.Aborted,
                                    Loc.Status_RunAborted);
                            }

                            return;
                        }

                        runtime.StatusText = Loc.Status_Stopped;
                        if (IsAuthoritativeSession() && !chat.IsPaused)
                        {
                            PublishTerminalChatLifecycleEventOnce(
                                chat,
                                ChatLifecycleEventTypes.Aborted,
                                Loc.Status_RunStopped);
                        }
                        if (shouldUpdateDisplayedChatUi)
                        {
                            _transcriptBuilder.HideTypingIndicator();
                            _transcriptBuilder.CloseCurrentToolGroup();
                            _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
                            IsBusy = false;
                            IsStreaming = false;
                            StatusText = runtime.StatusText;
                        }
                        // SDK session already records the aborted turn in its event log,
                        // so the LLM will see the partial content on the next turn automatically.
                        QueueSaveChat(chat, saveIndex: false, releaseIfInactive: CurrentChat?.Id != chat.Id);
                    });
                    break;

                case SessionShutdownEvent shutdown when IsRootAgentEvent(evt):
                    ClearManualStopRequested(chat.Id);
                    ClearPendingTurnTracking(chat.Id);
                    assistantStream.CancelPending();
                    reasoningStream.CancelPending();
                    ResetSubagentOutputState();
                    Dispatcher.UIThread.Post(() =>
                    {
                        var shouldUpdateDisplayedChatUi = CurrentChat?.Id == chat.Id
                            && (!_sessionCache.TryGetValue(chat.Id, out var cachedSession)
                                || ReferenceEquals(cachedSession, session));
                        // Clean up any in-progress streaming state
                        if (streamingMsg is not null)
                        {
                            _inProgressMessages.Remove(chat.Id);
                            if (shouldUpdateDisplayedChatUi && DisplayedStream(streamingMsg) is { } streamingVm)
                                Messages.Remove(streamingVm);
                            streamingMsg = null;
                        }
                        assistantStream.Clear();
                        if (reasoningMsg is not null)
                        {
                            reasoningMsg.IsStreaming = false;
                            if (shouldUpdateDisplayedChatUi)
                                DisplayedStream(reasoningMsg)?.NotifyStreamingEnded();
                            reasoningMsg = null;
                        }
                        reasoningStream.Clear();

                        var isError = shutdown.Data.ShutdownType == ShutdownType.Error;
                        var shutdownCurrentTokens = shutdown.Data.CurrentTokens ?? 0;
                        if (shutdownCurrentTokens > 0)
                        {
                            ApplyContextUsage(
                                chat,
                                runtime,
                                shutdownCurrentTokens,
                                tokenLimit: null,
                                tokenLimitSource: runtime.ContextTokenLimitSource,
                                updateDisplayed: shouldUpdateDisplayedChatUi,
                                currentTokensAreExact: true);
                        }
                        if (IsAuthoritativeSession())
                        {
                            SettleDetachedResumedAgents();
                            ReconcileInProgressSubagentTools(chat, "Interrupted");
                            StopAbandonedToolCalls(chat);
                        }
                        if (isError)
                        {
                            if (IsAuthoritativeSession())
                            {
                                PublishTerminalChatLifecycleEventOnce(
                                    chat,
                                    ChatLifecycleEventTypes.Error,
                                    shutdown.Data.ErrorReason ?? Loc.Status_SessionShutdownError);
                            }
                        }
                        else if (IsAuthoritativeSession())
                        {
                            PublishTerminalChatLifecycleEventOnce(
                                chat,
                                ChatLifecycleEventTypes.Aborted,
                                Loc.Status_SessionShutdownIncomplete);
                        }
                        if (isError && shouldUpdateDisplayedChatUi)
                        {
                            _transcriptBuilder.HideTypingIndicator();
                            _transcriptBuilder.CloseCurrentToolGroup();
                            _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
                            _transcriptBuilder.FlushPendingFileEdits();

                            var reason = shutdown.Data.ErrorReason ?? Loc.Status_CopilotStoppedResponding;
                            _transcriptBuilder.AddConnectionLostError(
                                reason,
                                new RelayCommand(() => _ = RetryAfterConnectionLossAsync()));
                            ScrollToEndRequested?.Invoke();
                        }

                        // A remote shutdown ends the turn abnormally and (below) disposes this session's
                        // subscription, so no turn-end/idle fallback will follow: resolve any in-flight steer
                        // here as NOT delivered, both to tell the truth and to stop the badge sticking on
                        // "Steering…" forever.
                        ResolvePendingSteersAsFailed(chat.Id);

                        // Clear local session objects, but keep the persisted session ID so
                        // a later resume attempt can retry after the CLI/server recovers.
                        DetachSessionAfterRemoteShutdown(chat, wasActive: _activeSession == session);
                        QueueSaveChat(chat, saveIndex: true, releaseIfInactive: CurrentChat?.Id != chat.Id, touchIndex: true);

                        // Session shutdown (even with error type) is a per-session event —
                        // the CLI process is still alive and serving other sessions.
                        // Do NOT call ForceReconnectAsync here; that would kill the entire
                        // CLI process and cascade-disconnect all other active sessions.
                    });
                    break;

                // ── New SDK event handlers ──

                case AssistantIntentEvent intent when IsRootAgentEvent(evt):
                    Dispatcher.UIThread.Post(() =>
                    {
                    if (!string.IsNullOrWhiteSpace(intent.Data.Intent))
                    {
                        MarkRuntimeActive(runtime, intent.Data.Intent, isStreaming: runtime.IsStreaming);
                        if (IsDisplayedSession())
                            ApplyDisplayedRuntimeState(runtime);
                    }
                    });
                    break;

                case SubagentSelectedEvent:
                case SubagentDeselectedEvent:
                    // Intentionally ignored for output routing. The CLI emits
                    // subagent.selected/deselected ONLY for the top-level configured agent
                    // (config.Agent) — once per session, with no tool call id and no matching
                    // subagent.started/completed. They describe the MAIN agent persona, not a
                    // nested sub-agent, so they must never gate output suppression: doing so
                    // dropped the entire turn whenever a Lumi agent was selected, and again
                    // after removing the agent (the resumed session still re-emits selected for
                    // its original agent). Genuine nested sub-agents are bracketed by
                    // subagent.started/subagent.completed (with a tool call id) and are handled
                    // via ActiveSubagentExecutionDepth + tool-call-id routing.
                    break;

                case SubagentStartedEvent subStart:
                    var resumed = ResumedSubagent(session, subStart.AgentId);
                    if (resumed is not null)
                    {
                        if (RegisterResumedSubagent(resumed.ToolCallId, subStart.AgentId))
                            Interlocked.Increment(ref runtime.ActiveSubagentExecutionDepth);
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (resumed.SubagentRun is { } reference)
                                resumed.SubagentRun = reference with { ToolCallId = subStart.Data.ToolCallId };
                            MarkSessionBackgroundActive(runtime);
                            QueueSaveChat(chat, saveIndex: false);
                        });
                        break;
                    }
                    Interlocked.Increment(ref runtime.ActiveSubagentExecutionDepth);
                    RegisterActiveSubagent(subStart.Data.ToolCallId, subStart.AgentId);
                    var subagentStartedAt = DateTimeOffset.UtcNow;
                    Dispatcher.UIThread.Post(() =>
                    {
                    var displayName = subStart.Data.AgentDisplayName ?? subStart.Data.AgentName ?? Loc.Chat_BackgroundAgent;
                    MarkSessionBackgroundActive(runtime);
                    var subagentPayload = BuildSubagentPayloadJson(
                        description: string.Empty,
                        agentName: subStart.Data.AgentName,
                        agentDisplayName: displayName,
                        agentDescription: subStart.Data.AgentDescription,
                        mode: string.Empty,
                        transcript: GetSubagentStream(subagentAssistantStreams, subStart.Data.ToolCallId)?.SnapshotOrNull(),
                        reasoning: GetSubagentStream(subagentReasoningStreams, subStart.Data.ToolCallId)?.SnapshotOrNull());

                    // The SDK fires ToolExecutionStartEvent before SubagentStartedEvent
                    // with the same ToolCallId — reuse that message instead of duplicating.
                    var existing = chat.Messages.LastOrDefault(m => m.ToolCallId == subStart.Data.ToolCallId);
                    if (existing is not null)
                    {
                        // The raw task-tool args are replaced by the sub-agent payload here, so
                        // everything already recorded — notably the instruction the agent received —
                        // has to be carried over now or it is lost.
                        var existingPayload = SubagentPayload.Parse(existing.Content);
                        var existingTranscript = existingPayload.Transcript
                            ?? GetSubagentStream(subagentAssistantStreams, subStart.Data.ToolCallId)?.SnapshotOrNull();
                        var existingReasoning = existingPayload.Reasoning
                            ?? GetSubagentStream(subagentReasoningStreams, subStart.Data.ToolCallId)?.SnapshotOrNull();
                        existing.ToolName = $"agent:{subStart.Data.AgentName}";
                        existing.ToolStatus = "InProgress";
                        existing.IsSubagentStatusUnverified = false;
                        existing.SubagentRun = new(session.SessionId, subStart.AgentId, subStart.Data.ToolCallId,
                            RuntimeInstance: SubagentRuntimeInstance);
                        existing.MarkToolStarted(subagentStartedAt);
                        existing.Content = BuildSubagentPayloadJson(
                            description: existingPayload.Description,
                            agentName: subStart.Data.AgentName,
                            agentDisplayName: displayName,
                            agentDescription: subStart.Data.AgentDescription,
                            mode: existingPayload.Mode,
                            model: existingPayload.Model,
                            transcript: existingTranscript,
                            reasoning: existingReasoning,
                            prompt: existingPayload.Prompt,
                            entriesJson: existingPayload.EntriesJson);
                        existing.Author = displayName;
                        if (IsDisplayedSession())
                        {
                            var vm = Messages.LastOrDefault(m => m.Message.ToolCallId == subStart.Data.ToolCallId);
                            vm?.NotifyContentChanged();
                            vm?.NotifyToolStatusChanged();
                            ApplyDisplayedRuntimeState(runtime);
                        }
                    }
                    else
                    {
                        // Fallback: no prior ToolExecutionStartEvent — create the message
                        var toolMsg = new ChatMessage
                        {
                            Role = "tool",
                            ToolCallId = subStart.Data.ToolCallId,
                            ToolName = $"agent:{subStart.Data.AgentName}",
                            ToolStatus = "InProgress",
                            SubagentRun = new(session.SessionId, subStart.AgentId, subStart.Data.ToolCallId,
                                RuntimeInstance: SubagentRuntimeInstance),
                            Content = subagentPayload,
                            Author = displayName
                        };
                        toolMsg.MarkToolStarted(subagentStartedAt);
                        chat.Messages.Add(toolMsg);
                        if (IsDisplayedSession())
                        {
                            Messages.Add(new ChatMessageViewModel(toolMsg));
                            ApplyDisplayedRuntimeState(runtime);
                            ScrollToEndRequested?.Invoke();
                        }
                    }
                    });
                    break;

                case SubagentCompletedEvent subEnd:
                    if (EndResumedSubagent(subEnd.AgentId, subEnd.Data.Cancelled == true ? "Stopped" : "Completed"))
                        break;
                    // Decrement once per still-registered sub-agent so duplicate or
                    // out-of-order completion/failure events for the same tool call cannot
                    // under-count the depth (which would clear busy while siblings run).
                    if (UnregisterActiveSubagent(subEnd.Data.ToolCallId)
                        && Volatile.Read(ref runtime.ActiveSubagentExecutionDepth) > 0)
                        Interlocked.Decrement(ref runtime.ActiveSubagentExecutionDepth);
                    CompleteSubagentStreams(subEnd.Data.ToolCallId);
                    var subagentCompletedAt = DateTimeOffset.UtcNow;
                    var subagentStatus = subEnd.Data.Cancelled == true ? "Stopped" : "Completed";
                    Dispatcher.UIThread.Post(() =>
                    {
                    // Mark ALL messages with this ToolCallId
                    // (covers both ToolExecutionStart and SubagentStarted entries).
                    double? subagentDurationMs = null;
                    foreach (var msg in chat.Messages.Where(m => m.ToolCallId == subEnd.Data.ToolCallId))
                    {
                        msg.MarkToolFinished(subagentCompletedAt);
                        subagentDurationMs ??= msg.ToolDurationMs;
                        msg.ToolStatus = subagentStatus;
                    }
                    StopAbandonedToolCalls(chat, subEnd.Data.ToolCallId);
                    if (IsDisplayedSession())
                    {
                        foreach (var vm in Messages.Where(m => m.Message.ToolCallId == subEnd.Data.ToolCallId))
                            vm.NotifyToolStatusChanged();
                        _transcriptBuilder.UpdateSubagentToolStatus(subEnd.Data.ToolCallId, subagentStatus, subagentDurationMs);
                    }
                    // Saved now: the session may never reach idle (its own save) before Lumi closes.
                    QueueSaveChat(chat, saveIndex: false);
                    });
                    break;

                case SubagentFailedEvent subFail:
                    if (EndResumedSubagent(subFail.AgentId, "Failed", subFail.Data.Error))
                        break;
                    if (UnregisterActiveSubagent(subFail.Data.ToolCallId)
                        && Volatile.Read(ref runtime.ActiveSubagentExecutionDepth) > 0)
                        Interlocked.Decrement(ref runtime.ActiveSubagentExecutionDepth);
                    CompleteSubagentStreams(subFail.Data.ToolCallId);
                    var subagentFailedAt = DateTimeOffset.UtcNow;
                    Dispatcher.UIThread.Post(() =>
                    {
                    // Mark ALL messages with this ToolCallId as Failed
                    double? failedSubagentDurationMs = null;
                    foreach (var msg in chat.Messages.Where(m => m.ToolCallId == subFail.Data.ToolCallId))
                    {
                        msg.MarkToolFinished(subagentFailedAt);
                        failedSubagentDurationMs ??= msg.ToolDurationMs;
                        msg.ToolStatus = "Failed";
                        msg.ToolOutput = subFail.Data.Error;
                    }
                    StopAbandonedToolCalls(chat, subFail.Data.ToolCallId);
                    if (IsDisplayedSession())
                    {
                        foreach (var vm in Messages.Where(m => m.Message.ToolCallId == subFail.Data.ToolCallId))
                            vm.NotifyToolStatusChanged();
                        _transcriptBuilder.UpdateSubagentToolStatus(subFail.Data.ToolCallId, "Failed", failedSubagentDurationMs, subFail.Data.Error);
                    }
                    QueueSaveChat(chat, saveIndex: false);
                    });
                    break;

                case AssistantUsageEvent usage:
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsAuthoritativeSession())
                            MarkChatCopilotUsagePending(chat, session.SessionId, runtime);
                        // Assistant usage is billing/request accounting. It may include cache reads and
                        // can greatly exceed the model's live context window, so never use it as context.
                        var d = usage.Data;
                        runtime.TotalInputTokens += (long)(d.InputTokens ?? 0);
                        runtime.TotalOutputTokens += (long)(d.OutputTokens ?? 0);
                        // Persist token counts to the Chat model so they survive restarts.
                        chat.TotalInputTokens = runtime.TotalInputTokens;
                        chat.TotalOutputTokens = runtime.TotalOutputTokens;
                        if (IsDisplayedSession())
                        {
                            TotalInputTokens = runtime.TotalInputTokens;
                            TotalOutputTokens = runtime.TotalOutputTokens;
                            OnPropertyChanged(nameof(CurrentChat));
                        }
                    });
                    break;

                case SessionUsageInfoEvent sessionUsage:
                    Dispatcher.UIThread.Post(() =>
                    {
                        var currentTokens = NormalizeTokenCount(sessionUsage.Data.CurrentTokens);
                        var eventTokenLimit = NormalizeTokenCount(sessionUsage.Data.TokenLimit);
                        var requestedModel = ResolveSelectedModelForChat(chat);
                        var (fallbackModelId, fallbackTier) = ResolveCatalogFallbackContextWindowSelection(
                            chat,
                            runtime,
                            requestedModel);
                        var knownTokenLimit = ResolveKnownContextTokenLimit(fallbackModelId, fallbackTier);
                        var (tokenLimit, tokenLimitSource) = ResolveContextTokenLimitFromSessionUsage(
                            eventTokenLimit,
                            knownTokenLimit);
                        ApplyContextUsage(
                            chat,
                            runtime,
                            currentTokens > 0 ? currentTokens : null,
                            tokenLimit > 0 ? tokenLimit : null,
                            tokenLimitSource,
                            IsDisplayedSession(),
                            currentTokensAreExact: true,
                            tokenLimitModelId: fallbackModelId,
                            tokenLimitTier: fallbackTier);
                    });
                    break;

                case SkillInvokedEvent skillInvoked:
                    Dispatcher.UIThread.Post(() =>
                    {
                    if (!string.IsNullOrWhiteSpace(skillInvoked.Data.Name))
                    {
                        var skill = FindSkillReferenceByName(skillInvoked.Data.Name, capabilities);
                        var reference = new SkillReference
                        {
                            Name = skill?.Name ?? skillInvoked.Data.Name,
                            Glyph = skill?.Glyph ?? "\u26A1",
                            Description = !string.IsNullOrWhiteSpace(skillInvoked.Data.Description)
                                ? skillInvoked.Data.Description
                                : skill?.Description ?? string.Empty,
                            Content = skillInvoked.Data.Content
                        };
                        pendingFetchedSkillRefs.Add(reference);
                        if (IsDisplayedSession())
                            _transcriptBuilder.RecordInvokedSkill(reference);
                    }
                    });
                    break;

                case SessionStartEvent start when IsRootAgentEvent(evt):
                    Dispatcher.UIThread.Post(() =>
                    {
                    if (!IsAuthoritativeSession())
                        return;
                    var effectiveModel = !string.IsNullOrWhiteSpace(start.Data.SelectedModel)
                        ? start.Data.SelectedModel
                        : ResolveSelectedModelForChat(chat);
                    // Native events report the wire model, not the selected BYOK or Auto-tier token.
                    var chatModelStart = ResolveSelectedModelForChat(chat);
                    if (!string.IsNullOrWhiteSpace(chatModelStart)
                        && (ByokConfigHelper.IsByokModel(chatModelStart) || CopilotAccountSelection.IsQualified(chatModelStart)
                            || CopilotModelCatalog.IsAutoTierSelection(chatModelStart))
                        && !string.Equals(chatModelStart, effectiveModel, StringComparison.Ordinal))
                    {
                        effectiveModel = AccountModel(chatModelStart);
                    }
                    var canExposeModel = !_dataStore.Data.Settings.UseBYOKOnly
                        || ByokConfigHelper.IsByokModel(effectiveModel);
                    if (IsDisplayedSession() && canExposeModel && !string.IsNullOrWhiteSpace(effectiveModel) && !AvailableModels.Contains(effectiveModel))
                        AvailableModels.Add(effectiveModel);

                    ApplySessionModelState(
                        chat,
                        runtime,
                        CopilotModelCatalog.GetSessionModelSelection(effectiveModel, start.Data.AutoTier),
                        start.Data.ReasoningEffort,
                        start.Data.ContextTier,
                        IsDisplayedSession());

                    QueueModelSelectionSave(chat);
                    });
                    break;

                case SessionTaskCompleteEvent taskComplete when IsRootAgentEvent(evt):
                    var completionTurnSequence = sessionTurnSequence;
                    Dispatcher.UIThread.Post(() =>
                    {
                    if (!IsAuthoritativeSession() || runtime.LifecycleTurnSequence != completionTurnSequence
                        || string.IsNullOrWhiteSpace(taskComplete.Data.Summary))
                        return;

                    if (runtime.IsComposerAutopilot)
                        autopilotCompletion = (completionTurnSequence, taskComplete.Data.Summary.Trim());

                    if (IsDisplayedSession())
                    {
                        runtime.StatusText = $"✓ {taskComplete.Data.Summary}";
                        StatusText = runtime.StatusText;
                    }
                    });
                    break;

                case SessionResumeEvent resume when IsRootAgentEvent(evt):
                    Dispatcher.UIThread.Post(() =>
                    {
                    if (!IsAuthoritativeSession())
                        return;
                    var effectiveModel = !string.IsNullOrWhiteSpace(resume.Data.SelectedModel)
                        ? resume.Data.SelectedModel
                        : ResolveSelectedModelForChat(chat);
                    var chatModelResume = ResolveSelectedModelForChat(chat);
                    if (!string.IsNullOrWhiteSpace(chatModelResume)
                        && (ByokConfigHelper.IsByokModel(chatModelResume) || CopilotAccountSelection.IsQualified(chatModelResume)
                            || CopilotModelCatalog.IsAutoTierSelection(chatModelResume))
                        && !string.Equals(chatModelResume, effectiveModel, StringComparison.Ordinal))
                    {
                        effectiveModel = AccountModel(chatModelResume);
                    }
                    var canExposeModel = !_dataStore.Data.Settings.UseBYOKOnly
                        || ByokConfigHelper.IsByokModel(effectiveModel);
                    if (IsDisplayedSession() && canExposeModel && !string.IsNullOrWhiteSpace(effectiveModel) && !AvailableModels.Contains(effectiveModel))
                        AvailableModels.Add(effectiveModel);

                    ApplySessionModelState(
                        chat,
                        runtime,
                        CopilotModelCatalog.GetSessionModelSelection(effectiveModel, resume.Data.AutoTier),
                        resume.Data.ReasoningEffort,
                        resume.Data.ContextTier,
                        IsDisplayedSession());

                    runtime.StatusText = "";
                    if (IsDisplayedSession())
                        StatusText = "";

                    QueueModelSelectionSave(chat);
                    });
                    break;

                case SessionModelChangeEvent modelChange when IsRootAgentEvent(evt):
                    Dispatcher.UIThread.Post(() =>
                    {
                    if (!IsAuthoritativeSession())
                        return;
                    var newModel = modelChange.Data.NewModel;
                    if (!string.IsNullOrWhiteSpace(newModel))
                    {
                        // Keep runtime ids out of the picker; use the wire id only for matching and switch confirmation.
                        var chatModelChange = ResolveSelectedModelForChat(chat);
                        var selection = AccountModel(CopilotModelCatalog.GetSessionModelSelection(newModel, modelChange.Data.AutoTier));
                        if (ByokConfigHelper.IsByokModel(chatModelChange))
                        {
                            if (!ByokConfigHelper.MatchesWireModelId(_dataStore.Data.Settings, chatModelChange, newModel))
                                return;
                            selection = chatModelChange;
                        }
                        var canExposeModel = !_dataStore.Data.Settings.UseBYOKOnly
                            || ByokConfigHelper.IsByokModel(selection);
                        var pickerModel = ByokConfigHelper.IsByokModel(selection) || CopilotAccountSelection.IsQualified(selection)
                            ? selection! : newModel;
                        if (IsDisplayedSession() && canExposeModel && !AvailableModels.Contains(pickerModel))
                            AvailableModels.Add(pickerModel);
                        ApplySessionModelState(
                            chat,
                            runtime,
                            selection,
                            modelChange.Data.ReasoningEffort,
                            modelChange.Data.ContextTier,
                            IsDisplayedSession());
                        ConfirmModelSwitch(chat, runtime, session, newModel);
                    }

                    QueueModelSelectionSave(chat);
                    });
                    break;

                case SessionAutoTierSwitchFailedEvent tierFailure when IsRootAgentEvent(evt):
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsAuthoritativeSession())
                            return;
                        ApplyAutoTierSwitchFailure(chat, runtime, tierFailure.Data, IsDisplayedSession());
                        if (CopilotModelCatalog.IsAutoSelection(turnModelId)
                            && CopilotModelCatalog.GetAutoTier(turnModelId)?.Value
                                == tierFailure.Data.RequestedAutoTier?.Value)
                        {
                            turnModelId = AccountModel(CopilotModelCatalog.GetSessionModelSelection(
                                "auto", tierFailure.Data.EffectiveAutoTier));
                            if (streamingMsg is not null)
                                streamingMsg.Model = turnModelId;
                        }
                    });
                    break;

                case SessionSnapshotRewindEvent:
                    // Server-side history rewind (e.g., from message editing) — no UI action needed
                    break;

                case SessionContextChangedEvent:
                case PendingMessagesModifiedEvent:
                case SessionHandoffEvent:
                case SessionInfoEvent:
                    // Acknowledged but no UI action needed currently
                    break;

                case SessionWorkspaceFileChangedEvent workspaceFileChanged:
                    var workspaceFilePath = ResolveWorkspaceFileChangedPath(chat, workspaceFileChanged.Data.Path);
                    var workspaceFileChangePayload = BuildWorkspaceFileChangedPayloadJson(
                        workspaceFilePath,
                        workspaceFileChanged.Data.Operation);
                    Dispatcher.UIThread.Post(() =>
                    {
                        var toolMsg = new ChatMessage
                        {
                            Role = "tool",
                            ToolName = ToolDisplayHelper.WorkspaceFileChangedToolName,
                            ToolStatus = "Completed",
                            Content = workspaceFileChangePayload,
                        };
                        chat.Messages.Add(toolMsg);

                        if (IsDisplayedSession())
                        {
                            Messages.Add(new ChatMessageViewModel(toolMsg));
                            ScrollToEndRequested?.Invoke();
                            // Keep the git pill's change count live as the agent edits
                            // files, independent of the IsBusy turn lifecycle.
                            QueueLiveGitRefresh();
                        }
                    });
                    break;

                case PermissionRequestedEvent permissionRequested:
                    Dispatcher.UIThread.Post(() => PresentNativePermissionRequest(chat, session, permissionRequested.Data));
                    break;

                case PermissionCompletedEvent permissionCompleted:
                    Dispatcher.UIThread.Post(() => OnNativePermissionCompleted(chat, session, permissionCompleted.Data));
                    break;

                case SessionModeChangedEvent:
                    // The agent's interaction mode is separate from the chat's approval mode.
                    break;

                case SessionMcpServerStatusChangedEvent mcpStatusChanged:
                    // Live MCP lifecycle: keep the composer chip in sync as servers connect, drop, or
                    // need auth mid-conversation, and drive interactive OAuth when a remote server
                    // requests it. Fire-and-forget; the handler marshals its own UI updates.
                    _ = HandleMcpServerStatusAsync(
                        session,
                        chat.Id,
                        mcpStatusChanged.Data.ServerName,
                        mcpStatusChanged.Data.Status,
                        mcpStatusChanged.Data.Error,
                        CancellationToken.None);
                    break;

                case SamplingRequestedEvent samplingRequested:
                    _ = DeclineMcpSamplingAsync(session, samplingRequested.Data);
                    break;

                case SessionPlanChangedEvent planChanged:
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsDisplayedSession()) return;

                        var operation = planChanged.Data.Operation;
                        if (operation == PlanChangedOperation.Create || operation == PlanChangedOperation.Update)
                        {
                            HasPlan = true;
                            _ = RefreshPlan();
                            StagePlanCard(
                                operation == PlanChangedOperation.Create
                                    ? Loc.Plan_Created
                                    : Loc.Plan_Updated);
                            PlanShowRequested?.Invoke();
                        }
                        else if (operation == PlanChangedOperation.Delete)
                        {
                            HasPlan = false;
                            PlanContent = null;
                            PlanHideRequested?.Invoke();
                        }
                    });
                    break;

                case ExitPlanModeRequestedEvent exitPlanMode:
                    Dispatcher.UIThread.Post(() =>
                    {
                    if (!IsDisplayedSession())
                        return;

                    HasPlan = !string.IsNullOrWhiteSpace(exitPlanMode.Data.PlanContent);
                    PlanContent = exitPlanMode.Data.PlanContent;
                    runtime.StatusText = string.IsNullOrWhiteSpace(exitPlanMode.Data.Summary)
                        ? Loc.Plan_Ready
                        : exitPlanMode.Data.Summary;

                    if (HasPlan)
                    {
                        StagePlanCard(runtime.StatusText);
                        PlanShowRequested?.Invoke();
                    }

                    StatusText = runtime.StatusText;
                    });
                    break;
            }
            }
            catch (Exception ex)
            {
                // Never let an unhandled exception escape the event handler — the SDK
                // stops delivering events to a faulted subscriber, which would leave
                // IsStreaming/IsBusy stuck permanently.
                System.Diagnostics.Debug.WriteLine($"[Lumi] Session event handler error: {ex}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsAuthoritativeSession())
                        ReconcileInProgressSubagentTools(chat, "Failed");
                    MarkRuntimeTerminal(runtime, string.Format(Loc.Status_Error, ex.Message));
                    if (IsDisplayedSession())
                    {
                        IsBusy = false;
                        IsStreaming = false;
                        StatusText = runtime.StatusText;
                        _transcriptBuilder.HideTypingIndicator();
                        _transcriptBuilder.CloseCurrentToolGroup();
                        _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
                    }
                });
            }
        }

        bool RegisterResumedSubagent(string? toolCallId, string? agentId)
        {
            if (toolCallId is null || agentId is null)
                return false;
            lock (subagentStateGate)
            {
                if (activeSubagentToolCallIds.Contains(toolCallId))
                    return false;
                activeSubagentToolCallIds.Add(toolCallId);
                subagentToolCallIdsByAgentId[agentId] = toolCallId;
                return true;
            }
        }

        bool EndResumedSubagent(string? agentId, string status, string? error = null, SubagentRunReference? attempt = null)
        {
            if (ResumedSubagent(session, agentId) is not { ToolCallId: { } callId } card)
                return false;
            if (UnregisterActiveSubagent(callId) && Volatile.Read(ref runtime.ActiveSubagentExecutionDepth) > 0)
                Interlocked.Decrement(ref runtime.ActiveSubagentExecutionDepth);
            CompleteSubagentStreams(callId);
            Dispatcher.UIThread.Post(() =>
            {
                if (ResumedSubagent(session, agentId) != card
                    || attempt is not null && card.SubagentRun?.Resumes != attempt.Resumes)
                    return;
                SetSubagentStatus(card, status, DateTimeOffset.UtcNow, error);
                card.IsSubagentResumeActive = false;
                StopAbandonedToolCalls(chat, callId);
                RefreshSubagentCard(chat, card);
                QueueSaveChat(chat, saveIndex: false);
                _resumedSubagents.TryRemove((session, agentId!), out _);
            });
            return true;
        }

        async Task RefreshResumedAgentTasksAsync()
        {
            var attempts = _resumedSubagents
                .Where(pair => ReferenceEquals(pair.Key.Session, session))
                .ToDictionary(pair => pair.Key.AgentId, pair => pair.Value.SubagentRun);
            if (attempts.Count == 0 || await TryReadSubagentTasksAsync(session) is not { } tasks)
                return;
            if (!IsAuthoritativeSession())
                return;
            foreach (var task in tasks.OfType<Microsoft.Copilot.Rpc.TaskInfoAgent>())
            {
                if (attempts.TryGetValue(task.Id, out var attempt) && GetTaskStatus(task) is { } status
                    && ResumedSubagent(session, task.Id)?.SubagentRun?.Resumes == attempt?.Resumes)
                    EndResumedSubagent(task.Id, status, task.Error, attempt);
            }
        }

        void SettleDetachedResumedAgents()
        {
            foreach (var pair in _resumedSubagents)
            {
                if (!ReferenceEquals(pair.Key.Session, session) || !_resumedSubagents.TryRemove(pair.Key, out var card))
                    continue;
                SetSubagentStatus(card, "Interrupted", DateTimeOffset.UtcNow);
                card.IsSubagentResumeActive = false;
                StopAbandonedToolCalls(chat, card.ToolCallId);
                RefreshSubagentCard(chat, card);
            }
        }

        var sessionSubscription = session.On<SessionEvent>(evt =>
        {
            if (!_subagentLaunches.TryGetValue(session, out var launch) || !launch.TryHold(evt, HandleSessionEvent))
                HandleSessionEvent(evt);
        });
        _sessionSubs[chat.Id] = new DisposableGroup(
            sessionSubscription,
            assistantStream,
            reasoningStream,
            new ActionDisposable(() =>
            {
                _copilotService.CliProcessExited -= OnCliProcessExited;
                foreach (var key in _resumedSubagents.Keys.Where(key => ReferenceEquals(key.Session, session)))
                    if (_resumedSubagents.TryRemove(key, out var card))
                        card.IsSubagentResumeActive = false;
            }));
        _ = ReconcileOpenCanvasesAsync(session, chat);
        return true;
    }

    internal static bool IsRootAgentEvent(SessionEvent evt)
        => string.IsNullOrEmpty(evt.AgentId);

    /// <summary>Ends the turn. Commands Copilot kept running through a stop outlive it: only its task list
    /// (<see cref="ForgetEndedKeptCommands"/>, when a reply ends or between replies), another stop or the session
    /// ending lets them go.</summary>
    private static void MarkRuntimeTerminal(ChatRuntimeState runtime, string? statusText = null)
        => MarkRuntimeSettled(runtime, statusText, [.. runtime.KeptDetachedShellIds]);

    /// <summary>The session itself ended, so nothing it kept running can be tracked or stopped through it.</summary>
    private static void MarkSessionEnded(ChatRuntimeState runtime)
    {
        runtime.KeptDetachedShellIds.Clear();
        MarkRuntimeTerminal(runtime);
    }

    /// <summary>Ends the turn. Commands Copilot kept running through a stop keep the session active.</summary>
    private static void MarkRuntimeSettled(
        ChatRuntimeState runtime, string? statusText, IReadOnlyCollection<string> keptDetachedShellIds)
    {
        if (runtime.ManualStopRequested || runtime.Chat?.IsPaused == true)
            SetInteractionReceiptStatus(runtime, "Stopped");
        else if (!string.IsNullOrEmpty(statusText))
            SetInteractionReceiptStatus(runtime, "Failed", statusText);
        runtime.PauseGate.CancelWaiters();
        runtime.IsBusy = false;
        runtime.IsStreaming = false;
        runtime.TurnInProgress = false;
        runtime.IsContinuationTurn = false;
        if (runtime.Chat?.IsPaused != true)
            runtime.IsComposerAutopilot = false;
        runtime.KeptDetachedShellIds.Clear();
        runtime.KeptDetachedShellIds.UnionWith(keptDetachedShellIds);
        runtime.HadKeptCommands = runtime.KeptDetachedShellIds.Count > 0;
        runtime.HasPendingBackgroundWork = false;
        runtime.ActiveSubagentExecutionDepth = 0;
        Volatile.Write(ref runtime.AssistantTurnStarted, false);
        runtime.SendQueuedNowWhenTurnStarts = false;
        runtime.ExpectTurnStartUserEcho = false;
        runtime.StatusText = statusText ?? string.Empty;
        runtime.IsSessionActive = runtime.KeptDetachedShellIds.Count > 0;
        if (runtime.Chat is { } chat)
            chat.IsPausePending = chat.IsPaused && runtime.StopOperation is { IsCompleted: false };
    }

    private static void MarkAssistantIdle(ChatRuntimeState runtime)
    {
        runtime.IsStreaming = false;
        runtime.TurnInProgress = false;
        runtime.IsContinuationTurn = false;
        Volatile.Write(ref runtime.AssistantTurnStarted, false);
        runtime.ExpectTurnStartUserEcho = false;
        runtime.StatusText = string.Empty;
        runtime.IsBusy = false;
    }

    private static void MarkSessionBackgroundActive(ChatRuntimeState runtime)
    {
        runtime.HasPendingBackgroundWork = true;
        runtime.IsSessionActive = true;
    }

    internal static void MarkRuntimeCompacting(ChatRuntimeState runtime)
        => MarkRuntimeActive(runtime, Loc.Status_Compacting, isStreaming: false);

    internal static bool FinalizeRuntimeAfterCompaction(ChatRuntimeState runtime)
    {
        var hadActiveWork = runtime.HasActiveWork;
        if (!runtime.TurnInProgress && !ShouldKeepRuntimeBusyUntilSessionIdle(runtime))
        {
            MarkRuntimeTerminal(runtime);
            return hadActiveWork;
        }

        runtime.StatusText = string.Empty;
        return false;
    }

    private void CompleteContextCompactionLifecycle(
        Chat chat,
        ChatRuntimeState runtime,
        bool updateDisplayed)
    {
        var becameIdle = FinalizeRuntimeAfterCompaction(runtime);
        if (updateDisplayed)
            ApplyDisplayedRuntimeState(runtime);
        if (becameIdle)
            ScheduleQueuedBusySendDrain(chat.Id);
    }

    private static void MarkRuntimeActive(
        ChatRuntimeState runtime,
        string? statusText = null,
        bool isStreaming = true,
        bool hasPendingBackgroundWork = false)
    {
        runtime.StatusText = string.IsNullOrWhiteSpace(statusText)
            ? string.IsNullOrWhiteSpace(runtime.StatusText) ? Loc.Status_Thinking : runtime.StatusText
            : statusText;
        runtime.IsStreaming = isStreaming;
        // Presentation-only updates must not end the main assistant turn.
        if (isStreaming)
            runtime.TurnInProgress = true;
        if (hasPendingBackgroundWork)
            runtime.HasPendingBackgroundWork = true;
        runtime.IsBusy = true;
    }

    private void ApplyDisplayedRuntimeState(ChatRuntimeState runtime)
    {
        StatusText = runtime.StatusText;
        IsStreaming = runtime.IsStreaming;
        IsBusy = runtime.IsBusy;
        IsSessionActive = runtime.IsSessionActive;
    }

    private static void MarkRuntimeWaitingForSessionIdle(ChatRuntimeState runtime)
    {
        runtime.IsStreaming = false;
        Volatile.Write(ref runtime.AssistantTurnStarted, false);
        // Only the main turn has ended; background work can still keep the session active.
        runtime.TurnInProgress = false;
        // The turn is over, so its turn-start echo window is closed — clear the skip flag (belt-and-suspenders
        // for the rare case where the turn-start echo never arrived) so it can't leak into the next turn.
        runtime.ExpectTurnStartUserEcho = false;
        // While Copilot keeps commands running through a stop, and until the session settles again after they
        // end, a turn settles at idle as one with background work does, so the turn Copilot starts by itself to
        // report that a command ended finishes as a reply.
        if (ShouldKeepRuntimeBusyUntilSessionIdle(runtime) || runtime.HadKeptCommands)
        {
            MarkRuntimeActive(
                runtime,
                string.IsNullOrWhiteSpace(runtime.StatusText) ? Loc.Status_Thinking : runtime.StatusText,
                isStreaming: false,
                hasPendingBackgroundWork: runtime.HasPendingBackgroundWork);
            return;
        }

        MarkRuntimeTerminal(runtime);
    }

    private static bool ShouldKeepRuntimeBusyUntilSessionIdle(ChatRuntimeState runtime)
        => runtime.IsContinuationTurn
           || runtime.IsComposerAutopilot
           || runtime.PendingSessionUserMessageCount > 0
           || runtime.ActiveToolCount > 0
           || runtime.ActiveSubagentExecutionDepth > 0
           || runtime.HasPendingBackgroundWork;

    private static bool ShouldMarkBackgroundWorkPending(ChatRuntimeState runtime)
        => runtime.IsContinuationTurn
           || runtime.PendingSessionUserMessageCount > 0
           || runtime.ActiveToolCount > 0;

    private string ResolveWorkspaceFileChangedPath(Chat chat, string path)
    {
        var trimmedPath = path.Trim();
        if (Path.IsPathFullyQualified(trimmedPath))
            return trimmedPath;

        return Path.GetFullPath(Path.Combine(GetEffectiveWorkingDirectoryForChat(chat), trimmedPath));
    }

    private string GetEffectiveWorkingDirectoryForChat(Chat chat)
        => ResolveEffectiveWorkingDirectory(chat.ProjectId, chat.WorktreePath);

    private static string BuildWorkspaceFileChangedPayloadJson(
        string filePath,
        WorkspaceFileChangedOperation operation)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("filePath", filePath);
            writer.WriteString("operation", operation.ToString());
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// Cleans up live runtime resources for a chat while preserving its resumable Copilot session data.
    /// </summary>
    public void CleanupSession(Guid chatId)
    {
        _pendingSessionInvalidations.Remove(chatId);
        _pendingSessionReconfigurations.Remove(chatId);
        _staleBackgroundJobPromptChats.Remove(chatId);
        var chat = _dataStore.Data.Chats.FirstOrDefault(c => c.Id == chatId);
        if (chat is not null)
            CancelPendingQuestions(chat);

        ReleaseSessionResources(chatId, cancelActiveRequest: true);
        _runtimeStates.Remove(chatId);
        _pendingWorktreeCreations.Remove(chatId);
        lock (_chatLifecycleEventSync)
        {
            foreach (var key in _publishedTerminalChatEventTurns.Keys
                         .Where(key => key.ChatId == chatId)
                         .ToArray())
            {
                _publishedTerminalChatEventTurns.Remove(key);
            }
        }
        // The chat is gone, so nothing can ever deliver a send that was still deferred for it. Its queued
        // messages were never in its transcript, and it is being deleted, so they are not written into it.
        DiscardWaitingSends(chatId);
        FailQueuedBusySends(chatId);
        RemoveSuggestionTracking(chatId);
        DisposeBrowserService(chatId);
    }

    private void DetachSessionAfterRemoteShutdown(Chat chat, bool wasActive)
    {
        CancelPermissionRequests(chat.Id);
        DisposeSessionSubscription(chat.Id);
        // The session already ended server-side (SessionShutdownEvent), so its host runtime and MCP
        // subprocesses are already reaped — dropping the handle here leaks nothing, and a destroy RPC
        // would just fail. The persisted CopilotSessionId is intentionally kept so a later send can
        // resume once the CLI/server recovers.
        if (_sessionCache.Remove(chat.Id, out var detachedSession))
            ReleaseMcpProxyLease(chat.Id, detachedSession);
        if (wasActive)
            _activeSession = null;

        var runtime = GetOrCreateRuntimeState(chat.Id);
        SettleInterruptedInteractionReceipt(runtime);
        MarkSessionEnded(runtime);
        // The session is gone, so nothing can deliver a deferred send any more.
        FailQueuedBusySends(chat.Id);

        if (CurrentChat?.Id == chat.Id)
        {
            // Resolve any visible "Running in background" card and stop the 1.5s monitor. The card's
            // own 1s elapsed clock ticks independently of the monitor, so merely dropping the session
            // would leave the card counting up forever — CompleteAllBackgroundShellsAndStop flips
            // IsRunningInBackground=false and clears this chat's running-shell map + timer.
            CompleteAllBackgroundShellsAndStop();
            _transcriptBuilder.HideTypingIndicator();
            _transcriptBuilder.CloseCurrentToolGroup();
            _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
            IsBusy = false;
            IsStreaming = false;
            StatusText = string.Empty;
        }
    }

    /// <summary>Called when the CopilotService reconnects (new CLI process).
    /// All cached session objects are from the old process and must be discarded,
    /// but persisted session IDs can still be resumed on the new client.</summary>
    private void OnCopilotReconnected()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ResetAfterCopilotReconnect();
            return;
        }

        Dispatcher.UIThread.Post(ResetAfterCopilotReconnect);
    }

    /// <summary>Handles server-side session deletion by detaching the local session
    /// so the next send creates a fresh one instead of failing on resume.</summary>
    private void OnSessionDeletedRemotely(string sessionId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var chat = _dataStore.Data.Chats.FirstOrDefault(
                c => string.Equals(c.CopilotSessionId, sessionId, StringComparison.Ordinal));
            if (chat is null) return;

            DetachPersistedSession(chat, sessionId);
        });
    }

    private void ResetAfterCopilotReconnect()
    {
        foreach (var chatId in _permissionRequests.Keys.Select(key => key.ChatId).Distinct().ToList())
            CancelPermissionRequests(chatId);
        _retiredPermissionRequests.Clear();
        // ChatSessionStore reset the shared catalog before surfaces receive this reconnect event.
        RefreshCapabilities();

        // Dispose all event subscriptions
        foreach (var sub in _sessionSubs.Values)
            sub.Dispose();
        _sessionSubs.Clear();

        // Clear session cache: every cached session belongs to the old CLI process, so a destroy RPC
        // cannot be delivered. Proxy children are owned by Lumi rather than that CLI process, however,
        // so publish their retirement tasks before dropping the dead session handles.
        foreach (var (chatId, session) in _sessionCache.ToList())
            ReleaseMcpProxyLease(chatId, session);
        foreach (var (chatId, session) in _sessionsPendingResume.ToList())
            ReleaseMcpProxyLease(chatId, session);
        if (CurrentChat is { } activeChat && _activeSession is not null)
            ReleaseMcpProxyLease(activeChat.Id, _activeSession);
        foreach (var session in _mcpProxyLeasesBySession.Keys.ToList())
        {
            var owner = _dataStore.Data.Chats.FirstOrDefault(chat =>
                string.Equals(chat.CopilotSessionId, session.SessionId, StringComparison.Ordinal));
            if (owner is not null)
                ReleaseMcpProxyLease(owner.Id, session);
            else
                DetachMcpProxyLease(session)?.Dispose();
        }
        _sessionCache.Clear();
        _sessionsPendingResume.Clear();
        _activeSession = null;

        // Those sessions can never reconnect, so drop their per-session OAuth chip/login state too
        // (keyed by sessionId, this map would otherwise orphan entries on every reconnect).
        lock (_mcpOAuthLoginLock)
        {
            _mcpOAuthLoginAttempts.Clear();
            _mcpOAuthResolvedMessages.Clear();
        }

        // Cancel any in-flight requests
        foreach (var cts in _ctsSources.Values)
        {
            cts.Cancel();
            cts.Dispose();
        }
        _ctsSources.Clear();
        _modelSelectionSaveCts?.Cancel();
        _modelSelectionSaveCts?.Dispose();
        _modelSelectionSaveCts = null;
        _modelSelectionSyncCts?.Cancel();
        _modelSelectionSyncCts?.Dispose();
        _modelSelectionSyncCts = null;

        // Reset busy state on all runtimes
        foreach (var runtime in _runtimeStates.Values)
        {
            runtime.PendingSessionUserMessageCount = 0;
            runtime.PendingAssistantMessageCount = 0;
            runtime.ActiveToolCount = 0;
            runtime.PendingTurnSequence++;
            runtime.PostToolReconciliationCts?.Cancel();
            runtime.PostToolReconciliationCts?.Dispose();
            runtime.PostToolReconciliationCts = null;
            // Every session died with the old CLI process, so no background shell can still be running;
            // drop each chat's running-shell seed map so a later switch-back does not resurrect a stuck
            // "Running in background" card (RebuildTranscript would otherwise re-seed from it).
            runtime.RunningBackgroundShells.Clear();
            if (runtime.Chat is { } runtimeChat)
                ReconcileInProgressSubagentTools(runtimeChat, "Failed");
            SettleInterruptedInteractionReceipt(runtime);
            MarkSessionEnded(runtime);
        }

        // Resolve any visible running-background card on the current chat and stop the monitor timer
        // (its card clock ticks independently of the session, so it must be flipped off, not just
        // abandoned).
        CompleteAllBackgroundShellsAndStop();

        _inProgressMessages.Clear();

        IsBusy = false;
        IsStreaming = false;
        StatusText = "";
    }

    private ChatRuntimeState GetOrCreateRuntimeState(Guid chatId)
    {
        if (!_runtimeStates.TryGetValue(chatId, out var runtime))
        {
            var chat = _dataStore.Data.Chats.Find(c => c.Id == chatId);
            var hasExactContextUsage = chat?.HasExactContextUsage == true;
            var contextCurrentTokens = hasExactContextUsage
                ? NormalizeExactContextCurrentTokens(
                    chat?.ContextCurrentTokens ?? 0,
                    chat?.ContextTokenLimit ?? 0)
                : 0;
            if (chat is not null && chat.ContextCurrentTokens != contextCurrentTokens)
            {
                chat.ContextCurrentTokens = contextCurrentTokens;
                chat.HasExactContextUsage = hasExactContextUsage;
                _dataStore.MarkChatChanged(chat);
            }

            runtime = new ChatRuntimeState
            {
                Chat = chat,
                TotalInputTokens = chat?.TotalInputTokens ?? 0,
                TotalOutputTokens = chat?.TotalOutputTokens ?? 0,
                ContextCurrentTokens = contextCurrentTokens,
                HasExactContextUsage = hasExactContextUsage,
                ContextTokenLimit = chat?.ContextTokenLimit ?? 0,
                ContextTokenLimitModelId = chat is null ? null : ResolveSelectedModelForChat(chat),
                ContextTokenLimitTier = chat is null
                    ? null
                    : ResolveSelectedContextWindowTierForChat(chat, ResolveSelectedModelForChat(chat)),
            };
            if (chat is not null)
                ApplyKnownContextTokenLimit(chat, runtime, ResolveSelectedModelForChat(chat), updateDisplayed: false);
            _runtimeStates[chatId] = runtime;
            TrackChatPauseGate(runtime);
        }
        return runtime;
    }
}
