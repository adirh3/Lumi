using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

/// <summary>
/// Honest UI for background shells. When the agent launches an <c>async</c> shell and ends its turn,
/// the SDK reports the <em>tool call</em> as completed within a fraction of a second while the OS
/// process keeps running — and the session stays non-idle until it finishes. Without special handling
/// the terminal card reads "Completed" and the composer shows a generic "Generating…" spinner, so a
/// long-lived process looks either finished or stuck.
///
/// This monitor keeps the picture truthful: it polls the authoritative Tasks API for the displayed
/// chat's session, marks the matching terminal card as "Running in background" (live pulse + elapsed
/// clock), streams the live output tail onto the card, and replaces the bottom status line with a
/// specific "Running in background · elapsed" readout. The same task snapshot supplies the activity
/// list — commands, agents and client-owned tasks, each with what it is doing right now — and links
/// each agent to its run so the list can open it. Cards resolve when their shell finishes.
/// </summary>
public partial class ChatViewModel
{
    internal Task RefreshBackgroundActivityAsync()
    {
        if (_isDisposed || !IsSessionActive)
            return Task.CompletedTask;

        EnsureBackgroundShellMonitorRunning();
        return PollBackgroundShellsAsync();
    }

    private void ResetBackgroundActivityItems()
    {
        if (RunningSessionActivities.Count > 0)
        {
            RunningSessionActivities.Clear();
            OnPropertyChanged(nameof(HasRunningSessionActivities));
        }

        BackgroundActivityNotice = Loc.Get("Chat_BackgroundActivityLoading");
    }

    internal void ApplyBackgroundActivitySnapshot(IEnumerable<TaskInfo> tasks, DateTimeOffset now)
    {
        SyncRunningSessionActivities(BuildBackgroundActivityItems(tasks, now));

        // Re-linked on every snapshot: a run can appear after its task does, and a transcript rebuild
        // replaces every run instance.
        foreach (var item in RunningSessionActivities)
        {
            if (item.Kind == SessionActivityKind.Agent)
            {
                var callId = _activeSession is { } session
                    ? ResumedSubagent(session, item.Id)?.ToolCallId ?? item.ToolCallId
                    : item.ToolCallId;
                item.Run = _transcriptBuilder.FindSubagentRun(callId)
                    ?? HistorySubagentRuns.FirstOrDefault(run => run.ToolCallId == callId);
            }
        }

        var kept = CurrentChat is { } chat && _runtimeStates.TryGetValue(chat.Id, out var runtime)
            ? runtime.KeptDetachedShellIds
            : null;
        BackgroundActivityNotice = RunningSessionActivities.Count == 0
            ? Loc.Get("Chat_BackgroundActivityEmpty")
            // Says why a command is still listed after Stop.
            : kept is { Count: > 0 } && RunningSessionActivities.Any(item => kept.Contains(item.Id))
                ? Loc.Chat_BackgroundCommandsKept
                : null;
    }

    /// <summary>Patches the list to the snapshot's tasks and order, keeping each task's row instance.</summary>
    private void SyncRunningSessionActivities(IReadOnlyList<SessionActivityItem> snapshot)
    {
        var items = RunningSessionActivities;
        var hadItems = items.Count > 0;
        var wanted = new HashSet<string>(snapshot.Select(item => item.Id), StringComparer.Ordinal);
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(items[i].Id))
                items.RemoveAt(i);
        }

        for (var i = 0; i < snapshot.Count; i++)
        {
            var next = snapshot[i];
            var existing = -1;
            for (var j = i; j < items.Count; j++)
            {
                if (string.Equals(items[j].Id, next.Id, StringComparison.Ordinal))
                {
                    existing = j;
                    break;
                }
            }

            if (existing < 0)
            {
                items.Insert(i, next);
                continue;
            }

            if (existing != i)
                items.Move(existing, i);
            items[i].UpdateFrom(next);
        }

        if (hadItems != items.Count > 0)
            OnPropertyChanged(nameof(HasRunningSessionActivities));
    }

    private SessionActivityItem? FindSessionActivity(string id)
        => RunningSessionActivities.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    internal static IReadOnlyList<SessionActivityItem> BuildBackgroundActivityItems(
        IEnumerable<TaskInfo> tasks,
        DateTimeOffset now)
    {
        return tasks.Select(task => task switch
        {
            TaskInfoShell shell when IsRunningBackgroundShell(shell) => CreateCommandActivity(shell, now),
            TaskInfoAgent agent when agent.Status == Microsoft.Copilot.Rpc.TaskStatus.Running => CreateAgentActivity(agent, now),
            TaskInfoClient client when client.Status == TaskClientStatus.Running => CreateClientActivity(client, now),
            _ => null
        }).OfType<SessionActivityItem>().ToArray();
    }

    private static SessionActivityItem CreateCommandActivity(TaskInfoShell shell, DateTimeOffset now)
    {
        var kind = Loc.Get("Chat_BackgroundCommand");
        var command = TrimmedOrNull(shell.Command);
        var title = TrimmedOrNull(shell.Description) ?? command ?? kind;
        return new SessionActivityItem(shell.Id, SessionActivityKind.Command)
        {
            Title = title,
            Owner = kind,
            Detail = command is not null && command != title ? command : "",
            StartedAt = ClampActivityStart(shell.StartedAt, now),
        };
    }

    private static SessionActivityItem CreateAgentActivity(TaskInfoAgent agent, DateTimeOffset now)
    {
        var owner = TrimmedOrNull(agent.DisplayName) ?? TrimmedOrNull(agent.AgentType) ?? Loc.Get("Chat_BackgroundAgent");
        return new SessionActivityItem(agent.Id, SessionActivityKind.Agent)
        {
            ToolCallId = TrimmedOrNull(agent.ToolCallId),
            Title = TrimmedOrNull(agent.Description) ?? owner,
            Owner = owner,
            Detail = FormatModelDisplay(TrimmedOrNull(agent.ResolvedModel) ?? TrimmedOrNull(agent.Model)) ?? "",
            StartedAt = ClampActivityStart(agent.ActiveStartedAt ?? agent.StartedAt, now),
        };
    }

    private static SessionActivityItem CreateClientActivity(TaskInfoClient client, DateTimeOffset now)
    {
        var kind = Loc.Get("Chat_BackgroundTask");
        var description = TrimmedOrNull(client.Description);
        var title = TrimmedOrNull(client.DisplayName) ?? description ?? kind;
        return new SessionActivityItem(client.Id, SessionActivityKind.Task)
        {
            Title = title,
            Owner = kind,
            Detail = description is not null && description != title ? description : "",
            StartedAt = ClampActivityStart(client.ActiveStartedAt ?? client.StartedAt, now),
        };
    }

    private static string? TrimmedOrNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A start reported slightly ahead of this clock reads as just started, never negative.</summary>
    private static DateTimeOffset ClampActivityStart(DateTimeOffset startedAt, DateTimeOffset now)
        => startedAt > now ? now : startedAt;

    /// <summary>Cancels the session's running tasks and returns the detached commands Copilot kept running.</summary>
    private static async Task<IReadOnlyList<TaskInfoShell>> StopRemainingSessionTasksAsync(
        CopilotSession session, ChatRuntimeState runtime, bool confirmStopped = false)
    {
        // session.abort stops the agent loop, but doesn't stop running shells.
        var kept = new List<TaskInfoShell>();
        var tasks = await CopilotSessionTasks.ListAsync(session);
        foreach (var id in tasks.Select(GetRunningTaskId).OfType<string>())
        {
            MarkSessionBackgroundActive(runtime);
            var result = await session.Rpc.Tasks.CancelAsync(id);
            if (!result.Cancelled)
            {
                // A task can finish between listing it and cancellation.
                var remaining = (await CopilotSessionTasks.ListAsync(session))
                    .FirstOrDefault(task => GetRunningTaskId(task) == id);
                // Once Copilot has aborted a running turn, it refuses to cancel a detached shell. That
                // process runs on its own by design, so it keeps running instead of failing the stop.
                if (remaining is TaskInfoShell shell && shell.AttachmentMode == TaskShellInfoAttachmentMode.Detached)
                    kept.Add(shell);
                else if (remaining is not null)
                    throw new InvalidOperationException(Loc.Get(nameof(Loc.Chat_BackgroundStopFailed), id));
            }
        }

        if (confirmStopped)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((await CopilotSessionTasks.ListAsync(session, timeout.Token))
                   .Any(task => GetRunningTaskId(task) is { } id && kept.All(shell => shell.Id != id)))
                await Task.Delay(100, timeout.Token);
        }

        return kept;

        static string? GetRunningTaskId(TaskInfo task) => task switch
        {
            TaskInfoShell shell when shell.Status == Microsoft.Copilot.Rpc.TaskStatus.Running => shell.Id,
            TaskInfoAgent agent when agent.Status == Microsoft.Copilot.Rpc.TaskStatus.Running => agent.Id,
            TaskInfoClient client when client.Status == TaskClientStatus.Running => client.Id,
            _ => null
        };
    }

    /// <summary>
    /// Once a reply has ended, asks Copilot's task list whether the commands it kept running through a stop
    /// still run, and lets the session go once none does. A reply ending doesn't end them, and this never
    /// holds up the reply or the queued sends.
    /// </summary>
    private async Task CheckKeptCommandsAsync(Chat chat, ChatRuntimeState runtime, CopilotSession session)
    {
        if (runtime.KeptDetachedShellIds.Count == 0)
            return;

        // The list speaks only for the commands kept when it was read: a stop meanwhile can keep another.
        string[] checkedIds = [.. runtime.KeptDetachedShellIds];
        IList<TaskInfo> tasks;
        try
        {
            tasks = await CopilotSessionTasks.ListAsync(session);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"[Chat] Could not check the commands Copilot kept for {chat.Id}: {ex.Message}");
            return;
        }

        if (_isDisposed || runtime.IsStopping
            || !_sessionCache.TryGetValue(chat.Id, out var cached) || !ReferenceEquals(cached, session)
            || !_runtimeStates.TryGetValue(chat.Id, out var current) || !ReferenceEquals(current, runtime)
            || !ForgetEndedKeptCommands(runtime, checkedIds, tasks))
            return;

        if (CurrentChat?.Id == chat.Id)
        {
            CompleteAllBackgroundShellsAndStop();
            ApplyDisplayedRuntimeState(runtime);
        }
    }

    /// <summary>
    /// Forgets the kept commands in <paramref name="checkedIds"/>, those kept when the task list was read, that the
    /// list no longer shows running, and lets the session go once none is kept and no reply or background work holds
    /// it. A command kept after the read began isn't one the list can speak for. True when it let the session go.
    /// </summary>
    private static bool ForgetEndedKeptCommands(
        ChatRuntimeState runtime, IReadOnlyCollection<string> checkedIds, IEnumerable<TaskInfo> tasks)
    {
        var running = tasks.OfType<TaskInfoShell>()
            .Where(shell => shell.Status == Microsoft.Copilot.Rpc.TaskStatus.Running)
            .Select(shell => shell.Id)
            .ToHashSet(StringComparer.Ordinal);
        runtime.KeptDetachedShellIds.RemoveWhere(id => checkedIds.Contains(id) && !running.Contains(id));
        // A turn that started meanwhile checks again at its own idle.
        if (runtime.KeptDetachedShellIds.Count > 0 || runtime.HasActiveTurnWork || runtime.HasPendingBackgroundWork)
            return false;

        runtime.IsSessionActive = false;
        return true;
    }

    private static readonly TimeSpan BackgroundShellPollInterval = TimeSpan.FromMilliseconds(1500);

    /// <summary>Shared empty map for <see cref="RebuildTranscript"/> when there is no current chat.</summary>
    private static readonly IReadOnlyDictionary<string, DateTimeOffset> EmptyRunningBackgroundShells =
        new Dictionary<string, DateTimeOffset>(0);

    private DispatcherTimer? _backgroundShellMonitor;
    private bool _backgroundShellPollInFlight;
    private int _backgroundShellPollGeneration;

    internal IReadOnlySet<string> GetRunningBackgroundShellIds(Guid chatId) =>
        _runtimeStates.TryGetValue(chatId, out var runtime)
            ? new HashSet<string>(runtime.RunningBackgroundShells.Keys, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>True while a command Copilot refused to stop keeps the chat's session active.</summary>
    internal bool KeepsDetachedCommands(Guid chatId)
        => _runtimeStates.TryGetValue(chatId, out var runtime) && runtime.KeptDetachedShellIds.Count > 0;

    /// <summary>Removes each kept command's newest launch from <paramref name="launches"/>, matching it by
    /// command text as the monitor matches a shell to its card.</summary>
    private static void ExcludeKeptShellLaunches(
        Chat chat, IEnumerable<TaskInfoShell> keptShells, Dictionary<string, DateTimeOffset> launches)
    {
        foreach (var command in keptShells.Select(shell => shell.Command?.Trim()).OfType<string>())
        {
            var launch = chat.Messages.LastOrDefault(message => message.ToolCallId is { } id
                && launches.ContainsKey(id)
                && ToolDisplayHelper.ExtractJsonField(message.Content, "command")?.Trim() == command);
            if (launch?.ToolCallId is { } toolCallId)
                launches.Remove(toolCallId);
        }
    }

    /// <summary>Terminal cards (keyed by root tool-call id) whose async shell may still be running.</summary>
    private readonly Dictionary<string, TrackedBackgroundShell> _trackedBackgroundShells = new();

    private sealed class TrackedBackgroundShell
    {
        public required string RootToolCallId { get; init; }
        public DateTime StartedUtc { get; init; } = DateTime.UtcNow;

        /// <summary>Authoritative Tasks-API shell identity, pinned on first correlation so identical-command
        /// siblings can never swap cards on a later poll. Null until the monitor first observes the shell.</summary>
        public string? ShellId { get; set; }
    }

    /// <summary>Detects, from a powershell tool call's raw arguments, whether it launches a shell that
    /// keeps running after the call returns (<c>mode: async|background</c>, or <c>detach/background:true</c>).
    /// Best-effort and flicker-free; the Tasks-API monitor is the authority and backfills any misses.</summary>
    private static bool LooksLikeBackgroundShellArgs(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var root = doc.RootElement;

            if (root.TryGetProperty("mode", out var mode)
                && mode.ValueKind == JsonValueKind.String)
            {
                var value = mode.GetString();
                if (string.Equals(value, "async", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "background", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            if (root.TryGetProperty("detach", out var detach) && detach.ValueKind == JsonValueKind.True)
                return true;

            if (root.TryGetProperty("background", out var background) && background.ValueKind == JsonValueKind.True)
                return true;

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Immediately marks a terminal card as running-in-background (flicker-free, synchronous)
    /// and starts the live monitor. Called from the tool-complete handler for a detected async shell.</summary>
    private void TrackBackgroundShell(string rootToolCallId)
    {
        if (string.IsNullOrEmpty(rootToolCallId))
            return;

        if (!_trackedBackgroundShells.TryGetValue(rootToolCallId, out var tracked))
        {
            tracked = new TrackedBackgroundShell { RootToolCallId = rootToolCallId };
            _trackedBackgroundShells[rootToolCallId] = tracked;
        }

        var startedUtc = new DateTimeOffset(tracked.StartedUtc);
        RememberRunningBackgroundShell(rootToolCallId, startedUtc);
        _transcriptBuilder.SetTerminalRunningInBackground(rootToolCallId, true, startedUtc: startedUtc);
        EnsureBackgroundShellMonitorRunning();
    }

    /// <summary>Records a running background shell on the owning chat's persisted runtime state so a
    /// transcript rebuild (chat switch, virtualization) can recreate the terminal card already-running
    /// with a stable elapsed clock, instead of it flashing "finished" or folding into a summary.</summary>
    private void RememberRunningBackgroundShell(string rootToolCallId, DateTimeOffset startedUtc)
    {
        if (CurrentChat is { } chat)
            GetOrCreateRuntimeState(chat.Id).RunningBackgroundShells[rootToolCallId] = startedUtc;
    }

    private void ForgetRunningBackgroundShell(string rootToolCallId)
    {
        if (CurrentChat is { } chat)
            GetOrCreateRuntimeState(chat.Id).RunningBackgroundShells.Remove(rootToolCallId);
    }

    private void EnsureBackgroundShellMonitorRunning()
    {
        _backgroundShellMonitor ??= CreateBackgroundShellMonitor();
        if (!_backgroundShellMonitor.IsEnabled)
            _backgroundShellMonitor.Start();
    }

    private DispatcherTimer CreateBackgroundShellMonitor()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = BackgroundShellPollInterval,
        };
        timer.Tick += (_, _) => _ = PollBackgroundShellsAsync();
        return timer;
    }

    private void StopBackgroundShellMonitor()
    {
        _backgroundShellMonitor?.Stop();
        _backgroundShellPollGeneration++;
    }

    /// <summary>Called on session-idle for the displayed chat: all background work has drained, so any
    /// remaining background cards are finished. Resolves them and stops polling.</summary>
    private void CompleteAllBackgroundShellsAndStop()
    {
        foreach (var tracked in _trackedBackgroundShells.Values.ToList())
            CompleteBackgroundShell(tracked);

        _trackedBackgroundShells.Clear();
        if (CurrentChat is { } chat)
            GetOrCreateRuntimeState(chat.Id).RunningBackgroundShells.Clear();
        StopBackgroundShellMonitor();
        ResetBackgroundActivityItems();
    }

    private void CompleteBackgroundShell(TrackedBackgroundShell tracked)
    {
        _trackedBackgroundShells.Remove(tracked.RootToolCallId);
        ForgetRunningBackgroundShell(tracked.RootToolCallId);
        var durationMs = Math.Max(0, (DateTime.UtcNow - tracked.StartedUtc).TotalMilliseconds);

        // The shell outlived its tool call, so the Tasks-API lifetime — not the launch call — is the
        // command's real duration. Persist it so a rebuild shows the same number instead of falling
        // back to the misleadingly short launch time.
        var toolMsg = CurrentChat?.Messages.LastOrDefault(m => m.ToolCallId == tracked.RootToolCallId);
        if (toolMsg is not null)
        {
            toolMsg.ToolStartedAt = new DateTimeOffset(tracked.StartedUtc);
            toolMsg.ToolDurationMs = durationMs;
            Messages.LastOrDefault(message =>
                    message.Message.ToolCallId == tracked.RootToolCallId)
                ?.NotifyToolDetailsChanged();
        }

        _transcriptBuilder.SetTerminalRunningInBackground(tracked.RootToolCallId, false, durationMs);
    }

    private async Task PollBackgroundShellsAsync()
    {
        if (_isDisposed || _backgroundShellPollInFlight)
            return;

        _backgroundShellPollInFlight = true;
        try
        {
            var session = _activeSession;
            var chat = CurrentChat;
            if (session is null || chat is null || !IsSessionActive)
            {
                // No active session to poll (chat switch mid-flight, remote shutdown, or CLI reconnect
                // nulled it). Stop the timer unconditionally — it is always re-armed by
                // EnsureBackgroundShellMonitorRunning when new async work appears (TrackBackgroundShell,
                // a background-tasks-changed event, or switching back to a chat with pending work), so
                // stopping here just avoids a timer firing forever against a dead session.
                StopBackgroundShellMonitor();
                return;
            }

            var generation = _backgroundShellPollGeneration;
            // Stop can leave the same chat and session handle in place for the next turn.
            bool PollStillApplies() => !_isDisposed && generation == _backgroundShellPollGeneration
                && IsSessionActive && ReferenceEquals(_activeSession, session) && CurrentChat?.Id == chat.Id;

            // The kept commands this list can speak for: a stop meanwhile can keep one it never saw.
            string[] keptAtRead = [.. GetOrCreateRuntimeState(chat.Id).KeptDetachedShellIds];
            IList<TaskInfo> tasks;
            try
            {
                tasks = await CopilotSessionTasks.ListAsync(session);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"[Chat] Could not refresh session activity: {ex.Message}");
                if (PollStillApplies())
                    BackgroundActivityNotice = Loc.Get("Chat_BackgroundActivityUnavailable");
                return;
            }

            // The chat may have been switched (or the session torn down) while the RPC was in flight;
            // if so the shared transcript builder now reflects a different chat, so abandon this stale
            // poll rather than marking another chat's cards from this chat's shell list.
            if (!PollStillApplies())
                return;

            var runtime = GetOrCreateRuntimeState(chat.Id);
            // A stop that kept a command after this list was read overtook it: the list would show that command
            // ended, so the next poll shows the chat instead.
            if (runtime.KeptDetachedShellIds.Any(id => !keptAtRead.Contains(id)))
                return;
            // Between replies the list also shows when the commands Copilot kept through a stop end, including
            // after the check at a reply's end couldn't read it. Only the chat's own session can say so: while
            // another chat's session is set up, _activeSession can briefly be that one.
            if (runtime.KeptDetachedShellIds.Count > 0 && !runtime.HasActiveTurnWork
                && _sessionCache.TryGetValue(chat.Id, out var chatSession) && ReferenceEquals(chatSession, session)
                && ForgetEndedKeptCommands(runtime, keptAtRead, tasks))
            {
                CompleteAllBackgroundShellsAndStop();
                ApplyDisplayedRuntimeState(runtime);
                return;
            }

            ApplyBackgroundActivitySnapshot(tasks, DateTimeOffset.UtcNow);
            var runningShells = tasks.OfType<TaskInfoShell>().Where(IsRunningBackgroundShell).ToList();

            // Map each still-running shell to a DISTINCT terminal card. First observation correlates by
            // command text (excluding cards already claimed this poll, so N identical-command shells map
            // to N cards); the matched shell id is then pinned so later polls re-bind by authoritative
            // shell identity and identical-command siblings can never swap cards when one finishes.
            var claimedToolCallIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var shell in runningShells)
            {
                // A chat switch during a previous iteration's await resets the shared transcript builder
                // and tracked-shell map to a different chat; abandon rather than binding this chat's
                // shells onto another chat's cards. The next tick re-polls the now-current chat.
                if (!PollStillApplies())
                    return;

                var command = shell.Command?.Trim() ?? string.Empty;

                // Prefer the pinned shell id for a shell we've already mapped; fall back to command
                // correlation on first observation, then pin the id below.
                string? toolCallId = null;
                if (!string.IsNullOrEmpty(shell.Id))
                    toolCallId = _trackedBackgroundShells.Values
                        .FirstOrDefault(t => t.ShellId == shell.Id)?.RootToolCallId;
                toolCallId ??= _transcriptBuilder.FindTerminalToolCallIdByCommand(command, claimedToolCallIds);

                if (toolCallId is not null)
                {
                    claimedToolCallIds.Add(toolCallId);

                    if (!_trackedBackgroundShells.TryGetValue(toolCallId, out var tracked))
                    {
                        tracked = new TrackedBackgroundShell
                        {
                            RootToolCallId = toolCallId,
                            StartedUtc = shell.StartedAt.UtcDateTime,
                        };
                        _trackedBackgroundShells[toolCallId] = tracked;
                    }
                    tracked.ShellId = shell.Id;

                    RememberRunningBackgroundShell(toolCallId, shell.StartedAt);
                    _transcriptBuilder.SetTerminalRunningInBackground(toolCallId, true, startedUtc: shell.StartedAt);
                }

                // One progress read feeds both the shell's activity row and its terminal card.
                var progress = await TryGetTaskProgressAsync(session, shell.Id);
                if (!PollStillApplies())
                    return;

                FindSessionActivity(shell.Id)?.ApplyProgress(progress);
                if (toolCallId is not null
                    && progress is TaskProgressShell { RecentOutput: { } recentOutput }
                    && !string.IsNullOrWhiteSpace(recentOutput))
                {
                    var output = recentOutput.TrimEnd();
                    ApplyTerminalOutputAndNotify(chat, toolCallId, output, replaceExistingOutput: true);
                    _transcriptBuilder.UpdateTerminalOutput(toolCallId, output, true);
                }
            }

            // Agents and client-owned tasks report what they are doing through the same progress API. A
            // linked agent's row is its run, which session events already keep live.
            foreach (var item in RunningSessionActivities.Where(item => !item.IsCommand && !item.HasRun).ToList())
            {
                var progress = await TryGetTaskProgressAsync(session, item.Id);
                if (!PollStillApplies())
                    return;

                item.ApplyProgress(progress);
            }

            // The final per-task await may also have spanned a chat switch; re-check before mutating
            // completion / status state so a stale poll cannot complete or restyle another chat's cards.
            if (!PollStillApplies())
                return;

            // Any tracked shell whose card was not re-observed running this poll has finished. Keying on
            // the claimed tool-call ids (not command text) means an identical-command sibling that is
            // still running no longer keeps a finished card marked "running".
            foreach (var tracked in _trackedBackgroundShells.Values.ToList())
            {
                if (!claimedToolCallIds.Contains(tracked.RootToolCallId))
                    CompleteBackgroundShell(tracked);
            }

            UpdateBackgroundStatusLine(chat.Id);

            if (_trackedBackgroundShells.Count == 0 && !HasRunningSessionActivities && !runtime.HasPendingBackgroundWork
                && runtime.KeptDetachedShellIds.Count == 0)
                StopBackgroundShellMonitor();
        }
        finally
        {
            _backgroundShellPollInFlight = false;
        }
    }

    private static bool IsRunningBackgroundShell(TaskInfoShell shell)
        => shell.Status == Microsoft.Copilot.Rpc.TaskStatus.Running
           && shell.ExecutionMode is { } mode
           && mode == TaskExecutionMode.Background;

    /// <summary>
    /// Best-effort live progress: a transient failure returns null so rows and cards keep their last
    /// known state instead of blanking between polls.
    /// </summary>
    private static async Task<TaskProgress?> TryGetTaskProgressAsync(CopilotSession session, string taskId)
    {
        try
        {
            return await CopilotSessionTasks.GetProgressAsync(session, taskId);
        }
        catch
        {
            return null;
        }
    }

    private void ApplyTerminalOutputAndNotify(
        Chat chat,
        string toolCallId,
        string output,
        bool replaceExistingOutput)
    {
        var toolMessage = chat.Messages.LastOrDefault(message => message.ToolCallId == toolCallId);
        var previous = toolMessage?.ToolOutput;
        ToolDisplayHelper.ApplyTerminalOutput(
            chat,
            toolCallId,
            output,
            replaceExistingOutput);
        if (toolMessage is not null
            && !string.Equals(previous, toolMessage.ToolOutput, StringComparison.Ordinal))
        {
            Messages.LastOrDefault(message => ReferenceEquals(message.Message, toolMessage))
                ?.NotifyToolDetailsChanged();
        }
    }

    /// <summary>Background lifetime is shown independently of the assistant's typing status.</summary>
    private void UpdateBackgroundStatusLine(Guid chatId)
    {
        if (CurrentChat?.Id != chatId)
            return;

        BackgroundActivityText = RunningSessionActivities.Count == 0
            ? Loc.Get("Chat_BackgroundActivity")
            : string.Format(
                Loc.Status_BackgroundRunning,
                FormatCompactElapsed(DateTimeOffset.UtcNow - RunningSessionActivities.Min(static item => item.StartedAt)));
    }

    /// <summary>Compact, human-friendly elapsed readout: "8s", "1m 04s", "1h 12m".</summary>
    private static string FormatCompactElapsed(TimeSpan elapsed)
    {
        var totalSeconds = (long)Math.Max(0, Math.Floor(elapsed.TotalSeconds));

        if (totalSeconds < 60)
            return Loc.Get(nameof(Loc.Chat_DurationSeconds), totalSeconds);

        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;

        if (minutes < 60)
            return Loc.Get(nameof(Loc.Chat_ElapsedMinutesSeconds), minutes, seconds);

        var hours = minutes / 60;
        minutes %= 60;
        return Loc.Get(nameof(Loc.Chat_ElapsedHoursMinutes), hours, minutes);
    }
}
