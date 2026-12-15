using System.Diagnostics;
using Lumi.Models;
using Lumi.Services;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    private static bool IsUnsettledSubagent(ChatMessage message)
        => message.ToolStatus is "InProgress" or "Idle" or "Interrupted" or "Unknown"
            && message.ToolCallId is { Length: > 0 }
            && message.ToolName is { } name && ToolDisplayHelper.IsSubagentTool(name)
            && SubagentPayload.Parse(message.Content, withDetail: false).Run is not { IsHistoricalCopy: true };

    private static bool CanReconcileSubagent(Chat chat, ChatMessage message)
        => IsUnsettledSubagent(message) && (chat.ForkedFromChatId is null
            || SubagentPayload.Parse(message.Content, withDetail: false).Run is not null);

    private bool MarkUnownedTailSubagentsUnverified(Chat chat)
    {
        if (_sessionCache.ContainsKey(chat.Id) || OwnsLiveChat(chat.Id))
            return false;

        var changed = false;
        // Do this before the composer can start another turn: its generic cleanup must not
        // settle a run that this session has never owned while the log check is still pending.
        foreach (var message in chat.Messages)
        {
            if (message.ToolStatus is not ("InProgress" or "Idle") || !CanReconcileSubagent(chat, message))
                continue;
            message.ToolStatus = "Unknown";
            changed = true;
        }
        return changed;
    }

    private async Task ReconcileOpenedSubagentsAsync(Chat chat, int generation, CopilotSession? session,
        string? sessionId, IReadOnlyList<ChatMessage> tail, IReadOnlyList<ChatMessage> history, CancellationToken ct)
    {
        var candidates = tail.Concat(history)
            .Where(message => CanReconcileSubagent(chat, message))
            .ToArray();
        if (candidates.Length == 0)
            return;

        var runs = await Task.Run(() => SubagentRecovery.FindOnOpenAsync(chat, candidates, sessionId, ct), ct);
        var tasks = session is null ? null : await TryReadSubagentTasksAsync(session, ct);
        if (!StillOnChat())
            return;

        var changed = false;
        foreach (var candidate in candidates)
        {
            if (!StillOnChat())
                break;
            if (!IsUnsettledSubagent(candidate))
                continue;
            var callId = candidate.ToolCallId!;
            var run = runs.GetValueOrDefault(callId);
            var reference = SubagentPayload.Parse(candidate.Content, withDetail: false).Run;
            var owner = reference?.SessionId ?? run?.SessionId;
            var task = StillOnSession() && (owner is null || owner == session?.SessionId)
                ? FindAgentTask(tasks, callId, reference, run)
                : null;
            var storedStatus = candidate.ToolStatus;
            var taskStatus = GetTaskStatus(task);
            if (taskStatus == "InProgress" && storedStatus == "InProgress")
                continue;

            var status = taskStatus ?? run?.Status ?? "Unknown";
            if (storedStatus == status && status is "Interrupted" or "Idle" or "Unknown")
                continue;
            if (storedStatus == "Interrupted" && status == "Unknown")
                continue;
            var hasTerminalLog = task is null && run?.Status is ("Completed" or "Failed" or "Stopped");

            // Live state can change while the file/registry is read. An unconfirmed outcome
            // is not a reason to settle a card this runtime may currently own.
            if (!CanApply())
                continue;

            IReadOnlyList<ChatMessage> messages;
            try
            {
                messages = await _dataStore.ReadChatToolDescendantsAsync(chat, callId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            if (!StillOnChat())
                break;
            if (!CanApply())
                continue;
            messages = messages.Select(message => _dataStore.FindAttachedHistoryMessage(chat, message.StorageSeq) ?? message).ToList();
            if (messages.FirstOrDefault(message => message.Id == candidate.Id) is not { } card)
                continue;
            if (!IsUnsettledSubagent(card) || card.ToolStatus != storedStatus)
            {
                CopyRecoverySummary(card, candidate);
                RefreshSubagentCard(chat, card);
                continue;
            }
            if (SubagentPayload.Parse(card.Content, withDetail: false).Run != reference)
                continue;

            var end = task?.CompletedAt ?? task?.IdleSince ?? run?.EndedAt;
            SetSubagentStatus(card, status, end, task?.Error ?? run?.Error);
            if (owner is not null && reference is null)
            {
                var recovered = new SubagentRunReference(owner, task?.Id ?? run?.AgentId, task?.ToolCallId ?? callId);
                card.Content = recovered.InPayload(card.Content);
            }
            var edited = new List<ChatMessage> { card };
            foreach (var child in messages)
            {
                if (status is "Unknown" or "Idle" or "InProgress"
                    || child.ParentToolCallId != callId || child.ToolStatus != "InProgress"
                    || child.ToolName is { } tool && ToolDisplayHelper.IsSubagentTool(tool))
                    continue;
                SetSubagentStatus(child, "Stopped", end);
                edited.Add(child);
                Messages.LastOrDefault(vm => ReferenceEquals(vm.Message, child))?.NotifyToolStatusChanged();
            }

            _dataStore.AttachHistoryMessages(chat, edited);
            if (_storedRunMessages is { } stored && ReferenceEquals(stored.Chat, chat)
                && stored.ToolCallId == callId)
                _storedRunMessages = (chat, callId, messages.Select(message => new ChatMessageViewModel(message)).ToList());
            CopyRecoverySummary(card, candidate);
            RefreshSubagentCard(chat, card, edited.Skip(1));
            changed = true;

            bool CanApply() => hasTerminalLog || !IsExternalSendReserved(chat.Id) && StillOnSession()
                && (task is not null || !(OwnsLiveChat(chat.Id) && (owner is null || owner == chat.CopilotSessionId)));
        }

        if (changed)
            QueueSaveChat(chat, saveIndex: false);

        bool StillOnChat() => !ct.IsCancellationRequested && generation == _workspaceHistoryGeneration
            && ReferenceEquals(CurrentChat, chat);
        bool StillOnSession() => chat.CopilotSessionId == sessionId
            && ReferenceEquals(_sessionCache.GetValueOrDefault(chat.Id), session);
    }

    private static void CopyRecoverySummary(ChatMessage card, ChatMessage summary)
    {
        if (ReferenceEquals(card, summary))
            return;
        summary.ToolStatus = card.ToolStatus;
        summary.ToolDurationMs = card.ToolDurationMs;
        summary.ToolOutput = card.ToolOutput;
        if (SubagentPayload.Parse(card.Content, withDetail: false).Run is { } run)
            summary.Content = run.InPayload(summary.Content);
    }

    private static async Task<IList<TaskInfo>?> TryReadSubagentTasksAsync(CopilotSession session, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await CopilotSessionTasks.ListAsync(session, timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException
            or System.Text.Json.JsonException or RemoteRpcException)
        {
            ct.ThrowIfCancellationRequested();
            Trace.TraceWarning("[Agents] Could not read the live task registry: {0}", ex.Message);
            return null;
        }
    }

    private static TaskInfoAgent? FindAgentTask(IEnumerable<TaskInfo>? tasks, string callId,
        SubagentRunReference? reference, SubagentRecovery.Run? run)
    {
        var agentId = reference?.AgentId ?? run?.AgentId;
        var nativeCallId = reference?.ToolCallId ?? callId;
        return tasks?.OfType<TaskInfoAgent>().FirstOrDefault(task =>
            agentId is not null ? task.Id == agentId : task.ToolCallId == nativeCallId);
    }

    private static string? GetTaskStatus(TaskInfoAgent? task) => task?.Status.Value switch
    {
        "running" => "InProgress",
        "idle" => "Idle",
        "completed" => "Completed",
        "failed" => "Failed",
        "cancelled" => "Stopped",
        _ => null,
    };

    private static void SetSubagentStatus(ChatMessage message, string status, DateTimeOffset? endedAt = null, string? error = null)
    {
        message.ToolStatus = status;
        if (endedAt is { } end)
            message.MarkToolFinished(end);
        if (error is not null)
            message.ToolOutput = error;
    }

    private void RefreshSubagentCard(Chat chat, ChatMessage message, IEnumerable<ChatMessage>? settledSteps = null)
    {
        if (!ReferenceEquals(CurrentChat, chat) || message.ToolCallId is not { } callId)
            return;
        var vm = Messages.LastOrDefault(vm => ReferenceEquals(vm.Message, message));
        vm?.NotifyToolStatusChanged();
        var indexRun = _transcriptBuilder.FindSubagentRun(callId)
            ?? HistorySubagentRuns.FirstOrDefault(run => run.ToolCallId == callId);
        var inlineRun = IsStoredHistoryMessage(chat, message)
            ? _history.FindBuiltSubagentRun(message.StorageSeq, callId)
            : null;
        var selected = SelectedSubagentRun?.ToolCallId == callId ? SelectedSubagentRun : null;
        if (indexRun is not null)
            Refresh(indexRun);
        if (inlineRun is not null && !ReferenceEquals(inlineRun, indexRun))
            Refresh(inlineRun);
        if (selected is not null && !ReferenceEquals(selected, indexRun) && !ReferenceEquals(selected, inlineRun))
            Refresh(selected);
        RefreshSubagentRunState();

        void Refresh(SubagentToolCallItem run)
        {
            if (settledSteps is not null)
                foreach (var step in settledSteps)
                    TranscriptBuilder.RefreshSubagentStepStatus(run, step);
            _transcriptBuilder.RefreshSubagentStatus(run, message, includeDetail: ReferenceEquals(selected, run));
        }
    }
}
