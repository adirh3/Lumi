using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.Services.EmbeddedApps;
using Lumi.Services.ImageGeneration;
using Lumi.UI;
using StrataTheme.Controls;

using ChatMessage = Lumi.Models.ChatMessage;
using RpcMcpServer = Microsoft.Copilot.Rpc.McpServer;

namespace Lumi.ViewModels;

public partial class ChatViewModel : ObservableObject, IDisposable, IFollowUps
{
    // Agentic turns write many progress updates; 200 messages reach two earlier exchanges in 99% of real turns (40 did in 77%).
    private const int SuggestionEarlierMessagesScanned = 200;
    private static readonly HttpClient McpDiagnosticsHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private static readonly bool TranscriptDiagnosticsEnabled = Debugger.IsAttached
        || string.Equals(Environment.GetEnvironmentVariable("LUMI_TRANSCRIPT_DEBUG"), "1", StringComparison.Ordinal);

    /// <summary>
    /// Tracks <c>sessionId|serverName</c> pairs we've already started an interactive OAuth login for,
    /// so the startup status poll and repeated live status events don't relaunch the browser for the
    /// same server. Removed when the server connects, so a later status change can retry; kept while a
    /// sign-in runs and after a genuine sign-in failure, to avoid hammering a failing endpoint. Purged on
    /// session teardown so dead sessions don't accumulate entries.
    /// </summary>
    private readonly HashSet<string> _mcpOAuthLoginAttempts = new(StringComparer.Ordinal);
    private readonly object _mcpOAuthLoginLock = new();
    private readonly object _externalSendReservationLock = new();
    private readonly Dictionary<Guid, ExternalSendReservationState> _externalSendReservations = [];
    private readonly object _chatLifecycleEventSync = new();
    private readonly Dictionary<(Guid ChatId, string EventType), long> _publishedTerminalChatEventTurns = [];

    /// <summary>
    /// The resolved OAuth issue per <c>sessionId|serverName</c> once a login attempt has produced an
    /// outcome (browser or Microsoft sign-in window opened, or sign-in couldn't start). Repeated
    /// <c>NeedsAuth</c> status events re-assert this instead of downgrading the chip back to the
    /// generic "needs sign-in" reason.
    /// Guarded by <see cref="_mcpOAuthLoginLock"/>; cleared when the server connects.
    /// </summary>
    private readonly Dictionary<string, McpConnectorIssue> _mcpOAuthResolvedMessages = new(StringComparer.Ordinal);

    /// <summary>
    /// Configured MCP servers for the active session of each chat, captured so live
    /// <c>mcp_server_status_changed</c> events can build a meaningful error message and tell each
    /// server's transport apart (stdio servers never use OAuth).
    /// </summary>
    private readonly ConcurrentDictionary<Guid, IReadOnlyDictionary<string, McpServerConfig>> _activeMcpConfigs = new();
    /// <summary>
    /// The connector each runtime namespace was built from, captured with the session. A local connector
    /// reaches the runtime as HTTP when Fast Connector Initialization proxies it, so its failures are
    /// explained from this definition rather than from the transport.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, IReadOnlyDictionary<string, Lumi.Models.McpServer>> _activeMcpDefinitions = new();
    /// <summary>Latest runtime status reported for each MCP server in each chat.</summary>
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, McpServerStatus>> _activeMcpStatuses = new();
    /// <summary>Maps CAPI-safe runtime namespaces back to user-visible MCP server names.</summary>
    private readonly ConcurrentDictionary<Guid, IReadOnlyDictionary<string, string>> _activeMcpDisplayNames = new();
    /// <summary>
    /// How each connector Copilot loads itself connects (stdio, http or sse), captured with the session:
    /// Lumi has neither a definition nor a config for those, so this is how their failures are explained.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, IReadOnlyDictionary<string, string>> _activeMcpTransports = new();

    /// <summary>
    /// How long the first prompt waits for remote MCP servers to connect. Without it the first turn is
    /// dispatched while they are still <c>not_configured</c> and the model gets none of their tools.
    /// Warm proxy connections normally settle immediately, while a legitimate cold start such as a
    /// project MCP launched through <c>dotnet run</c> can take around 40 seconds.
    /// </summary>
    private static readonly TimeSpan NativeMcpSettleBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProxyMcpSettleBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan McpSettlePollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// How long a message waits for the user to finish a connector sign-in that opened for it — the five
    /// minutes the runtime itself gives a Microsoft sign-in window. The typing indicator offers to send
    /// without it sooner.
    /// </summary>
    internal static readonly TimeSpan McpSignInWaitLimit = TimeSpan.FromMinutes(5);

    /// <summary>The connector sign-in each chat's message is waiting for, while the user finishes it.</summary>
    private readonly ConcurrentDictionary<Guid, McpSignInWait> _mcpSignInWaits = new();

    /// <summary>A message held while the user signs in to a connector. Skipping it sends the message now.</summary>
    private sealed class McpSignInWait
    {
        private int _skipped;

        public bool IsSkipped => Volatile.Read(ref _skipped) != 0;

        public void Skip() => Interlocked.Exchange(ref _skipped, 1);

        /// <summary>UI thread only: the status shown while waiting, and the one it replaced.</summary>
        public string? StatusText { get; set; }
        public string? PreviousStatus { get; set; }
    }

    /// <summary>
    /// How long an MCP-backed session create/resume may run before Lumi requests cancellation.
    /// StreamJsonRpc cancellation is cooperative, so this is a cancellation threshold rather than
    /// a guaranteed wall-clock bound.
    /// </summary>
    internal static readonly TimeSpan McpSessionSetupTimeout = TimeSpan.FromSeconds(180);

    /// <summary>
    /// True for statuses a server can still leave on its own. <c>NotConfigured</c> is what a remote
    /// server reports before its transport is up; treating it as final is what let the first prompt
    /// go out with no remote tools.
    /// </summary>
    internal static bool IsMcpStatusSettling(McpServerStatus status)
        => status == McpServerStatus.Pending
           || status == McpServerStatus.NotConfigured
           || string.Equals(status.Value, "starting", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<string> GetUnsettledMcpServerNames(
        IEnumerable<string> configuredServerNames,
        IReadOnlyDictionary<string, McpServerStatus> observedStatuses)
    {
        ArgumentNullException.ThrowIfNull(configuredServerNames);
        ArgumentNullException.ThrowIfNull(observedStatuses);

        return configuredServerNames
            .Where(serverName => !observedStatuses.TryGetValue(serverName, out var status)
                                 || IsMcpStatusSettling(status))
            .ToList();
    }

    /// <summary>
    /// True when any configured server is remote. Only remote servers connect asynchronously over the
    /// network and authenticate; stdio servers are local processes, ready once the session exists.
    /// <see cref="GitHubMcpWebSearchBootstrap"/> adds a remote server to most sessions, so this is
    /// usually true — it exists to keep genuinely stdio-only sessions off the waiting path.
    /// </summary>
    internal static bool HasRemoteMcpServers(IReadOnlyDictionary<string, McpServerConfig>? configuredServers)
        => configuredServers is not null
            && configuredServers.Values.Any(config => config is McpHttpServerConfig);

    internal static TimeSpan ResolveMcpSessionSetupTimeout(bool usesProxy)
        // A cold proxy still has to start its stdio backends within the overall setup budget.
        => McpSessionSetupTimeout;

    internal static TimeSpan ResolveMcpSettleBudget(bool usesProxy)
        => usesProxy ? ProxyMcpSettleBudget : NativeMcpSettleBudget;

    /// <summary>One poll's decision: which servers changed status, and whether to keep waiting.</summary>
    internal readonly record struct McpSettleEvaluation(
        IReadOnlyList<RpcMcpServer> ToHandle,
        bool KeepWaiting);

    /// <summary>
    /// The settle loop's decision as a pure function of one poll and what was already handled, so every
    /// ordering — including a server reporting <c>needs-auth</c> and <c>connected</c> a millisecond
    /// apart — is unit-testable.
    /// </summary>
    /// <param name="handledStatuses">Last status each server was handled at, so a chip isn't re-posted.</param>
    /// <param name="handedOff">Servers we stopped waiting for: they need the user, or sign-in failed.</param>
    internal static McpSettleEvaluation EvaluateMcpSettle(
        IEnumerable<RpcMcpServer> servers,
        IReadOnlyDictionary<string, McpServerStatus> handledStatuses,
        IReadOnlySet<string> handedOff)
    {
        List<RpcMcpServer> toHandle = [];
        var keepWaiting = false;

        foreach (var server in servers)
        {
            // Nothing this loop does will move a handed-off server: consent is pending in the browser,
            // or sign-in couldn't be started at all.
            if (handedOff.Contains(server.Name))
                continue;

            var isSettling = IsMcpStatusSettling(server.Status);

            // React once per status change so repeated polls don't re-post the same chip.
            if (!isSettling
                && (!handledStatuses.TryGetValue(server.Name, out var previous) || previous != server.Status))
            {
                toHandle.Add(server);
            }

            // A server signing in with a cached token reconnects without any user step, so keep waiting
            // for it rather than sending the first prompt without its tools.
            if (isSettling || server.Status == McpServerStatus.NeedsAuth)
                keepWaiting = true;
        }

        return new McpSettleEvaluation(toHandle, keepWaiting);
    }

    internal static void RecordMcpStatusHandlingResult(
        RpcMcpServer server,
        bool stopWaiting,
        IDictionary<string, McpServerStatus> handledStatuses,
        ISet<string> handedOff)
    {
        if (stopWaiting)
            handedOff.Add(server.Name);

        if (server.Status == McpServerStatus.NeedsAuth && !stopWaiting)
            handledStatuses.Remove(server.Name);
        else
            handledStatuses[server.Name] = server.Status;
    }

    /// <summary>
    /// The handed-off connectors whose sign-in is open in front of the user, in the browser or a Microsoft
    /// sign-in window. A message can wait for them: unlike a sign-in that couldn't start, the user is about
    /// to finish it. One that has just signed in still counts while it reconnects, so its tools are there.
    /// </summary>
    /// <param name="resolvedSignIn">The outcome recorded for a connector's sign-in, if any.</param>
    internal static IReadOnlyList<string> SelectMcpSignInsAwaitingUser(
        IEnumerable<RpcMcpServer> servers,
        IReadOnlySet<string> handedOff,
        Func<string, McpConnectorIssueKind?> resolvedSignIn)
        => servers
            .Where(server => handedOff.Contains(server.Name)
                             && (server.Status == McpServerStatus.NeedsAuth || IsMcpStatusSettling(server.Status))
                             && resolvedSignIn(server.Name) == McpConnectorIssueKind.SignInOpened)
            .Select(server => server.Name)
            .ToList();

    /// <summary>
    /// Starts the post-creation MCP status check. Sessions with remote servers await it so the first
    /// prompt is dispatched only once those servers have signed in and registered their tools; stdio-only
    /// sessions keep the previous fire-and-forget behaviour.
    /// </summary>
    private Task BeginMcpServerStatusCheckAsync(
        IAgentSession session,
        Guid chatId,
        IReadOnlyDictionary<string, McpServerConfig> configuredServers,
        bool usesProxy,
        bool holdForSignIn,
        CancellationToken ct)
    {
        var skip = new CancellationTokenSource();
        var check = CheckMcpServerStatusAsync(session, chatId, configuredServers, usesProxy, holdForSignIn, skip.Token, ct);
        _ = ShowMcpStartupActionAsync(session, chatId, check, skip, ct);
        return HasRemoteMcpServers(configuredServers) ? check : Task.CompletedTask;
    }

    /// <summary>
    /// Polls MCP server status until every server settles or the budget expires, surfacing a chip per
    /// status change and driving OAuth as soon as a remote server needs it. A server that can only move
    /// with the user's help stops being waited for and reconnects via the live status event.
    /// Polling beats waiting on <c>mcp_server_status_changed</c> here: the first <c>ListAsync</c> returns
    /// within milliseconds of the event, and reading the list can't miss an event fired before we
    /// subscribed or misread two events raised in the same millisecond.
    /// </summary>
    /// <returns>True if the budget expired while the runtime might still be loading connectors.</returns>
    private async Task<bool> CheckMcpServerStatusAsync(
        IAgentSession session,
        Guid chatId,
        IReadOnlyDictionary<string, McpServerConfig> configuredServers,
        bool usesProxy,
        bool holdForSignIn,
        CancellationToken skip,
        CancellationToken ct)
    {
        var observedStatuses = _activeMcpStatuses.GetOrAdd(
            chatId,
            static _ => new ConcurrentDictionary<string, McpServerStatus>(StringComparer.OrdinalIgnoreCase));
        var handledStatuses = new Dictionary<string, McpServerStatus>(StringComparer.OrdinalIgnoreCase);
        var handedOff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A message waits for the user to sign in only where they can see its typing indicator, which
        // offers to send without it.
        holdForSignIn = holdForSignIn
            && Dispatcher.UIThread.CheckAccess()
            && IsChatOnScreen(chatId);
        McpSignInWait? signInWait = null;
        var signInWaitStatus = "";

        // The budget has to cap the whole check, not just the sleeps: a status handler can probe a failed
        // HTTP endpoint and ListAsync can stall, and this now runs before the user's first message.
        using var settleCts = CancellationTokenSource.CreateLinkedTokenSource(ct, skip);
        var settleBudget = ResolveMcpSettleBudget(usesProxy);
        settleCts.CancelAfter(settleBudget);
        var settleCt = settleCts.Token;

        try
        {
            while (true)
            {
                var mcpList = await session.ListMcpServersAsync(settleCt).ConfigureAwait(false);

                // An empty list means the runtime hasn't registered the servers we configured yet —
                // the same "not ready" state as not_configured, so keep waiting.
                var servers = mcpList?.Servers is { Count: > 0 } reported ? reported : null;
                if (servers is not null)
                {
                    foreach (var server in servers)
                        observedStatuses[server.Name] = server.Status;
                }

                var evaluation = servers is not null
                    ? EvaluateMcpSettle(servers, handledStatuses, handedOff)
                    : new McpSettleEvaluation([], KeepWaiting: true);

                foreach (var server in evaluation.ToHandle)
                {
                    settleCt.ThrowIfCancellationRequested();
                    var stopWaiting = await HandleMcpServerStatusAsync(
                        session, chatId, server.Name, server.Status, server.Error, settleCt).ConfigureAwait(false);
                    RecordMcpStatusHandlingResult(server, stopWaiting, handledStatuses, handedOff);
                }

                // Handing a server off changes who we're still waiting for, so settle the wait decision
                // against the updated set rather than the pre-handling snapshot.
                if (servers is not null && evaluation.ToHandle.Count > 0)
                    evaluation = EvaluateMcpSettle(servers, handledStatuses, handedOff);

                var awaitingSignIn = holdForSignIn && servers is not null
                    ? SelectMcpSignInsAwaitingUser(servers, handedOff, name => ResolveMcpOAuthIssueKind(session, name))
                    : [];
                if (awaitingSignIn.Count > 0 && signInWait is null)
                {
                    // The sign-in is in front of the user, so give them the time to finish it.
                    signInWait = new McpSignInWait();
                    _mcpSignInWaits[chatId] = signInWait;
                    signInWaitStatus = "";
                    settleCts.CancelAfter(McpSignInWaitLimit);
                }

                if (signInWait is not null && (awaitingSignIn.Count == 0 || signInWait.IsSkipped))
                {
                    // Signed in, the sign-in ended without it, or the user chose to send without it.
                    // Whatever is still starting gets the usual budget rather than the user's time, and a
                    // skipped sign-in doesn't hold the message again.
                    if (signInWait.IsSkipped)
                        holdForSignIn = false;
                    EndMcpSignInWait(chatId, signInWait);
                    signInWait = null;
                    settleCts.CancelAfter(settleBudget);
                }

                if (signInWait is not null)
                {
                    var status = string.Format(
                        Loc.Status_WaitingForConnectorSignIn,
                        string.Join(", ", awaitingSignIn.Select(name => ResolveMcpDisplayName(chatId, name))));
                    if (!string.Equals(status, signInWaitStatus, StringComparison.Ordinal))
                    {
                        signInWaitStatus = status;
                        var wait = signInWait;
                        Dispatcher.UIThread.Post(() => ShowMcpSignInWait(chatId, wait, status));
                    }
                }
                else if (!evaluation.KeepWaiting)
                {
                    return false;
                }

                await Task.Delay(McpSettlePollInterval, settleCt).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !skip.IsCancellationRequested)
        {
            var timedOutServers = GetUnsettledMcpServerNames(configuredServers.Keys, observedStatuses);
            Debug.WriteLine(
                $"[MCP] Startup settle timed out for chat {chatId}: {string.Join(", ", timedOutServers)}");
            Dispatcher.UIThread.Post(() =>
            {
                if (CachedSession(chatId) is not { } currentSession
                    || !ReferenceEquals(currentSession, session))
                {
                    return;
                }

                foreach (var serverName in timedOutServers)
                {
                    if (IsMcpSkipped(chatId, serverName)
                        || observedStatuses.TryGetValue(serverName, out var latestStatus) && !IsMcpStatusSettling(latestStatus))
                    {
                        continue;
                    }

                    var displayName = ResolveMcpDisplayName(chatId, serverName);
                    SetMcpChipError(
                        chatId,
                        serverName,
                        McpConnectorIssues.StillStarting(
                            displayName,
                            settleBudget,
                            ResolveMcpConfig(chatId, serverName),
                            ResolveMcpDefinition(chatId, serverName)));
                }
            });
            return true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException)
        {
            Debug.WriteLine($"[MCP] Startup status check failed for chat {chatId}: {ex.Message}");
        }
        catch (Exception ex) when (string.Equals(
                                      ex.GetType().FullName,
                                      "Microsoft.Copilot.RemoteRpcException",
                                      StringComparison.Ordinal))
        {
            Debug.WriteLine($"[MCP] Startup status RPC failed for chat {chatId}: {ex.Message}");
        }
        finally
        {
            if (signInWait is not null)
                EndMcpSignInWait(chatId, signInWait);
        }
        return false;
    }

    /// <summary>Shows that the chat's message is waiting for the user to sign in, with the way to skip it.</summary>
    private void ShowMcpSignInWait(Guid chatId, McpSignInWait wait, string status)
    {
        // The wait may have ended, or been skipped, before this ran.
        if (!_mcpSignInWaits.TryGetValue(chatId, out var current)
            || !ReferenceEquals(current, wait)
            || wait.IsSkipped
            || !_runtimeStates.TryGetValue(chatId, out var runtime))
        {
            return;
        }

        wait.PreviousStatus ??= runtime.StatusText;
        wait.StatusText = status;
        runtime.StatusText = status;
        if (CurrentChat?.Id == chatId)
            StatusText = status;
        ApplyMcpWaitAction();
    }

    /// <summary>Ends a sign-in wait, putting back the status it replaced unless something newer took over.</summary>
    private void EndMcpSignInWait(Guid chatId, McpSignInWait wait)
    {
        _mcpSignInWaits.TryRemove(new KeyValuePair<Guid, McpSignInWait>(chatId, wait));
        Dispatcher.UIThread.Post(() =>
        {
            if (wait.StatusText is { } shown
                && wait.PreviousStatus is { } previous
                && _runtimeStates.TryGetValue(chatId, out var runtime)
                && string.Equals(runtime.StatusText, shown, StringComparison.Ordinal))
            {
                runtime.StatusText = previous;
                if (CurrentChat?.Id == chatId)
                    StatusText = previous;
            }

            ApplyMcpWaitAction();
        });
    }

    private void ApplyMcpWaitAction()
    {
        var signingIn = CurrentChat is { } chat
            && _mcpSignInWaits.TryGetValue(chat.Id, out var wait)
            && wait.StatusText is not null
            && !wait.IsSkipped;
        if (signingIn)
            _transcriptBuilder.SetTypingIndicatorAction(Loc.Chat_SendWithoutSignIn, SendWithoutSignInCommand);
        else
            _transcriptBuilder.SetTypingIndicatorAction(Loc.Chat_SkipRemainingConnectors, SkipConnectorStartupCommand);
        OnPropertyChanged(nameof(SkipConnectorStartupCommand));
    }

    /// <summary>Sends the waiting message now, without the connector the user hasn't signed in to.</summary>
    [RelayCommand]
    private void SendWithoutSignIn()
    {
        if (CurrentChat is { } chat && _mcpSignInWaits.TryGetValue(chat.Id, out var wait))
            wait.Skip();
        ApplyMcpWaitAction();
    }

    /// <summary>
    /// Reacts to a single MCP server's status: refreshes its composer chip and, when a remote server
    /// needs OAuth, starts the interactive login once per session+server. Safe to call from both the
    /// startup status poll and live <c>mcp_server_status_changed</c> events.
    /// </summary>
    /// <returns><c>true</c> when the settle loop should stop waiting for this server to connect on its own.</returns>
    private async Task<bool> HandleMcpServerStatusAsync(
        IAgentSession session,
        Guid chatId,
        string serverName,
        McpServerStatus status,
        string? error,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serverName))
            return false;

        var observedStatuses = _activeMcpStatuses.GetOrAdd(
            chatId,
            static _ => new ConcurrentDictionary<string, McpServerStatus>(StringComparer.OrdinalIgnoreCase));
        observedStatuses[serverName] = status;

        McpServerConfig? config = ResolveMcpConfig(chatId, serverName);
        var definition = ResolveMcpDefinition(chatId, serverName);
        var displayName = ResolveMcpDisplayName(chatId, serverName);

        if (status == McpServerStatus.Connected)
        {
            // A server that recovered — including after the user completed OAuth — drops its error chip
            // and forgets the prior login attempt so a later token expiry can re-drive sign-in.
            var connectedKey = McpOAuthKey(session, serverName);
            lock (_mcpOAuthLoginLock)
            {
                _mcpOAuthLoginAttempts.Remove(connectedKey);
                _mcpOAuthResolvedMessages.Remove(connectedKey);
            }
            Dispatcher.UIThread.Post(() => ClearMcpChipError(chatId, serverName));
            return false;
        }

        if (status != McpServerStatus.NeedsAuth && status != McpServerStatus.Failed)
            return false;

        var issue = await DescribeMcpStatusAsync(
            status, error ?? "", config, definition, ResolveMcpTransport(chatId, serverName), ct).ConfigureAwait(false);

        if (status == McpServerStatus.NeedsAuth)
        {
            // Don't let a repeated NeedsAuth event downgrade a richer, already-resolved issue
            // (e.g. revert "finish signing in in your browser" back to the generic "needs sign-in").
            lock (_mcpOAuthLoginLock)
            {
                if (_mcpOAuthResolvedMessages.TryGetValue(McpOAuthKey(session, serverName), out var resolved))
                    issue = resolved;
            }
        }

        Dispatcher.UIThread.Post(() => SetMcpChipError(chatId, serverName, issue));

        if (status == McpServerStatus.NeedsAuth)
            return await TryInitiateMcpOAuthLoginAsync(session, chatId, serverName, config, issue, ct).ConfigureAwait(false);

        return false;
    }

    /// <summary>
    /// Starts the interactive MCP OAuth login for a remote server at most once per session+server.
    /// Opening the browser is delegated to <see cref="CopilotService.StartMcpOAuthLoginAsync"/>; when a
    /// cached token already authenticates the server the runtime reconnects silently and reports
    /// completion via a later status event that clears the chip.
    /// </summary>
    /// <remarks>
    /// The sign-in runs to its end whoever stops waiting for it. A Microsoft Entra connector signs in in a
    /// Windows sign-in window and the runtime answers only once the user is done there; cancelling the
    /// request would make the runtime discard a sign-in the user may still be finishing. Stop or the settle
    /// budget only ends this caller's wait, and the login reports its own outcome.
    /// </remarks>
    /// <returns>
    /// <c>true</c> when this server will not reach <c>Connected</c> on its own — interactive consent is
    /// pending in the browser or the Microsoft sign-in window, or sign-in couldn't be started — so the
    /// settle loop must stop waiting for it. <c>false</c> only when a silent reconnect is genuinely still expected.
    /// </returns>
    private async Task<bool> TryInitiateMcpOAuthLoginAsync(
        IAgentSession session,
        Guid chatId,
        string serverName,
        McpServerConfig? config,
        McpConnectorIssue pending,
        CancellationToken ct)
    {
        // stdio servers don't authenticate over OAuth; only remote (and unknown) servers can. Nothing
        // will move this one, so don't hold the first prompt waiting for it.
        if (config is McpStdioServerConfig)
            return true;

        // Don't pop a browser for a chat the user has navigated away from — and since nobody is going
        // to drive this sign-in, don't keep waiting on it either.
        if (CurrentChat?.Id != chatId || _activeSession != session)
            return true;

        var displayName = ResolveMcpDisplayName(chatId, serverName);
        var key = McpOAuthKey(session, serverName);
        lock (_mcpOAuthLoginLock)
        {
            if (!_mcpOAuthLoginAttempts.Add(key))
            {
                // The live status event beat us to this server — the two paths fire within milliseconds
                // of each other. Report *its* outcome: a resolved chip means the browser or sign-in window
                // is up or sign-in failed, and anything else means the attempt is still in flight and worth
                // waiting for.
                return _mcpOAuthResolvedMessages.ContainsKey(key);
            }
        }

        var windowShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var login = RunMcpOAuthLoginAsync(session, chatId, serverName, key, pending, displayName, windowShown);
        try
        {
            var first = await Task.WhenAny(login, windowShown.Task).WaitAsync(ct).ConfigureAwait(false);
            return first != login || await login.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped, or the settle budget ran out, while sign-in was starting. The login carries on and
            // shows its own outcome; only this wait ends.
            return true;
        }
    }

    /// <summary>Runs one MCP OAuth login to its end and shows how it went on the connector's chip.</summary>
    /// <returns><c>false</c> when the server is expected to reconnect on its own; otherwise <c>true</c>.</returns>
    private async Task<bool> RunMcpOAuthLoginAsync(
        IAgentSession session,
        Guid chatId,
        string serverName,
        string key,
        McpConnectorIssue pending,
        string displayName,
        TaskCompletionSource windowShown)
    {
        try
        {
            var authorizationUrl = await session
                .StartMcpOAuthLoginAsync(
                    serverName,
                    signInWindowShown: () =>
                    {
                        var opened = McpConnectorIssues.SignInWindowOpened(pending, BuildMcpOAuthWindowOpenedMessage(displayName));
                        ResolveMcpOAuthChip(chatId, serverName, key, opened);
                        windowShown.TrySetResult();
                    })
                .ConfigureAwait(false);

            // A non-empty URL means the runtime opened the browser for interactive consent. An empty URL
            // means no browser was needed — a cached token was reused, or the Microsoft sign-in window
            // finished — and a later Connected event clears the chip.
            if (!string.IsNullOrWhiteSpace(authorizationUrl))
            {
                var opened = McpConnectorIssues.SignInOpened(pending, BuildMcpOAuthOpenedMessage(displayName));
                ResolveMcpOAuthChip(chatId, serverName, key, opened);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            // Sign-in couldn't be started or finished — e.g. the server's identity provider doesn't support
            // dynamic client registration, or the Microsoft sign-in was cancelled. Report it honestly and keep
            // the attempt recorded so we don't hammer a failing endpoint on every status event; a later
            // session retries cleanly.
            var failed = McpConnectorIssues.SignInFailed(
                pending,
                BuildMcpOAuthFailureMessage(displayName, DescribeMcpOAuthLoginFailure(ex)),
                ex);
            ResolveMcpOAuthChip(chatId, serverName, key, failed);
            return true;
        }
    }

    internal static string BuildMcpOAuthOpenedMessage(string displayName)
        => Loc.Get(nameof(Loc.Connector_SignInBrowserOpenedMessage), displayName);

    internal static string BuildMcpOAuthWindowOpenedMessage(string displayName)
        => Loc.Get(nameof(Loc.Connector_SignInWindowOpenedMessage), displayName);

    internal static string BuildMcpOAuthFailureMessage(string displayName, string failure)
        => Loc.Get(nameof(Loc.Connector_SignInFailedMessage), displayName, failure);

    /// <summary>
    /// Records the final OAuth issue for a session+server and shows it, so later repeated
    /// <c>NeedsAuth</c> status events re-assert it rather than reverting to the generic pending reason.
    /// A sign-in can end minutes after it started; once the server connected or its session was torn
    /// down, the attempt is forgotten and its outcome is stale, so it is dropped.
    /// </summary>
    private void ResolveMcpOAuthChip(Guid chatId, string serverName, string key, McpConnectorIssue issue)
    {
        lock (_mcpOAuthLoginLock)
        {
            if (!_mcpOAuthLoginAttempts.Contains(key))
                return;
            _mcpOAuthResolvedMessages[key] = issue;
        }
        Dispatcher.UIThread.Post(() => SetMcpChipError(chatId, serverName, issue));
    }

    private static string McpOAuthKey(IAgentSession session, string serverName)
        => $"{session.SessionId}|{serverName}";

    /// <summary>How the session's sign-in to a connector went, once an attempt has an outcome.</summary>
    private McpConnectorIssueKind? ResolveMcpOAuthIssueKind(IAgentSession session, string serverName)
    {
        lock (_mcpOAuthLoginLock)
        {
            return _mcpOAuthResolvedMessages.TryGetValue(McpOAuthKey(session, serverName), out var issue)
                ? issue.Kind
                : null;
        }
    }

    /// <summary>
    /// Releases the per-session OAuth chip/login bookkeeping for a chat's current session when that
    /// session is torn down, so servers that never reached <c>Connected</c> (dismissed browser, failed
    /// sign-in, navigate-away) don't leak <c>sessionId|serverName</c> entries for the app's lifetime.
    /// </summary>
    private void ForgetMcpOAuthState(Guid chatId)
    {
        if (CachedSession(chatId) is not { } session)
            return;

        var prefix = $"{session.SessionId}|";
        lock (_mcpOAuthLoginLock)
        {
            _mcpOAuthLoginAttempts.RemoveWhere(k => k.StartsWith(prefix, StringComparison.Ordinal));
            if (_mcpOAuthResolvedMessages.Count > 0)
            {
                var stale = _mcpOAuthResolvedMessages.Keys
                    .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                    .ToList();
                foreach (var staleKey in stale)
                    _mcpOAuthResolvedMessages.Remove(staleKey);
            }
        }
    }

    /// <summary>Extracts a short, user-facing reason from an MCP OAuth login failure.</summary>
    private static string DescribeMcpOAuthLoginFailure(Exception ex)
    {
        var message = ex.Message ?? string.Empty;
        const string marker = "message: ";
        var index = message.LastIndexOf(marker, StringComparison.Ordinal);
        if (index >= 0)
            message = message[(index + marker.Length)..];
        message = message.Trim();
        return string.IsNullOrEmpty(message) ? ex.GetType().Name : message;
    }

    private string ResolveMcpDisplayName(Guid chatId, string serverName)
        => _activeMcpDisplayNames.TryGetValue(chatId, out var displayNames)
           && displayNames.TryGetValue(serverName, out var displayName)
            ? displayName
            : serverName;

    private McpServerConfig? ResolveMcpConfig(Guid chatId, string serverName)
        => _activeMcpConfigs.TryGetValue(chatId, out var configured)
           && configured.TryGetValue(serverName, out var config)
            ? config
            : null;

    private Lumi.Models.McpServer? ResolveMcpDefinition(Guid chatId, string serverName)
        => _activeMcpDefinitions.TryGetValue(chatId, out var definitions)
           && definitions.TryGetValue(serverName, out var definition)
            ? definition
            : null;

    private string? ResolveMcpTransport(Guid chatId, string serverName)
        => _activeMcpTransports.TryGetValue(chatId, out var transports)
           && transports.TryGetValue(serverName, out var transport)
            ? transport
            : null;

    /// <summary>
    /// The connectors a session plan supplies, keyed by runtime namespace. Lumi's own connectors win over
    /// discovered ones of the same name, exactly as they do when the plan is built.
    /// </summary>
    private Dictionary<string, Lumi.Models.McpServer> ResolveMcpDefinitions(McpSessionPlan plan, CapabilitySnapshot capabilities)
    {
        var definitions = new Dictionary<string, Lumi.Models.McpServer>(StringComparer.OrdinalIgnoreCase);
        foreach (var (displayName, runtimeKey) in plan.RuntimeKeysByName ?? new Dictionary<string, string>())
        {
            var definition = _dataStore.Data.McpServers.LastOrDefault(
                                 server => server.IsEnabled && NameComparer.Equals(server.Name, displayName))
                             ?? capabilities.FindMcpServer(displayName)?.McpDefinition;
            if (definition is not null)
                definitions[runtimeKey] = definition;
        }

        return definitions;
    }

    /// <summary>
    /// Explains a connector's status in plain words, keeping the complete technical error as details.
    /// A failing loopback HTTP connector is asked directly, which is often the only way to learn its status code.
    /// </summary>
    internal static async Task<McpConnectorIssue> DescribeMcpStatusAsync(
        McpServerStatus status,
        string rawError,
        McpServerConfig? config,
        Lumi.Models.McpServer? definition,
        string? transport,
        CancellationToken ct)
    {
        McpEndpointProbe? probe = null;
        if (status != McpServerStatus.NeedsAuth
            && config is McpHttpServerConfig remote
            && McpConnectorIssues.IsRemote(config, definition) == true
            && ShouldProbeHttpMcpEndpoint(remote.Url))
        {
            probe = await ProbeHttpMcpEndpointAsync(remote, ct).ConfigureAwait(false);
        }

        return McpConnectorIssues.Describe(status, rawError, config, definition, probe, transport);
    }

    private static async Task<McpEndpointProbe?> ProbeHttpMcpEndpointAsync(McpHttpServerConfig remote, CancellationToken ct)
    {
        if (!Uri.TryCreate(remote.Url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(
                    """
                    {"jsonrpc":"2.0","id":"lumi-diagnostic","method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"lumi-diagnostic","version":"1"}}}
                    """,
                    Encoding.UTF8,
                    "application/json")
            };

            // Diagnostic probes intentionally omit configured auth headers. The SDK
            // already made the real MCP connection attempt; this probe is only for
            // safe loopback endpoint/status discovery.

            using var response = await McpDiagnosticsHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var body = await ReadHttpDiagnosticBodyAsync(response, ct).ConfigureAwait(false);
            return new McpEndpointProbe(remote.Url, (int)response.StatusCode, response.ReasonPhrase, body, Failure: null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new McpEndpointProbe(remote.Url, StatusCode: null, ReasonPhrase: null, Body: null, Failure: ex.Message);
        }
    }

    private static bool ShouldProbeHttpMcpEndpoint(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.IsLoopback;
    }

    private static async Task<string?> ReadHttpDiagnosticBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType)
                && !mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                && !mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                && !mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }

    private void SetSessionSetupStatus(Chat chat, string statusText)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        runtime.StatusText = statusText;
        if (CurrentChat?.Id == chat.Id)
            StatusText = statusText;
    }

    internal static string? ResolveInitialSessionSetupStatus(bool hasPersistedSession, bool hasMcpServers)
        => hasPersistedSession
            ? Loc.Status_Resuming
            : hasMcpServers
                ? Loc.Status_ConnectingMcp
                : null;

    private readonly DataStore _dataStore;
    // App integrations such as plugins are independent of the runtime that owns a chat.
    private readonly CopilotService? _copilotService;
    private CopilotService CopilotIntegration => _copilotService ?? throw new InvalidOperationException(Loc.Status_NotConnected);
    private readonly ChatEventHub _chatEvents;

    /// <summary>
    /// The single pipeline every skill, agent and MCP server flows through — Lumi's own store plus
    /// everything the Copilot runtime discovers. Shared across chat surfaces so discovery runs once.
    /// </summary>
    private readonly CapabilityCatalog _capabilityCatalog;
    private readonly bool _ownsCapabilityCatalog;


    private readonly GlobalSearchService? _globalSearchService;
    private readonly AiFeatureRunner _aiFeatures;
    private readonly MemoryAgentService _memoryAgentService;
    private readonly UIAutomationService _uiAutomation = new();
    /// <summary>
    /// OS credential store for resolving <see cref="ByokApiKeyMode.CredentialStore"/> endpoint
    /// keys at session-build time. May be <c>null</c> in tests, in which case that mode
    /// degrades to the env-var/stored-key fallback chain (see <see cref="ByokConfigHelper.ResolveApiKey"/>).
    /// </summary>
    private readonly Lumi.Services.Byok.ISecureKeyStore? _secureKeyStore;
    private readonly object _chatLoadSync = new();
    private CancellationTokenSource? _chatLoadCts;
    private long _chatLoadRequestId;
    private bool _isBulkLoadingMessages;
    /// <summary>Maps chat ID → CancellationTokenSource for per-chat cancellation.</summary>
    private readonly Dictionary<Guid, CancellationTokenSource> _ctsSources = new();
    private readonly TranscriptBuilder _transcriptBuilder;

    /// <summary>The open chat's stored history before its live tail, built exchange by exchange as it is read.</summary>
    private readonly TranscriptHistory _history;

    /// <summary>
    /// Client-side RPM limiter for BYOK models with a configured
    /// <see cref="ByokModel.MaxRequestsPerMinute"/>. Lazily consulted on each send; a pure
    /// passthrough (no allocation, no lock) when the selected model has no limit set.
    /// </summary>
    private readonly ByokRateLimiter _byokRateLimiter;

    /// <summary>The session for the currently displayed chat. Events for this session update the UI.</summary>
    private IAgentSession? _activeSession;
    /// <summary>Monotonically incremented when BYOK accounts or <c>UseBYOKOnly</c> change in Settings.</summary>
    private long _providerSettingsVersion;
    /// <summary>The one live session per chat, including cached idle sessions. Display state does not own it.</summary>
    private readonly Dictionary<Guid, IAgentSession> _sessionCache = new();
    /// <summary>
    /// Owns invalidated session handles after they are detached from the SDK registry. A same-ID
    /// resume adopts the existing server session and drops the old handle without destroy; every
    /// abandonment path explicitly releases it so its MCP subprocesses are reaped.
    /// </summary>
    private readonly Dictionary<Guid, IAgentSession> _sessionsPendingResume = new();
    /// <summary>Serializes reads and completion cleanup of <see cref="_sessionReleaseTasks"/> and <see cref="_mcpProxyReleaseTasks"/> without touching the UI dispatcher.</summary>
    private readonly object _sessionReleaseGate = new();
    /// <summary>Tracks SDK session disposal in progress so resume waits until the prior handle is released.</summary>
    private readonly Dictionary<Guid, Task> _sessionReleaseTasks = new();
    /// <summary>Tracks proxy-backed releases until their child processes have fully retired.</summary>
    private readonly Dictionary<Guid, Task> _mcpProxyReleaseTasks = new();
    /// <summary>Maps chat ID → live event subscriptions for locally attached sessions.</summary>
    private readonly Dictionary<Guid, IDisposable> _sessionSubs = new();
    /// <summary>Maps chat ID → in-progress streaming message not yet committed to Chat.Messages.</summary>
    private readonly Dictionary<Guid, ChatMessage> _inProgressMessages = new();
    /// <summary>Per-chat runtime state sourced from live session events.</summary>
    private readonly Dictionary<Guid, ChatRuntimeState> _runtimeStates = new();
    /// <summary>Maps chat ID → per-chat BrowserService instance. Created lazily on first browser tool use.</summary>
    private readonly ConcurrentDictionary<Guid, BrowserService> _chatBrowserServices = new();
    /// <summary>Skills activated mid-chat (after session exists). Consumed on next SendMessage to inject into prompt.</summary>
    private readonly List<Guid> _pendingSkillInjections = new();
    /// <summary>
    /// File-based Copilot skills the user selected but has not sent yet. Unlike Lumi-managed skills
    /// these are never written into the system prompt: they are activated per-turn through the SDK
    /// (<c>session.commands.invoke</c>), which is the same path the Copilot CLI uses for <c>/skill</c>.
    /// Consumed on the next send, because a skill load is a one-shot context injection — once the
    /// agent has invoked it the content lives in conversation history and must not be re-sent.
    /// </summary>
    private readonly List<string> _pendingExternalSkillInjections = new();
    /// <summary>Per-chat guard so suggestion generation is queued at most once concurrently.</summary>
    private readonly HashSet<Guid> _suggestionGenerationInFlightChats = new();
    /// <summary>Chat ID that the visible suggestion row is allowed to represent, including pending chat loads.</summary>
    private Guid? _suggestionDisplayChatId;
    /// <summary>Maps chat ID → unsent composer draft text. Guid.Empty is used for the "new chat" state.</summary>
    private readonly Dictionary<Guid, string> _chatDrafts = new();
    /// <summary>
    /// Maps chat ID → sends made while the chat was busy with no steerable turn. Each is shown in the
    /// transcript immediately with a "Queued…" pill, kept in FIFO order, and delivered once the chat
    /// goes idle or the next turn becomes steerable.
    /// </summary>
    private readonly Dictionary<Guid, List<ChatMessage>> _queuedBusySendPrompts = new();
    /// <summary>Chats with a deferred-send drain in flight, so overlapping drains are coalesced.</summary>
    private readonly HashSet<Guid> _drainingBusySends = [];
    /// <summary>Chats whose first-turn worktree is still being created. Deferred sends must not
    /// start a session against the project checkout until this settles.</summary>
    private readonly HashSet<Guid> _pendingWorktreeCreations = [];
    /// <summary>Tracks the last assistant message ID that already produced suggestions per chat.</summary>
    private readonly Dictionary<Guid, Guid> _lastSuggestedAssistantMessageByChat = new();
    private sealed record ComposerEditSnapshot(
        string PromptText,
        List<string> PendingAttachments,
        List<Guid> ActiveSkillIds,
        List<string> ActiveExternalSkillNames,
        Guid? AgentId,
        string? SdkAgentName,
        string? SelectedModel,
        string? SelectedReasoningEffort,
        string? SelectedContextWindowTier,
        List<string> ActiveMcpServerNames,
        string? ChatLastModelUsed,
        string? ChatLastReasoningEffortUsed,
        string? ChatLastContextWindowTierUsed,
        List<Guid> PendingSkillInjections,
        List<string> PendingExternalSkillInjections,
        MessageReply? PendingReply,
        List<MessageComment>? PendingComments,
        List<ChatReference>? ReferencedChats,
        ChatRunOptions DraftRunOptions);

    private ComposerEditSnapshot? _preEditComposerSnapshot;
    private ChatMessage? _editingUserMessage;

    /// <summary>Gets or lazily creates a per-chat BrowserService instance. Browser tool callbacks run
    /// off the UI thread while chat-switch/cleanup code touches this map on the UI thread, so the
    /// backing store is a ConcurrentDictionary and creation goes through an atomic GetOrAdd.</summary>
    internal BrowserService GetOrCreateBrowserService(Guid chatId)
        => _chatBrowserServices.GetOrAdd(chatId, static _ => new BrowserService());

    /// <summary>Gets the BrowserService for a chat if one exists, without creating.</summary>
    public BrowserService? GetBrowserServiceForChat(Guid chatId)
    {
        _chatBrowserServices.TryGetValue(chatId, out var service);
        return service;
    }

    /// <summary>Gets all per-chat BrowserService instances (for theme propagation etc.).</summary>
    public IReadOnlyDictionary<Guid, BrowserService> ChatBrowserServices => _chatBrowserServices;

    /// <summary>True while a chat is being loaded and the loading overlay is shown.</summary>
    [ObservableProperty] private bool _isLoadingChat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentChatTitle))]
    [NotifyPropertyChangedFor(nameof(CanShareLatestPrompt))]
    [NotifyCanExecuteChangedFor(nameof(ShareLatestPromptCommand))]
    private Chat? _currentChat;

    /// <summary>Exposes CurrentChat.Title so the header binding updates without toggling CurrentChat.</summary>
    public string? CurrentChatTitle => CurrentChat?.Title;

    [ObservableProperty] private string? _promptText;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanShareLatestPrompt))]
    [NotifyCanExecuteChangedFor(nameof(ShareLatestPromptCommand))]
    private bool _isBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTranscriptStreaming))]
    [NotifyPropertyChangedFor(nameof(CanShareLatestPrompt))]
    [NotifyCanExecuteChangedFor(nameof(ShareLatestPromptCommand))]
    private bool _isStreaming;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderRunning))]
    [NotifyPropertyChangedFor(nameof(HeaderRunningText))]
    [NotifyPropertyChangedFor(nameof(HeaderRunningToolTip))]
    private bool _isSessionActive;
    [ObservableProperty] private string _backgroundActivityText = Loc.Get("Chat_BackgroundActivity");

    /// <summary>Tasks still running in the session, patched in place so an open row keeps its state.</summary>
    public ObservableCollection<SessionActivityItem> RunningSessionActivities { get; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivityNotice))]
    private string? _backgroundActivityNotice = Loc.Get("Chat_BackgroundActivityLoading");

    public bool HasBackgroundActivity => IsSessionActive && !IsBusy && !IsPaused;
    public bool HasRunningSessionActivities => RunningSessionActivities.Count > 0;
    public bool HasBackgroundActivityNotice => !string.IsNullOrEmpty(BackgroundActivityNotice);
    [ObservableProperty] private string? _selectedModel;
    [ObservableProperty] private bool _isEditingMessage;
    [ObservableProperty] private string _editingMessageStatusText = "";
    public string ComposerPlaceholder => IsRecording && !IsEditingMessage && !IsCompanionEditing ? Loc.Voice_Placeholder
        : IsCompanionChat && !IsCompanionEditing && !ShowPauseStatus ? CompanionPlaceholder
        : ComposerWords.Placeholder(IsEditingMessage || IsCompanionEditing, ShowPauseStatus, HasPendingComments, HasPendingReply);

    partial void OnIsBusyChanging(bool value)
    {
        if (!value)
            FinalizeTranscriptActivityBeforeIdle();
    }

    private void FinalizeTranscriptActivityBeforeIdle()
    {
        _transcriptBuilder.CloseCurrentToolGroup();
        _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
    }

    [ObservableProperty] private LumiAgent? _activeAgent;
    [ObservableProperty] private long _totalInputTokens;
    [ObservableProperty] private long _totalOutputTokens;
    [ObservableProperty] private long _contextCurrentTokens;
    [ObservableProperty] private long _contextTokenLimit;

    public bool HasTokenUsage => HasContextUsage || CurrentChat is { Messages.Count: > 0 };
    public string TokenUsageSummary => HasContextUsage
        ? $"{ContextUsagePercent}%"
        : HasTokenUsage ? Loc.Get("Chat_ContextWindow_ChipLabel") : "";
    public string TokenUsageSuffixText => HasContextUsage ? Loc.Chat_ContextSuffix : "";
    public string TokenInputDisplay => $"{TotalInputTokens:N0}";
    public string TokenOutputDisplay => $"{TotalOutputTokens:N0}";
    public string TokenTotalDisplay => $"{TotalInputTokens + TotalOutputTokens:N0}";
    public bool HasContextUsage => ContextCurrentTokens > 0 && ContextTokenLimit > 0;
    public string? ActiveSessionModelId => CurrentChat is not null && _runtimeStates.TryGetValue(CurrentChat.Id, out var runtime)
        ? runtime.ActiveModelId
        : null;
    public string? ActiveSessionContextWindowTier => CurrentChat is not null && _runtimeStates.TryGetValue(CurrentChat.Id, out var runtime)
        ? runtime.ActiveContextWindowTier
        : null;
    public string ContextTokenLimitSourceDisplay => CurrentChat is not null && _runtimeStates.TryGetValue(CurrentChat.Id, out var runtime)
        ? runtime.ContextTokenLimitSource.ToString()
        : ContextTokenLimitSource.Unknown.ToString();
    public int ContextUsagePercent => ContextWindowWords.Percent(ContextCurrentTokens, ContextTokenLimit);
    public double ContextUsageSweep => ContextWindowWords.Sweep(ContextCurrentTokens, ContextTokenLimit);
    public bool IsContextUsageHigh => ContextWindowWords.IsHigh(ContextCurrentTokens, ContextTokenLimit);
    public string ContextRingToolTip => ContextWindowWords.RingTip(ContextCurrentTokens, ContextTokenLimit);
    public string ContextUsageDisplay => ContextWindowWords.OfLimit(ContextCurrentTokens, ContextTokenLimit);

    partial void OnTotalInputTokensChanged(long value) { NotifyTokenPropertiesChanged(); }
    partial void OnTotalOutputTokensChanged(long value) { NotifyTokenPropertiesChanged(); }
    partial void OnContextCurrentTokensChanged(long value) { NotifyTokenPropertiesChanged(); }
    partial void OnContextTokenLimitChanged(long value) { NotifyTokenPropertiesChanged(); }

    private void NotifyTokenPropertiesChanged()
    {
        OnPropertyChanged(nameof(HasTokenUsage));
        OnPropertyChanged(nameof(TokenUsageSummary));
        OnPropertyChanged(nameof(TokenUsageSuffixText));
        OnPropertyChanged(nameof(TokenInputDisplay));
        OnPropertyChanged(nameof(TokenOutputDisplay));
        OnPropertyChanged(nameof(TokenTotalDisplay));
        OnPropertyChanged(nameof(HasContextUsage));
        OnPropertyChanged(nameof(ContextTokenLimitSourceDisplay));
        OnPropertyChanged(nameof(ContextUsagePercent));
        OnPropertyChanged(nameof(ContextUsageSweep));
        OnPropertyChanged(nameof(IsContextUsageHigh));
        OnPropertyChanged(nameof(ContextRingToolTip));
        OnPropertyChanged(nameof(ContextUsageDisplay));
        NotifyContextUsageDerivedPropertiesChanged();
    }

    private static long NormalizeTokenCount(double tokens)
    {
        if (double.IsNaN(tokens) || double.IsInfinity(tokens) || tokens <= 0)
            return 0;

        return (long)Math.Round(tokens);
    }

    internal static (long TokenLimit, ContextTokenLimitSource Source) ResolveContextTokenLimitFromSessionUsage(
        long sessionTokenLimit,
        long catalogTokenLimit)
    {
        if (sessionTokenLimit > 0
            && (catalogTokenLimit <= 0 || sessionTokenLimit == catalogTokenLimit))
        {
            return (sessionTokenLimit, ContextTokenLimitSource.Session);
        }

        return catalogTokenLimit > 0
            ? (catalogTokenLimit, ContextTokenLimitSource.Catalog)
            : (0, ContextTokenLimitSource.Unknown);
    }

    private long ResolveKnownContextTokenLimit(string? modelId, string? contextTier = null)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return 0;

        if (string.Equals(contextTier, ModelContextWindowTiers.LongContext, StringComparison.OrdinalIgnoreCase)
            && _modelLongContextTokenLimits.TryGetValue(modelId, out var longTokenLimit))
        {
            return longTokenLimit;
        }

        return _modelContextTokenLimits.TryGetValue(modelId, out var tokenLimit)
            ? tokenLimit
            : 0;
    }

    internal (string? ModelId, string? ContextTier) ResolveCatalogFallbackContextWindowSelection(
        Chat chat,
        ChatRuntimeState runtime,
        string? requestedModelId)
    {
        if (!string.IsNullOrWhiteSpace(runtime.ActiveModelId))
        {
            var activeTier = !string.IsNullOrWhiteSpace(runtime.ActiveContextWindowTier)
                ? runtime.ActiveContextWindowTier
                : _modelsWithLongContext.Contains(runtime.ActiveModelId)
                    ? ModelContextWindowTiers.Default
                    : null;
            return (runtime.ActiveModelId, activeTier);
        }

        return (requestedModelId, ResolveSelectedContextWindowTierForChat(chat, requestedModelId));
    }

    /// <param name="fallbackTier">
    /// The tier to keep when the session event omits one. Session events (notably a mid-session
    /// ModelChange) do not always echo the context tier back, and treating that silence as "Default"
    /// would silently downgrade an explicit long-context selection — and persist the downgrade.
    /// </param>
    private string? ResolveSessionContextWindowTier(string? modelId, object? sessionContextTier, string? fallbackTier)
    {
        var tierValue = GetSessionContextTierValue(sessionContextTier);
        if (string.IsNullOrWhiteSpace(tierValue))
            tierValue = fallbackTier;

        if (!string.IsNullOrWhiteSpace(tierValue))
            return ModelSelectionHelper.NormalizeContextWindowTier(tierValue, modelId, _modelsWithLongContext);

        return !string.IsNullOrWhiteSpace(modelId) && _modelsWithLongContext.Contains(modelId)
            ? ModelContextWindowTiers.Default
            : null;
    }

    private static string? GetSessionContextTierValue(object? sessionContextTier)
    {
        if (sessionContextTier is null)
            return null;

        if (sessionContextTier is ContextTier contextTier)
            return contextTier.Value;

        return sessionContextTier.ToString();
    }

    internal void ApplySessionModelState(
        Chat chat,
        ChatRuntimeState runtime,
        string? modelId,
        string? reasoningEffort,
        object? sessionContextTier,
        bool updateDisplayed,
        string? reportedProviderId = null)
    {
        var effectiveModel = string.IsNullOrWhiteSpace(modelId)
            ? ResolveSelectedModelForChat(chat)
            : modelId;
        var persistedModel = effectiveModel;
        // Auto commits can arrive after a newer choice was staged for the next message.
        // Keep that preference separate from the tier the session actually committed.
        if (CopilotModelCatalog.IsAutoSelection(effectiveModel)
            && CopilotModelCatalog.IsAutoSelection(chat.LastModelUsed)
            && CopilotAccountSelection.AccountOf(effectiveModel) == CopilotAccountSelection.AccountOf(chat.LastModelUsed))
        {
            persistedModel = chat.LastModelUsed;
        }
        else if (ByokConfigHelper.IsByokModel(chat.LastModelUsed)
            && (string.Equals(chat.LastModelUsed, effectiveModel, StringComparison.Ordinal)
                || ResolveModelRouteForChat(chat.LastModelUsed).MatchesRuntimeModel(effectiveModel, reportedProviderId)))
        {
            persistedModel = chat.LastModelUsed;
        }
        else
        {
            var route = ResolveModelRouteForChat(effectiveModel);
            if (route.IsByok)
                persistedModel = route.SelectionToken;
        }
        // The runtime reports what it is using, not what the user asked to use.
        // A stale event or a fallback must not become the next turn's selection.
        var matchesSelection = string.IsNullOrWhiteSpace(chat.LastModelUsed)
            || string.Equals(chat.LastModelUsed, persistedModel, StringComparison.OrdinalIgnoreCase);
        if (!CopilotModelCatalog.IsAutoSelection(effectiveModel)
            || (CopilotAccountSelection.ModelOf(effectiveModel) == "auto" && CopilotModelCatalog.IsAutoSelection(persistedModel)))
            effectiveModel = persistedModel;
        var effectiveContextTier = ResolveSessionContextWindowTier(
            effectiveModel,
            sessionContextTier,
            matchesSelection ? chat.LastContextWindowTierUsed : null);
        var modelStateChanged = !string.Equals(runtime.ActiveModelId, effectiveModel, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(runtime.ActiveContextWindowTier, effectiveContextTier, StringComparison.OrdinalIgnoreCase);

        if (modelStateChanged)
        {
            if (CurrentChat?.Id == chat.Id
                && (!string.IsNullOrWhiteSpace(runtime.ActiveModelId)
                    || HasContextBreakdown
                    || _contextDetailsUpdatedAt is not null))
            {
                InvalidateContextDetailsForSessionModelChange(chat, effectiveModel, effectiveContextTier);
            }

            runtime.ContextCurrentTokens = 0;
            runtime.HasExactContextUsage = false;
            chat.ContextCurrentTokens = 0;
            chat.HasExactContextUsage = false;
            if (updateDisplayed)
                ContextCurrentTokens = 0;
        }

        if (modelStateChanged && runtime.ContextTokenLimitSource == ContextTokenLimitSource.Session)
        {
            runtime.ContextTokenLimit = 0;
            runtime.ContextTokenLimitSource = ContextTokenLimitSource.Unknown;
            runtime.ContextTokenLimitModelId = null;
            runtime.ContextTokenLimitTier = null;
            chat.ContextTokenLimit = 0;
            if (updateDisplayed)
                ContextTokenLimit = 0;
        }

        runtime.ActiveModelId = effectiveModel;
        runtime.ActiveContextWindowTier = effectiveContextTier;
        OnPropertyChanged(nameof(ActiveSessionModelId));
        OnPropertyChanged(nameof(ActiveSessionContextWindowTier));
        OnPropertyChanged(nameof(ContextTokenLimitSourceDisplay));

        if (!matchesSelection)
        {
            ApplyKnownContextTokenLimit(chat, runtime, effectiveModel, updateDisplayed);
            return;
        }

        if (!string.IsNullOrWhiteSpace(persistedModel))
            chat.LastModelUsed = persistedModel;

        // Mirror the effectiveModel fallback above: a session event that omits the reasoning effort
        // (e.g. SessionStart/ModelChange for a background/orchestrated send, which does not always echo
        // the effort back) must NOT clobber the chat's persisted effort to null — otherwise an explicit
        // per-send effort override is silently dropped after it was applied. Fall back to the chat's
        // current effort so a real value from the session still wins but an empty one preserves intent.
        var effectiveEffort = string.IsNullOrWhiteSpace(reasoningEffort)
            ? chat.LastReasoningEffortUsed
            : reasoningEffort;

        // These two fields are the chat's *preference*, not the live session state (that lives on
        // runtime.Active*), so a null from a capability-less model must not erase them.
        var normalizedEffort = ModelSelectionHelper.NormalizeEffort(
            effectiveEffort,
            effectiveModel,
            _modelReasoningEfforts,
            _modelDefaultEfforts);
        ApplyResolvedModelSelectionToChat(chat, normalizedEffort, effectiveContextTier);

        if (updateDisplayed && !string.IsNullOrWhiteSpace(persistedModel))
            ApplyModelSelection(persistedModel, chat.LastReasoningEffortUsed, effectiveContextTier);

        ApplyKnownContextTokenLimit(chat, runtime, effectiveModel, updateDisplayed);
    }

    private void ApplyKnownContextTokenLimit(
        Chat chat,
        ChatRuntimeState runtime,
        string? modelId,
        bool updateDisplayed)
    {
        if (runtime.ContextTokenLimitSource == ContextTokenLimitSource.Session)
            return;

        var (fallbackModelId, contextTier) = ResolveCatalogFallbackContextWindowSelection(chat, runtime, modelId);
        var tokenLimit = ResolveKnownContextTokenLimit(fallbackModelId, contextTier);
        if (tokenLimit <= 0)
            return;

        var currentTokens = runtime.ContextCurrentTokens <= 0 && chat.ContextCurrentTokens > 0
            ? chat.ContextCurrentTokens
            : (long?)null;
        ApplyContextUsage(
            chat,
            runtime,
            currentTokens,
            tokenLimit,
            ContextTokenLimitSource.Catalog,
            updateDisplayed,
            currentTokensAreExact: runtime.HasExactContextUsage,
            tokenLimitModelId: fallbackModelId,
            tokenLimitTier: contextTier);
    }

    private void ApplyContextUsage(
        Chat chat,
        ChatRuntimeState runtime,
        long? currentTokens,
        long? tokenLimit,
        ContextTokenLimitSource tokenLimitSource,
        bool updateDisplayed,
        bool currentTokensAreExact = false,
        string? tokenLimitModelId = null,
        string? tokenLimitTier = null)
    {
        var acceptedTokenLimit = runtime.ContextTokenLimit;
        var tokenLimitApplied = false;
        if (tokenLimit is > 0 and var tokenLimitValue)
        {
            var canApplyTokenLimit = tokenLimitSource != ContextTokenLimitSource.Catalog
                || runtime.ContextTokenLimitSource != ContextTokenLimitSource.Session;
            if (canApplyTokenLimit)
            {
                runtime.ContextTokenLimit = tokenLimitValue;
                runtime.ContextTokenLimitSource = tokenLimitSource;
                runtime.ContextTokenLimitModelId = tokenLimitModelId;
                runtime.ContextTokenLimitTier = tokenLimitTier;
                chat.ContextTokenLimit = tokenLimitValue;
                acceptedTokenLimit = tokenLimitValue;
                tokenLimitApplied = true;
                OnPropertyChanged(nameof(ContextTokenLimitSourceDisplay));
            }
        }

        if (currentTokensAreExact && currentTokens is > 0 and var currentTokenValue)
        {
            var normalizedCurrentTokens = NormalizeExactContextCurrentTokens(currentTokenValue, acceptedTokenLimit);
            runtime.ContextCurrentTokens = normalizedCurrentTokens;
            runtime.HasExactContextUsage = true;
            chat.ContextCurrentTokens = normalizedCurrentTokens;
            chat.HasExactContextUsage = true;
        }
        else if (tokenLimitApplied
                 && runtime.HasExactContextUsage
                 && runtime.ContextCurrentTokens > acceptedTokenLimit)
        {
            runtime.ContextCurrentTokens = acceptedTokenLimit;
            chat.ContextCurrentTokens = acceptedTokenLimit;
        }

        if (updateDisplayed)
        {
            ContextCurrentTokens = runtime.ContextCurrentTokens;
            ContextTokenLimit = runtime.ContextTokenLimit;
        }
    }

    internal static long NormalizeExactContextCurrentTokens(long currentTokens, long tokenLimit)
    {
        var normalized = Math.Max(currentTokens, 0);
        return tokenLimit > 0 ? Math.Min(normalized, tokenLimit) : normalized;
    }

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = [];
    /// <summary>Built exchanges, in storage order, followed by the live builder's turns.</summary>
    [ObservableProperty] private ObservableCollection<TranscriptTurn> _transcriptTurns = [];
    [ObservableProperty] private string _transcriptDiagnosticsText = string.Empty;
    [ObservableProperty] private bool _isTranscriptPinnedToBottom = true;
    public bool ShowTranscriptDiagnostics { get; } = TranscriptDiagnosticsEnabled;

    public ObservableCollection<string> AvailableModels { get; } = [];
    public ObservableCollection<string> PendingAttachments { get; } = [];

    /// <summary>Skills currently active for this chat session — shown as chips in the composer.</summary>
    public ObservableCollection<object> ActiveSkillChips { get; } = [];

    /// <summary>Skill IDs active for the current chat.</summary>
    public List<Guid> ActiveSkillIds { get; } = [];

    /// <summary>MCP servers currently active for this chat session — shown as chips in the composer.</summary>
    public ObservableCollection<object> ActiveMcpChips { get; } = [];

    /// <summary>MCP server names active for the current chat (empty = use all enabled).</summary>
    public List<string> ActiveMcpServerNames { get; } = [];

    [ObservableProperty] private string _suggestionA = string.Empty;
    [ObservableProperty] private string _suggestionB = string.Empty;
    [ObservableProperty] private string _suggestionC = string.Empty;
    [ObservableProperty] private bool _isSuggestionsGenerating;

    /// <summary>True when any generated suggestion chip is available (not generating, at least one non-empty).</summary>
    public bool HasSuggestions =>
        !IsSuggestionsGenerating &&
        (!string.IsNullOrWhiteSpace(SuggestionA) ||
         !string.IsNullOrWhiteSpace(SuggestionB) ||
         !string.IsNullOrWhiteSpace(SuggestionC));

    ICommand IFollowUps.SelectSuggestionCommand => SelectSuggestionCommand;

    partial void OnSuggestionAChanged(string value) => OnPropertyChanged(nameof(HasSuggestions));
    partial void OnSuggestionBChanged(string value) => OnPropertyChanged(nameof(HasSuggestions));
    partial void OnSuggestionCChanged(string value) => OnPropertyChanged(nameof(HasSuggestions));
    partial void OnIsSuggestionsGeneratingChanged(bool value) => OnPropertyChanged(nameof(HasSuggestions));

     // Events for the view to react to
     public event Action? ScrollToEndRequested;
    public event Action? UserMessageSent;
    public event Action? ChatUpdated;
    public event Action? FeatureManagementStateChanged;
    internal event Action<ChatViewModel, FeatureChangeResult>? FeatureCatalogChanged;

    /// <summary>Test-only helper to raise ChatUpdated without sending a real message.</summary>
    internal void RaiseChatUpdatedForTest() => ChatUpdated?.Invoke();
    /// <summary>Test-only helper to raise feature-management UI refresh notifications.</summary>
    internal void RaiseFeatureManagementStateChangedForTest() => FeatureManagementStateChanged?.Invoke();
    public event Action<Guid, string>? ChatTitleChanged;
     public event Action? BrowserHideRequested;

    /// <summary>Raised when a file-edit tool wants to show a diff in the Workspace.</summary>
    public event Action<FileChangeItem>? DiffShowRequested;
    /// <summary>Raised to close the Workspace's diff and git changes pages.</summary>
    public event Action? DiffHideRequested;
    /// <summary>Raised when the plan should open in the Workspace (plan card, plan created/updated).</summary>
    public event Action? PlanShowRequested;

    /// <summary>Raised when a model/effort change in a new chat updates the global default selection.</summary>
    public event Action<string, string?, string?>? DefaultModelSelectionChanged;
    /// <summary>Raised to close the Workspace's plan page.</summary>
    public event Action? PlanHideRequested;

    /// <summary>Raised when the user clicks a skill chip to open it in the Workspace.</summary>
    public event Action? SkillShowRequested;
    /// <summary>Raised to close the Workspace's skill page.</summary>
    public event Action? SkillHideRequested;

    /// <summary>Raised when the LLM calls ask_question. Args: questionId, question, options (JSON array string), allowFreeText.</summary>
    public event Action<string, string, string, bool>? QuestionAsked;

    /// <summary>Pending question completions keyed by question ID.</summary>
    private readonly object _pendingQuestionsSync = new();
    internal readonly record struct PendingQuestionAnswer(string Text, string? Author = null)
    {
        internal string ToolOutput => Author is null ? $"User answered: {Text}" : $"{Author} answered: {Text}";
        internal string DisplayText => Author is null ? Text : ToolOutput;
    }

    private readonly Dictionary<string, TaskCompletionSource<PendingQuestionAnswer>> _pendingQuestions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> _pendingQuestionChatIds = new(StringComparer.Ordinal);

    private void TrackPendingQuestion(Guid chatId, string questionId, TaskCompletionSource<PendingQuestionAnswer> completion)
    {
        lock (_pendingQuestionsSync)
        {
            _pendingQuestions[questionId] = completion;
            _pendingQuestionChatIds[questionId] = chatId;
        }
    }

    private bool IsPendingQuestion(string questionId)
    {
        lock (_pendingQuestionsSync)
            return _pendingQuestions.TryGetValue(questionId, out var completion) && !completion.Task.IsCompleted;
    }

    private bool HasPendingQuestion(Guid chatId) => GetPendingQuestions(chatId).HasAny;

    // An implicit Stop would cancel every request in the chat. Only a single one can be its target.
    private (bool HasAny, string? OnlyId) GetPendingQuestions(Guid chatId)
    {
        lock (_pendingQuestionsSync)
        {
            string? onlyId = null;
            foreach (var (id, completion) in _pendingQuestions)
            {
                if (completion.Task.IsCompleted)
                    continue;
                var belongsToChat = _pendingQuestionChatIds.TryGetValue(id, out var owner)
                    ? owner == chatId
                    : _dataStore.Data.Chats.Find(chat => chat.Id == chatId)?.Messages.Exists(message =>
                        message.ToolName is "ask_question" or "ask_input"
                        && message.ToolStatus == "InProgress" && message.QuestionId == id) == true;
                if (!belongsToChat)
                    continue;
                if (onlyId is not null)
                    return (true, null);
                onlyId = id;
            }
            return (onlyId is not null, onlyId);
        }
    }

    private bool TryCompletePendingQuestion(string questionId, string answer)
    {
        TaskCompletionSource<PendingQuestionAnswer>? completion;
        lock (_pendingQuestionsSync)
            _pendingQuestions.TryGetValue(questionId, out completion);

        return completion?.TrySetResult(new(answer)) == true;
    }

    private void RemovePendingQuestion(string questionId)
    {
        Guid chatId;
        TaskCompletionSource<PendingQuestionAnswer>? completion;
        lock (_pendingQuestionsSync)
        {
            _pendingQuestions.Remove(questionId, out completion);
            if (!_pendingQuestionChatIds.Remove(questionId, out chatId))
                return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            // Mirror first: even a surface disposed meanwhile must not leave the chat flagged as waiting.
            var chat = _dataStore.Data.Chats.Find(candidate => candidate.Id == chatId);
            if (chat is not null)
                RefreshInputWaitingState(chat);
            _chatEvents.ResolveAttention(chatId, questionId);

            if (_isDisposed)
                return;

            if (chat is not null
                && completion?.Task.IsCompletedSuccessfully != true
                && ExpireUnansweredQuestions(chat, questionId))
            {
                QueueSaveChat(chat, saveIndex: false);
            }

            // SDK cancellation can finish after session.idle already tried to drain the queue.
            ScheduleQueuedBusySendDrain(chatId);
            OnPropertyChanged(nameof(IsSessionActive));
        });
    }

    private void ClearPendingQuestionTracking()
    {
        List<KeyValuePair<string, Guid>> waiting;
        lock (_pendingQuestionsSync)
        {
            waiting = _pendingQuestionChatIds.ToList();
            _pendingQuestions.Clear();
            _pendingQuestionChatIds.Clear();
        }

        var waitingChatIds = waiting.Select(static pair => pair.Value).Distinct().ToList();
        foreach (var chat in _dataStore.Data.Chats.Where(chat => waitingChatIds.Contains(chat.Id)))
            chat.IsAwaitingInput = false;
        foreach (var (questionId, chatId) in waiting)
            _chatEvents.ResolveAttention(chatId, questionId);
    }

    /// <summary>Raised when the view should rebuild DataTemplates (e.g. settings changed).</summary>
    public event Action? TranscriptRebuilt;

    /// <summary>Raised when a Workspace activity item asks to scroll the transcript to a turn (by StableId).</summary>
    public event Action<string>? WorkspaceJumpToTurnRequested;

    public ChatViewModel(
        DataStore dataStore,
        CopilotService copilotService,
        GlobalSearchService? globalSearchService = null,
        Lumi.Services.Byok.ISecureKeyStore? secureKeyStore = null,
        ByokRateLimiter? byokRateLimiter = null,
        ChatEventHub? chatEvents = null,
        CapabilityCatalog? capabilityCatalog = null)
        : this(new VoiceInputService(), dataStore, copilotService, globalSearchService,
            secureKeyStore, byokRateLimiter, chatEvents, capabilityCatalog)
    {
    }

    internal ChatViewModel(
        VoiceInputService voiceService,
        DataStore dataStore,
        CopilotService? copilotService,
        GlobalSearchService? globalSearchService = null,
        Lumi.Services.Byok.ISecureKeyStore? secureKeyStore = null,
        ByokRateLimiter? byokRateLimiter = null,
        ChatEventHub? chatEvents = null,
        CapabilityCatalog? capabilityCatalog = null,
        AgentRuntimeRegistry? agentRuntimes = null)
    {
        _voiceService = voiceService;
        _dataStore = dataStore;
        Workspace = new WorkspaceOverviewViewModel(OpenWorkspacePage, hasAgentsPage: true);
        _copilotService = copilotService;
        _agentRuntimes = agentRuntimes ?? new AgentRuntimeRegistry(copilotService, dataStore.Data.Settings);
        _chatEvents = chatEvents ?? new ChatEventHub();
        _globalSearchService = globalSearchService;
        _secureKeyStore = secureKeyStore;
        _byokRateLimiter = byokRateLimiter ?? copilotService?.ByokRateLimiter ?? new();
        _ownsCapabilityCatalog = capabilityCatalog is null;
        _capabilityCatalog = capabilityCatalog ?? CapabilityCatalog.ForChats(dataStore, copilotService);
        _aiFeatures = new(dataStore.Data.Settings, _agentRuntimes);
        _memoryAgentService = new MemoryAgentService(dataStore, _aiFeatures);
        _selectedModel = dataStore.Data.Settings.NewChatModel;

        _transcriptBuilder = CreateTranscriptBuilder(subagentRunsChanged: RefreshSubagentRunState);
        _transcriptBuilder.FollowsLiveTail = true;
        _transcriptBuilder.LiveActivityChanged += OnTranscriptLiveActivityChanged;
        _transcriptBuilder.CompanionActivityChanged += NotifyCompanionStatusChanged;
        _history = new TranscriptHistory(
            dataStore,
            () => CreateTranscriptBuilder(subagentRunsChanged: null),
            OnHistoryTurnsHydrated);
        _transcriptBuilder.SetLiveTarget(_transcriptTurns);

        // Seed with preferred modelso the ComboBox has an initial selection
        if (_agentRuntimes.Default.Service is not null && dataStore.Data.Settings.PreferredModel is { Length: > 0 } preferred)
            AvailableModels.Add(preferred);

        // Every path that touches the model list (catalog sync, BYOK injection, a selection that
        // introduces an unlisted id) goes through this collection, so deriving the picker rows from
        // its changes keeps them correct without auditing each caller.
        AvailableModels.CollectionChanged += (_, _) => RebuildModelOptions();
        RebuildModelOptions();

        // Default all enabled MCPs to active so the MCP picker shows them checked
        PopulateDefaultMcps();

        // Wire messages → transcript items
        Messages.CollectionChanged += (_, args) =>
        {
            if (_isBulkLoadingMessages || _transcriptBuilder.IsRebuildingTranscript) return;

            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add && args.NewItems is not null)
            {
                var shouldRefreshWorkspaceMessages = false;
                foreach (ChatMessageViewModel msgVm in args.NewItems)
                {
                    _transcriptBuilder.ProcessMessageToTranscript(msgVm);
                    shouldRefreshWorkspaceMessages |= IsWorkspaceUserMessage(msgVm);
                }

                if (shouldRefreshWorkspaceMessages)
                    RebuildWorkspacePanel();
            }
            else if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                TranscriptTurns.Clear();
                _transcriptBuilder.ResetState();
                RebuildWorkspacePanel();
            }
        };

        foreach (var runtime in _agentRuntimes.Available.Prepend(_agentRuntimes.Default))
        {
            if (runtime.Service is { } service && service.ObserveSessions(
                    () => OnRuntimeReconnected(service), id => OnSessionDeletedRemotely(service, id)) is { } observer)
                _runtimeObservers.Add(observer);
        }
        _agentRuntimes.Changed += OnAgentsChanged;

        InitializeMvvmUiState();
        GitChangedFiles.CollectionChanged += OnGitChangedFilesChanged;
        InitializeComments();
        RunningSessionActivities.CollectionChanged += (_, _) => NotifyHeaderRunningChanged();
    }

    internal ChatEventHub ChatEvents => _chatEvents;
    internal Func<FollowUpSuggestionContext, Task<List<string>?>>? FollowUpSuggestionGenerator { get; init; }

    private void PublishChatLifecycleEvent(Chat chat, string eventType, string? detail = null)
    {
        var chatEvent = new ChatLifecycleEvent(
            chat.Id,
            chat.Title,
            eventType,
            DateTimeOffset.Now,
            detail);
        if (TryHoldJobRunLifecycleEvent(chat, chatEvent))
            return;

        _chatEvents.Publish(chatEvent);
    }

    internal void PublishTerminalChatLifecycleEventOnce(Chat chat, string eventType, string? detail = null)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        long turnSequence;
        lock (runtime)
            turnSequence = runtime.LifecycleTurnSequence;

        lock (_chatLifecycleEventSync)
        {
            var key = (chat.Id, eventType);
            if (_publishedTerminalChatEventTurns.TryGetValue(key, out var publishedTurnSequence)
                && publishedTurnSequence == turnSequence)
            {
                return;
            }

            _publishedTerminalChatEventTurns[key] = turnSequence;
        }

        if (runtime.LocalTurn is { } turn && turn.Sequence == turnSequence)
        {
            if (eventType == ChatLifecycleEventTypes.Error)
                turn.Fail();
            else if (eventType is ChatLifecycleEventTypes.Idle or ChatLifecycleEventTypes.Aborted)
                turn.Finish(eventType == ChatLifecycleEventTypes.Aborted || runtime.ManualStopRequested);
        }
        PublishChatLifecycleEvent(chat, eventType, detail);
    }

    internal void BeginChatLifecycleTurn(Chat chat, ChatMessage? input = null)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        runtime.LocalTurn?.Finish(cancelled: true);
        lock (runtime)
            runtime.LifecycleTurnSequence++;
        input ??= chat.Messages.FindLast(static message => message.Role == "user" && !message.IsPendingPausedSend
            && message.SteerDelivery is not (MessageSteerState.Queued or MessageSteerState.Failed));
        runtime.BeginReply(input);
        BeginChatActivity(chat, runtime, input);
    }


    private void SetSelectedModelValue(string? modelId)
    {
        if (!string.IsNullOrWhiteSpace(modelId) && !AgentRuntimeRegistry.IsAgentModel(modelId) && !AvailableModels.Contains(modelId))
            AvailableModels.Add(modelId);

        SelectedModel = modelId;
    }

    public void RestoreDefaultModelSelection()
    {
        var settings = _dataStore.Data.Settings;
        // The effort the user prefers is for the accounts' models. An agent's start with its own.
        ApplyModelSelection(settings.NewChatModel, settings.DefaultAgentModel is null ? settings.ReasoningEffort : null, settings.ContextWindowTier);
    }

    partial void OnIsBusyChanged(bool value)
    {
        NotifyPermissionPropertiesChanged();
        OnPropertyChanged(nameof(ShowContinuationStatus));
        OnPropertyChanged(nameof(QueuedSendActionLabel));
        OnPropertyChanged(nameof(QueuedSendActionHelp));
        OnPropertyChanged(nameof(CanSubmitInteractions));
        OnPropertyChanged(nameof(CanPauseChat));
        OnPropertyChanged(nameof(IsComposerBusy));
        OnPropertyChanged(nameof(HasBackgroundActivity));
        NotifyHeaderRunningChanged();
        UpdateUserMessageEditState(TranscriptTurns);
        NotifyContextActionAvailabilityChanged();
        RefreshModelSwitchNotice();
        NotifyCompanionStatusChanged();
        if (value && !IsPaused && !IsAwaitingInput && !IsOpenChatJobRunQuiet())
            _transcriptBuilder.ShowTypingIndicator(StatusText);
        else
        {
            _transcriptBuilder.HideTypingIndicator();
            // Refresh git status after turn completes
            if (IsCodingProject)
                QueueRefreshCodingProjectState();
            // Newly produced files / sources may have arrived this turn.
            RebuildWorkspacePanel();
        }
    }

    partial void OnIsSessionActiveChanged(bool value)
    {
        NotifyPermissionPropertiesChanged();
        NotifyCompanionStatusChanged();
        OnPropertyChanged(nameof(CanPauseChat));
        if (CurrentChat is { } chat && _runtimeStates.TryGetValue(chat.Id, out var runtime))
            RefreshChatPauseState(runtime);
        NotifyContextActionAvailabilityChanged();
        if (!value)
        {
            BackgroundActivityText = Loc.Get("Chat_BackgroundActivity");
            ResetBackgroundActivityItems();
        }
    }

    partial void OnIsEditingMessageChanged(bool value)
    {
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(ComposerRunOptions));
        OnPropertyChanged(nameof(IsComposerEditing));
        UpdateUserMessageEditState(TranscriptTurns);
        if (!value)
            ClearEditFileRewind();
    }

    partial void OnStatusTextChanged(string value)
    {
        if (IsBusy && !IsPaused)
            _transcriptBuilder.UpdateTypingIndicatorLabel(value);
        if (CurrentChat is { } chat && _runtimeStates.GetValueOrDefault(chat.Id)?.SkipConnectorStartup is not null)
            ApplyMcpWaitAction();
        if (IsResumePending)
            OnPropertyChanged(nameof(PauseStatusDescription));
        OnPropertyChanged(nameof(HeaderActivityText));
    }

    internal void RebuildTranscript()
    {
        // Seed the builder with this chat's still-running background shells BEFORE the rebuild so their
        // terminal cards are recreated already in the running state (visible, expanded, correct elapsed
        // clock) instead of flashing "finished" or folding into a summary until the monitor rediscovers
        // them. Persisted per-chat on the runtime state, so it survives switching away and back.
        //
        // BUT only while background work is genuinely still pending. If the session went terminal
        // (idle/remote-shutdown/reconnect all clear HasPendingBackgroundWork via MarkRuntimeTerminal)
        // while this chat was hidden, any leftover entries are stale — the shell already finished — so
        // recreating the card would resurrect a "Running in background" card that ticks forever with no
        // monitor to resolve it. Drop the stale map instead and rebuild the card as completed. Commands
        // Copilot kept running through a stop are still running.
        var runningShells = EmptyRunningBackgroundShells;
        if (CurrentChat is { } current)
        {
            var seedRuntime = GetOrCreateRuntimeState(current.Id);
            if (seedRuntime.HasPendingBackgroundWork || seedRuntime.KeptDetachedShellIds.Count > 0)
                runningShells = seedRuntime.RunningBackgroundShells;
            else
                seedRuntime.RunningBackgroundShells.Clear();
        }
        _transcriptBuilder.SetKnownRunningBackgroundShells(runningShells);
        _jobRunRows = ComputeJobRunRows();

        var hasHistory = HasTranscriptHistory;
        var turns = _transcriptBuilder.Rebuild(
            Messages,
            hasHistory ? null : GetCurrentForkOrigin(),
            isWorking: IsBusy,
            seed: hasHistory ? _history.SeedForTail() : null,
            hasBackgroundWork: IsSessionActive && !IsBusy);
        if (hasHistory)
            _history.InsertInto(turns);
        TranscriptTurns = turns;
        UpdateUserMessageEditState(turns);
        UpdateReplySourceHighlight(turns);
        UpdateCommentHighlights(turns);

        // Rebuild() calls ResetState() which clears the typing indicator.
        // Re-show it if this chat is still busy (e.g. switching to a streaming chat).
        if (IsBusy && !IsPaused && !IsOpenChatJobRunQuiet())
            _transcriptBuilder.ShowTypingIndicator(StatusText);

        // Approval cards are live runtime requests, not saved messages: put the chat's back.
        RestoreApprovalCardsToTranscript();

        // Restore completion tracking before the first poll: session.idle can finish these
        // shells as soon as the transcript is rebuilt.
        _trackedBackgroundShells.Clear();
        foreach (var (toolCallId, startedAt) in runningShells)
        {
            _trackedBackgroundShells.Add(toolCallId, new TrackedBackgroundShell
            {
                RootToolCallId = toolCallId,
                StartedUtc = startedAt.UtcDateTime,
            });
        }
        if (CurrentChat is not null
            && GetOrCreateRuntimeState(CurrentChat.Id) is { } monitoredRuntime
            && (monitoredRuntime.HasPendingBackgroundWork || monitoredRuntime.KeptDetachedShellIds.Count > 0))
            EnsureBackgroundShellMonitorRunning();

        RebuildWorkspacePanel();

        TranscriptRebuilt?.Invoke();

        // A chat can be reopened while its last message is an error that was persisted in a previous
        // run (e.g. a session the backend bricked). Re-derive the Retry affordance from that tail so
        // the chat becomes recoverable again the moment it is displayed.
        UpdateStuckChatRetryAffordance();
    }

    /// <summary>
    /// If the displayed chat is idle and ends on a recoverable error, attach a one-click Retry to the
    /// trailing error card. Retry keeps the same session by default; only known poisoned history or a
    /// confirmed missing session arms a text-replay rebuild. Fatal errors get no false-hope Retry, and
    /// a card that already carries a retry command is left untouched.
    /// </summary>
    /// <param name="classificationOverride">The authoritative structured classification from the live
    /// error handler. The reopen path preserves stored decisions except known legacy misclassifications.</param>
    private void UpdateStuckChatRetryAffordance(SendFailureClassification? classificationOverride = null)
    {
        if (CurrentChat is not { } chat || IsBusy || IsStreaming)
            return;

        var tailItem = TranscriptTurns.LastOrDefault(static t => t.Items.Count > 0)?.Items.LastOrDefault();
        if (tailItem is not ErrorMessageItem errorItem || errorItem.RetryCommand is not null)
            return;

        var lastError = chat.Messages.LastOrDefault(static m => m.Role == "error");
        if (lastError is null || _agentRuntimes.ForChat(chat).Service is not { } service)
            return;

        var classification = classificationOverride
            ?? service.ClassifyPersistedSendFailure(lastError.FailureDisposition, lastError.Content);
        if (!TryGetRetryPrompt(chat.Messages, classification, out var original))
            return;

        if (classification.RequiresSessionRebuild)
            _pendingSessionInvalidations.Add(chat.Id);
        errorItem.RetryCommand = new RelayCommand(() =>
        {
            errorItem.ShowRetryButton = false;
            if (original is null)
                _ = RetryAfterConnectionLossAsync();
            // Regenerating cuts the transcript. An old card must never cut a newer exchange.
            else if (!_isDisposed && CurrentChat == chat && !IsEditingMessage && !IsChatBusyForSend(chat.Id)
                && chat.Messages is [.., var prompt, var error] && prompt == original && error == lastError)
                _ = ResendFromMessageAsync(original, wasEdited: false);
        });
        errorItem.ShowRetryButton = true;
    }

    // A failed session open may never have delivered the prompt. Only that case resends a user message.
    internal static bool TryGetRetryPrompt(IReadOnlyList<ChatMessage> messages, SendFailureClassification? failure,
        out ChatMessage? original)
    {
        original = null;
        if (failure is not { Recoverable: true } retry)
            return false;
        if (!retry.RetryOriginalMessage)
            return true;
        if (messages is not [.., { Role: "user", SteerDelivery: MessageSteerState.None } prompt, { Role: "error" }])
            return false;
        original = prompt;
        return true;
    }

    internal async Task<string?> RetryErrorAsync(Chat chat, Guid errorId, CancellationToken cancellationToken)
    {
        bool StillCurrent() => !_isDisposed && CurrentChat == chat && !IsEditingMessage
            && !IsChatBusyForSend(chat.Id) && !HasWorkSendsWaitFor(chat.Id)
            && chat.LastRetriedErrorId != errorId
            && chat.Messages is [.., { Role: "error" } error] && error.Id == errorId;

        if (!StillCurrent() || chat.IsCompanion || RuntimeFor(chat).Service is not { } service)
            return Loc.Get("Remote_ChatActionExpired");
        var error = chat.Messages[^1];
        var failure = service.ClassifyPersistedSendFailure(error.FailureDisposition, error.Content);
        if (!TryGetRetryPrompt(chat.Messages, failure, out var original))
            return Loc.Get("Remote_ChatActionExpired");

        if (!service.IsConnected)
        {
            try { await service.ConnectAsync(cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.TraceWarning("[Chat] Could not connect for retry: {0}", ex.Message);
                return Loc.Status_CheckAccess;
            }
        }

        // A newer reply may have arrived while opening the chat or reconnecting. From here the send
        // takes ownership synchronously. In particular, never resolve a historical message for retry.
        cancellationToken.ThrowIfCancellationRequested();
        if (!StillCurrent() || !ReferenceEquals(service, RuntimeFor(chat).Service)
            || !TryGetRetryPrompt(chat.Messages, failure, out var current) || current != original)
            return Loc.Get("Remote_ChatActionExpired");

        if (failure.RequiresSessionRebuild)
            _pendingSessionInvalidations.Add(chat.Id);
        var result = await StartExternalResendAsync(chat, accepted => original is null
            ? SendSilentRetryAsync(accepted)
            : ResendFromMessageAsync(original, wasEdited: false, attachmentsOverride: null,
                onAccepted: accepted, cancellationToken: cancellationToken));
        return result.Error;
    }

    internal ChatMessage? GetStreamingAssistantMessage(Guid chatId) =>
        _inProgressMessages.GetValueOrDefault(chatId);

    private IReadOnlyList<ChatMessage> GetDisplayMessagesForChat(Chat chat)
    {
        var displayMessages = chat.Messages
            .Where(static msg => msg.Role != "assistant" || !string.IsNullOrWhiteSpace(msg.Content))
            .ToList();

        if (_inProgressMessages.TryGetValue(chat.Id, out var inProgress)
            && displayMessages.All(message => message.Id != inProgress.Id))
        {
            displayMessages.Add(inProgress);
        }

        return displayMessages;
    }

    private bool AreDisplayedMessagesInSync(IReadOnlyList<ChatMessage> displayMessages)
    {
        if (Messages.Count != displayMessages.Count)
            return false;

        for (var i = 0; i < displayMessages.Count; i++)
        {
            var message = displayMessages[i];
            var viewModel = Messages[i];
            if (viewModel.Message.Id != message.Id
                || viewModel.Role != message.Role
                || !string.Equals(viewModel.Content, message.Content, StringComparison.Ordinal)
                || viewModel.IsStreaming != message.IsStreaming
                || !string.Equals(viewModel.ToolStatus, message.ToolStatus, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void SynchronizeDisplayedMessagesFromChat(Chat chat, bool forceRebuild = false)
    {
        var displayMessages = GetDisplayMessagesForChat(chat);
        if (!forceRebuild && AreDisplayedMessagesInSync(displayMessages))
            return;

        _isBulkLoadingMessages = true;
        try
        {
            Messages.Clear();
            foreach (var msg in displayMessages)
                Messages.Add(new ChatMessageViewModel(msg));

            RebuildTranscript();
        }
        finally
        {
            _isBulkLoadingMessages = false;
        }
    }

    private static string BuildSubagentPayloadJson(
        string? description,
        string? agentName,
        string? agentDisplayName,
        string? agentDescription,
        string? mode,
        string? model = null,
        string? transcript = null,
        string? reasoning = null,
        string? prompt = null,
        string? entriesJson = null,
        SubagentRunReference? run = null)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("description", description ?? string.Empty);
            writer.WriteString("agentName", agentName ?? string.Empty);
            writer.WriteString("agentDisplayName", agentDisplayName ?? string.Empty);
            writer.WriteString("agentDescription", agentDescription ?? string.Empty);
            writer.WriteString("mode", mode ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(model))
                writer.WriteString("model", model);
            // The instruction the sub-agent received. Kept so the read-only run transcript can open
            // with the request, exactly like a chat starts with the user's message.
            if (!string.IsNullOrWhiteSpace(prompt))
                writer.WriteString("prompt", prompt);
            writer.WriteString("transcript", transcript ?? string.Empty);
            writer.WriteString("reasoning", reasoning ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(entriesJson) && entriesJson != "[]")
            {
                writer.WritePropertyName("entries");
                writer.WriteRawValue(entriesJson);
            }

            if (run is not null)
            {
                writer.WritePropertyName("recovery");
                JsonSerializer.Serialize(writer, run, AppDataJsonContext.Default.SubagentRunReference);
            }
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    internal void UpdateTranscriptScrollState(bool isFollowingTail, bool isPinnedToBottom, double distanceFromBottom)
    {
        IsTranscriptPinnedToBottom = isPinnedToBottom;
        if (ShowTranscriptDiagnostics)
            TranscriptDiagnosticsText = $"History: {_history.Segments.Count} exchanges • Built: {TranscriptTurns.Count} turns • "
                + $"{(isFollowingTail ? "Following" : "Reading")} • {distanceFromBottom:0} DIP from bottom";
    }

    private List<Skill> ResolveSkillsByIds(IReadOnlyCollection<Guid> skillIds)
    {
        if (skillIds.Count == 0)
            return [];

        var skillsById = _dataStore.Data.Skills.ToDictionary(s => s.Id);
        var resolvedSkills = new List<Skill>(skillIds.Count);
        foreach (var skillId in skillIds)
        {
            if (skillsById.TryGetValue(skillId, out var skill))
                resolvedSkills.Add(skill);
        }

        return resolvedSkills;
    }

    private List<SkillReference> BuildSkillReferences(IReadOnlyCollection<Guid> skillIds)
    {
        return ResolveSkillsByIds(skillIds)
            .Select(static s => new SkillReference
            {
                Name = s.Name,
                Glyph = s.IconGlyph,
                Description = s.Description
            })
            .ToList();
    }

    /// <summary>
    /// Builds skill references for a message from both internal skill ids and external
    /// (file/project-context) skill names, so edited messages can restore the full skill
    /// selection through the composer.
    /// </summary>
    private List<SkillReference> BuildSkillReferences(
        IReadOnlyCollection<Guid> skillIds,
        IReadOnlyCollection<string> externalSkillNames)
    {
        var references = BuildSkillReferences(skillIds);
        if (externalSkillNames.Count == 0)
            return references;

        var capabilities = GetCapabilities();
        foreach (var name in externalSkillNames
                     .Where(static n => !string.IsNullOrWhiteSpace(n))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            references.Add(
                FindSkillReferenceByName(name, capabilities)
                ?? new SkillReference
                {
                    Name = name,
                    Glyph = ExternalSkillGlyph,
                    Description = string.Empty
                });
        }

        return references;
    }

    private (long RequestId, CancellationTokenSource Source) BeginChatLoad(CancellationToken outerCancellationToken)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource current;
        long requestId;

        lock (_chatLoadSync)
        {
            previous = _chatLoadCts;
            current = CancellationTokenSource.CreateLinkedTokenSource(outerCancellationToken);
            _chatLoadCts = current;
            requestId = ++_chatLoadRequestId;
        }

        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { }
        return (requestId, current);
    }

    private bool IsCurrentChatLoad(long requestId, CancellationTokenSource source)
    {
        lock (_chatLoadSync)
            return requestId == _chatLoadRequestId && ReferenceEquals(_chatLoadCts, source);
    }

    /// <summary>
    /// Checks whether the non-BYOK block is active AND the given model is not a valid BYOK
    /// model (no canonical <c>byok:</c> token AND no matching BYOK model entry by wire id).
    /// Returns true when the model would route to GitHub's endpoints while the BYOK Only block is on.
    /// Call this at every message-send entry point so the block holds regardless of whether
    /// a session is already cached (which would otherwise skip <see cref="EnsureSessionAsync"/>
    /// and its model-resolution guard).
    /// </summary>
    private SessionModelRoute ResolveModelRouteForChat(string? model)
        => ByokConfigHelper.ResolveSessionModelRoute(_dataStore.Data.Settings, model);

    private SessionModelRoute RequireExternalModelRoute(string? model)
    {
        var route = ResolveModelRouteForChat(model);
        if (route.IsInvalidByok)
            throw new InvalidOperationException(Loc.Byok_Error_StaleModel);
        if (IsModelBlockedByByokOnlyFlag(route.SelectionToken))
            throw new ByokOnlyRequestBlockedException(Loc.Byok_Error_ByokOnly);
        return route;
    }

    internal async Task EnsureNewChatModelReadyAsync(string model, CancellationToken ct)
    {
        var service = _agentRuntimes.ForModel(model).RequireService();
        RequireExternalModelRoute(model);
        if (!service.IsConnected)
            await service.ConnectAsync(ct);
    }

    private bool IsModelBlockedByByokOnlyFlag(string? model)
    {
        // An agent runs on the user's account with its maker.
        if (!_dataStore.Data.Settings.UseBYOKOnly || AgentRuntimeRegistry.IsAgentModel(model))
            return false;

        var route = ResolveModelRouteForChat(model);
        return !route.IsByok || route.IsInvalidByok;
    }

    /// <summary>
    /// Acquires a BYOK requests-per-minute slot for the chat's selected model, blocking until a
    /// slot is free under the model's configured <see cref="ByokModel.MaxRequestsPerMinute"/>.
    /// Pure no-op (returns synchronously, allocates nothing) when the model is non-BYOK, has no
    /// limit configured, or the limit is &lt;= 0 — so chats that never opted into rate limiting
    /// see zero behavioral change. Surfaces a localized "rate limited / waiting" status while
    /// blocked so the user understands why a send appears paused instead of silently hanging.
    /// </summary>
    private async Task AcquireByokRateSlotAsync(Chat chat, CancellationToken ct, ChatMessage? startingMessage = null)
    {
        // Resolve the selected model token the same way the send path does, then look up the
        // matching ByokModel to read its RPM limit. We don't pass the wire model id to the
        // limiter because two different wire ids could share an endpoint+key — the stable
        // ByokModel.Id is the correct per-model key.
        var modelToken = AcceptedTurnModel(chat, startingMessage) ?? ResolveSelectedModelForChat(chat);
        if (!ByokConfigHelper.IsByokModel(modelToken))
            return; // Non-BYOK: GitHub's backend manages its own rate limits.

        if (!ByokConfigHelper.TryResolveModel(
                _dataStore.Data.Settings, modelToken, out var model, out _, out _))
            return; // Stale/invalid token — let EnsureSessionAsync surface the real error.

        var rpm = model?.MaxRequestsPerMinute;
        if (rpm is null || rpm <= 0)
            return; // No limit configured: pure passthrough, nothing to throttle.

        // Show the user why the send is paused. We set this on the visible runtime state so the
        // chat shell reflects it immediately; EnsureSessionAsync/SendAsync overwrite it once the
        // turn actually starts. Use a short-lived status that does not persist on the chat.
        if (_byokRateLimiter.IsRateLimited(model!.Id) && CurrentChat?.Id == chat.Id)
            StatusText = Loc.Byok_Status_RateLimited;

        await _byokRateLimiter.AcquireSendSlotAsync(model!.Id, rpm, ct).ConfigureAwait(false);
    }

    private void AppendSendBlockedMessage(Chat? chat, string message)
    {
        if (chat is null)
            return;

        var last = chat.Messages.LastOrDefault();
        if (last is not null
            && string.Equals(last.Role, "error", StringComparison.OrdinalIgnoreCase)
            && string.Equals(last.Content, message, StringComparison.Ordinal))
            return;

        var errorMsg = new ChatMessage
        {
            Role = "error",
            Author = Loc.Author_Lumi,
            Content = message
        };
        chat.Messages.Add(errorMsg);
        if (CurrentChat?.Id == chat.Id)
            Messages.Add(new ChatMessageViewModel(errorMsg));

        QueueSaveChat(chat, saveIndex: true, touchIndex: true);
        ChatUpdated?.Invoke();
        ScrollToEndRequested?.Invoke();
    }

    private bool BlockSendForByokOnly(Chat? chat, string? model, string prompt, bool consumeComposerPrompt)
    {
        if (!IsModelBlockedByByokOnlyFlag(model))
            return false;

        RefuseSend(chat, Loc.Byok_Error_ByokOnly, prompt, consumeComposerPrompt);
        return true;
    }

    private bool BlockComposerSend(Chat? chat, string prompt, ChatRunOptions runOptions, bool consumeComposerPrompt,
        string? model = null)
    {
        if (ChatStrategies.FromOption(runOptions) is { } strategy && ActivationError(strategy) is { } error)
        {
            RefuseSend(chat, error, prompt, consumeComposerPrompt);
            return true;
        }
        model ??= chat is null ? SelectedModel : ResolveSelectedModelForChat(chat);
        if (BlockSendForByokOnly(chat, model, prompt, consumeComposerPrompt))
            return true;
        if (chat is not null && _dataStore.Data.Settings.MyLumi.IsAsleep(chat))
        {
            RefuseSend(chat, Loc.MyLumi_OffSendBlocked, prompt, consumeComposerPrompt);
            return true;
        }
        if (RuntimeBlockReason(chat, model, runOptions) is { } reason)
        {
            StatusText = reason;
            OnPropertyChanged(nameof(AgentNotice));
            if (!AgentRuntimeRegistry.CanChoose(chat))
                AppendSendBlockedMessage(chat, reason);
            return true;
        }
        return BlockComposerResearchForModel(chat, runOptions, model);
    }

    // Says why a send didn't go, in the status and the transcript, and leaves what the user wrote in the composer.
    private void RefuseSend(Chat? chat, string reason, string prompt, bool consumeComposerPrompt)
    {
        StatusText = reason;
        AppendSendBlockedMessage(chat, reason);
        if (!consumeComposerPrompt)
            return;

        if (chat is not null)
            _chatDrafts[chat.Id] = prompt;
        PromptText = prompt;
    }

    /// <summary>Builds the chat's configuration once for its owning runtime, for both create and resume.</summary>
    /// <param name="holdForConnectorSignIn">
    /// The user's own send from this chat: its message waits while they finish a connector sign-in, and
    /// its typing indicator offers to send without it. Every other setup hands sign-ins off at once.
    /// </param>
    internal async Task<bool> EnsureSessionAsync(
        Chat chat,
        CancellationToken ct,
        bool allowCreateFallback = true,
        bool holdForConnectorSignIn = false,
        bool preserveMcpSelection = false,
        ChatMessage? startingMessage = null)
    {
        var owner = _agentRuntimes.ForChat(chat);
        var selection = AcceptedTurnModel(chat, startingMessage) ?? ResolveSelectedModelForChat(chat);
        if (owner.Id != AgentRuntimeRegistry.RuntimeId(selection))
            throw new InvalidOperationException(Loc.Get("AgentRuntime_Locked"));
        if (RuntimeBlockReason(chat, selection, ChatRunOptions.None) is { } reason)
            throw new InvalidOperationException(reason);
        if (!allowCreateFallback && chat.RuntimeSessionId is null)
            return false;

        var service = owner.RequireService();
        var features = service.Capabilities;
        var allSkills = _dataStore.Data.Skills;
        var activeSkills = ResolveSkillsByIds(chat.ActiveSkillIds);
        var project = chat.ProjectId.HasValue
            ? _dataStore.Data.Projects.FirstOrDefault(p => p.Id == chat.ProjectId)
            : null;
        var localApi = chat.LocalApiKeyId is not null;
        var workDir = localApi && project is null && chat.LocalApiWorkingDirectory is { } directory
            ? directory : GetEffectiveWorkingDirectory(chat);
        // A session must be built from a resolved snapshot. An unresolved one holds only Lumi's own
        // capabilities, which would silently drop the chat's Copilot agent and — because config
        // discovery starts anything not named in DisabledMcpServers — start MCP servers the user
        // deselected.
        var capabilities = CapabilitySnapshot.Empty;
        if (!localApi)
        {
            if (owner.Id is not null)
                await StartFolderDiscoveryAsync(ct);
            var capabilityQuery = BuildCapabilityQuery(chat, workDir);
            await _capabilityCatalog
                .LoadAsync(capabilityQuery, forceRefresh: true, cancellationToken: ct)
                .ConfigureAwait(true);
            capabilities = _capabilityCatalog.GetSnapshot(capabilityQuery);
        }
        var activeAgent = AgentFor(chat);
        // The pick can change while the catalog loads; the session opens on the latest one.
        var promptDetail = ResolveEffectivePromptDetail(chat, AcceptedTurnModel(chat, startingMessage));
        var (brief, activeChats) = localApi ? default : ResolveChatStartContext(chat, project);
        var systemPrompt = localApi ? SystemPromptBuilder.BuildForLocalApi(project, activeAgent, allSkills) : SystemPromptBuilder.Build(
            _dataStore.Data.Settings,
            activeAgent,
            project,
            allSkills,
            activeSkills,
            _dataStore.Data.Memories,
            _dataStore.SnapshotBackgroundJobs(),
            brief,
            activeChats,
            isCompanion: chat.IsCompanion,
            offersSources: Sources is not null,
            chatInstructions: chat.Instructions,
            chatOrchestration: ConfigurationFor(chat)?.Orchestration,
            promptDetail: promptDetail);

        var sdkAgentName = GetSessionSdkAgentName(chat, CurrentChat, SelectedSdkAgentName);
        using var mcpPlan = localApi
            ? await PrepareLocalConnectorsAsync(chat, workDir, ct)
            : BuildMcpPlan(workDir, capabilities, chat, activeAgent, preserveMcpSelection, features.DiscoversConfiguration);
        using var pendingMcpProxyPlan = TrackPendingMcpProxyPlan(chat.Id, mcpPlan);
        ResetMcpIssues(chat.Id);
        var transports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in capabilities.McpServers)
        {
            if (server.McpTransport is { Length: > 0 } transport)
                transports.TryAdd(server.Name, transport);
        }
        _activeMcpTransports[chat.Id] = transports;
        if (mcpPlan.Servers.Count > 0)
        {
            _activeMcpConfigs[chat.Id] = mcpPlan.Servers;
            _activeMcpDefinitions[chat.Id] = ResolveMcpDefinitions(mcpPlan, capabilities);
            _activeMcpStatuses[chat.Id] = new ConcurrentDictionary<string, McpServerStatus>(
                StringComparer.OrdinalIgnoreCase);
            _activeMcpDisplayNames[chat.Id] = mcpPlan.RuntimeKeysByName?
                .ToDictionary(
                    pair => pair.Value,
                    pair => pair.Key,
                    StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var agentName = localApi ? null : ResolveSessionAgentName(
            activeAgent,
            ResolveRoutedAgentName(capabilities, sdkAgentName));

        var customAgents = localApi ? [] : BuildCustomAgents(capabilities, agentName, features.HasNativeSubagents);
        var skillProvider = localApi ? null : BuildLumiSkillProvider(activeAgent, capabilities);
        var computerQuestion = _dataStore.Data.Settings.HubEnabled && Services.Remote.AskLumiTool.IsIncoming(chat);
        var customTools = localApi ? [] : BuildCustomTools(chat.Id, workDir, activeAgent, skillProvider);
        if (chat.IsCompanion)
            customTools.AddRange(BuildCompanionTools(chat.Id));

        // One image_generation either way: Copilot's native tool, or Lumi's backed by the user's account.
        var imagePlan = localApi ? ImageGenerationPlan.Off : ResolveImageGenerationPlan(service);
        if (imagePlan is { Route: ImageGenerationRoute.Account, Account: { } imageAccount })
            customTools.Add(BuildAccountImageTool(chat.Id, imageAccount, _dataStore.Data.Settings));
        var imageGeneration = BuildImageGenerationConfig(imagePlan, _dataStore.Data.Settings);

        // The native skill tool reads Lumi skills through the provider and discovers other sources.
        // Explicitly selected Lumi skills remain preloaded in the prompt.
        var skillRoots = capabilities.SessionSkillRoots.ToList();

        // Session-discovered models negotiate their effort after open. They must not inherit
        // the default account's effort or context tier during startup.
        var (selectedModel, effort, contextTier, fromMessage) = features.AcceptsAccountModels
            ? ReadTurnModelSelection(chat, startingMessage: startingMessage)
            : new TurnModelSelection(selection, null, null);
        var keepNextPick = fromMessage || AgentRuntimeRegistry.Moves(chat);
        if (!keepNextPick)
            ApplyResolvedModelSelectionToChat(chat, effort, contextWindowTier: null);

        // Native user input handler — wired to the existing question card UI.
        // Capture chat.Id in the closure so questions always target the owning chat,
        // even if the user switches to a different chat while this session is active.
        var inputHandlerChatId = chat.Id;
        Func<UserInputRequest, UserInputInvocation, Task<UserInputResponse>> userInputHandler = async (request, invocation) =>
        {
            var questionId = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<PendingQuestionAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            TrackPendingQuestion(inputHandlerChatId, questionId, tcs);

            var optionsList = request.Choices is { Count: > 0 } ? (IList<string>)request.Choices : Array.Empty<string>();
            var optionsJson = System.Text.Json.JsonSerializer.Serialize(optionsList.ToList(), Lumi.Models.AppDataJsonContext.Default.ListString);
            var freeText = request.AllowFreeform ?? true;

            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                    PresentPendingQuestion(
                        inputHandlerChatId,
                        questionId,
                        request.Question,
                        optionsList,
                        optionsJson,
                        freeText,
                        allowMultiSelect: false));

                var answer = await tcs.Task;
                await Dispatcher.UIThread.InvokeAsync(() =>
                    PersistQuestionAnswer(inputHandlerChatId, questionId, answer));
                return new Microsoft.Copilot.UserInputResponse
                {
                    Answer = answer.Text,
                    WasFreeform = answer.Author is null || !optionsList.Contains(answer.Text, StringComparer.Ordinal)
                };
            }
            finally
            {
                RemovePendingQuestion(questionId);
            }
        };

        // Resolve the BYOK provider for the selected model (if any). When the user has a BYOK
        // token selected, use its endpoint and model registration. A stale token must not
        // silently route through Copilot.
        var modelRoute = features.AcceptsAccountModels ? ResolveModelRouteForChat(selectedModel)
            : new SessionModelRoute(selectedModel, AgentRuntimeRegistry.ModelId(selectedModel), null, null, false);
        if (modelRoute.IsInvalidByok)
        {
            SetSessionSetupStatus(chat, Loc.Byok_Error_StaleModel);
            return false;
        }

        selectedModel = modelRoute.WireModelId;
        if (modelRoute.IsByok && !keepNextPick
            && !string.Equals(chat.LastModelUsed, modelRoute.SelectionToken, StringComparison.Ordinal))
        {
            chat.LastModelUsed = modelRoute.SelectionToken;
            _dataStore.MarkChatChanged(chat);
        }

        var disableGitHubCapi = _dataStore.Data.Settings.UseBYOKOnly;
        if (IsModelBlockedByByokOnlyFlag(modelRoute.SelectionToken))
        {
            // Non-BYOK model (no BYOK endpoint URL resolved) while the BYOK Only block is on. Refuse up
            // front with a clear error instead of letting the request reach GitHub's endpoints
            // (the chokepoint in CopilotService would also throw, but this gives a friendly,
            // localized message).
            SetSessionSetupStatus(chat, Loc.Byok_Error_ByokOnly);
            return false;
        }

        var providerSettingsVersion = _providerSettingsVersion;
        var sessionProviderCatalog = !features.AcceptsAccountModels ? ByokSessionCatalog.Empty : await ByokConfigHelper.BuildSessionCatalogAsync(
            _dataStore.Data.Settings,
            _secureKeyStore,
            modelRoute.SelectionToken,
            contextTier,
            ct);
        if (modelRoute.IsByok
            && !sessionProviderCatalog.ContainsModel(modelRoute.ProviderName, modelRoute.ByokModel!.Id))
        {
            SetSessionSetupStatus(chat, Loc.Byok_Error_StaleModel);
            return false;
        }

        // Give MCP setup its own budget, independent of account credential reads.
        using var sessionCts = mcpPlan.Servers is { Count: > 0 }
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        sessionCts?.CancelAfter(ResolveMcpSessionSetupTimeout(mcpPlan.UsesProxy));
        var sessionCt = sessionCts?.Token ?? ct;

        var allowBareSubagentAliases = disableGitHubCapi || service.IsExternalOnly;
        IReadOnlySet<string>? copilotModelNames = null;
        if (!allowBareSubagentAliases && sessionProviderCatalog.RegisteredModels.Count > 0)
        {
            try
            {
                var copilotModels = await service.GetModelsAsync(sessionCt);
                copilotModelNames = CollectCopilotSubagentModelNames(copilotModels);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.TraceWarning("[Chat] Copilot model catalog unavailable for subagent aliases: {0}", ex.Message);
            }
        }
        foreach (var agent in customAgents)
            if (ByokConfigHelper.ResolveSubagentModel(
                    sessionProviderCatalog.RegisteredModels, agent.Model, allowBareSubagentAliases, copilotModelNames) is { } registered)
                agent.Model = registered;
        var hooks = BuildSessionHooks(sessionProviderCatalog.RegisteredModels, allowBareSubagentAliases, copilotModelNames);
        AddTurnContextHook(chat, hooks);

        var initialSetupStatus = ResolveInitialSessionSetupStatus(
            hasPersistedSession: chat.RuntimeSessionId is not null,
            hasMcpServers: mcpPlan.Servers is { Count: > 0 });
        if (initialSetupStatus is not null)
            SetSessionSetupStatus(chat, initialSetupStatus);

        // Local helpers: capture the shared session-config arguments (system prompt, model,
        // tooling, MCP, reasoning/context settings, and the full BYOK provider catalog) so the
        // create/resume call sites below don't repeat the long argument list — they stay in sync
        // automatically on future signature changes.
        //
        // Discovery is enabled only from a resolved snapshot. Config discovery starts every server
        // not named in DisabledMcpServers, and that list is derived from the snapshot — so building
        // from an unresolved one would start the very servers the user deselected. Running without
        // discovery degrades the session; running with it on a partial view is unsafe.
        var capabilitiesResolved = !localApi && capabilities.IsComplete;
        var byokModelCapabilities = ByokConfigHelper.BuildModelCapabilitiesOverride(
            modelRoute.ByokModel,
            contextTier);
        var permissionHandler = BuildApprovalHandler(chat);
        // The runtime keeps no sandbox across a resume, so every create and resume sends it.
        var sandbox = features.HasSandbox
            ? await PrepareSessionSandboxAsync(chat, project, workDir, SandboxReadOnlyRoots(capabilities, project), ct)
            : null;

        // Copilot and BYOK models use the same config shape: sessionModel carries either the
        // provider-qualified BYOK ID (lumi-byok-{endpoint}/{id}) or the Copilot selection token.
        var sessionModel = !features.AcceptsAccountModels ? modelRoute.WireModelId
            : modelRoute.IsByok ? modelRoute.SessionModelId : modelRoute.SelectionToken;

        void Configure(SessionOptionsBase config, ManagedSettings? askLayer)
        {
            // Account routing can rewrite model tokens. Other runtimes own their IDs verbatim.
            if (!features.AcceptsAccountModels)
                config.Model = sessionModel;
            config.Policy.ManagedSettings = askLayer;
            // Some agents are started differently for each mode, so they have to know it from the start.
            config.Permissions.Mode = NativeApprovalMode(chat, features);
#pragma warning disable GHCP001 // Image generation and the sandbox are experimental Copilot SDK options.
            config.Tools.ImageGeneration = imageGeneration;
            config.Permissions.Sandbox = sandbox;
#pragma warning restore GHCP001
            SessionConfigBuilder.ApplyLocalApiScope(config, chat);
        }

        CreateSessionOptions BuildCreateConfig(ManagedSettings? askLayer)
        {
            var config = SessionConfigBuilder.Build(
                systemPrompt, sessionModel, workDir, mcpPlan, skillRoots, customAgents, customTools,
                effort, userInputHandler, permissionHandler, hooks, agentName, contextTier,
                enableCapabilityDiscovery: capabilitiesResolved, skillProvider: skillProvider,
                pluginDirectories: capabilities.SessionPluginRoots,
                byokCatalog: sessionProviderCatalog,
                disableGitHubCapi: disableGitHubCapi || !features.AcceptsAccountModels,
                promptDetail: promptDetail);
            Configure(config, askLayer);
            return config;
        }

        ResumeSessionOptions BuildResumeConfig(ManagedSettings? askLayer)
        {
            var config = SessionConfigBuilder.BuildForResume(
                systemPrompt, sessionModel, workDir, mcpPlan, skillRoots, customAgents, customTools,
                effort, userInputHandler, permissionHandler, hooks, agentName, contextTier,
                enableCapabilityDiscovery: capabilitiesResolved, skillProvider: skillProvider,
                pluginDirectories: capabilities.SessionPluginRoots,
                byokCatalog: sessionProviderCatalog,
                disableGitHubCapi: disableGitHubCapi || !features.AcceptsAccountModels,
                promptDetail: promptDetail);
            Configure(config, askLayer);
            config.Canvases.Open = EmbeddedAppData.SavedOpenCanvases(chat, _dataStore.GetAppMessages(chat));
            return config;
        }

        var savedId = chat.RuntimeSessionId;
        if (CachedSession(chat.Id) is { } cached && cached.SessionId == savedId)
        {
            // Release an attached handle before reopening its ID. A handle already detached
            // for recovery, on the other hand, stays alive until the replacement adopts it.
            InvalidateLocalSessionCache(chat);
            if (_sessionsPendingResume.Remove(chat.Id, out var detached))
                _ = TrackSessionRelease(chat.Id, detached);
        }
        if (savedId is not null)
            await AwaitPendingSessionReleaseAsync(chat.Id, sessionCt);
        _sessionMcpPlans[chat.Id] = mcpPlan;

        async Task<IAgentSession> OpenWithApprovalsAsync(string? resumeId)
        {
            for (var attempt = 1; ; attempt++)
            {
                var askLayer = BuildApprovalAskLayer(chat, mcpPlan);
                var session = resumeId is null
                    ? await service.CreateSessionAsync(BuildCreateConfig(askLayer), sessionCt)
                    : await service.ResumeSessionAsync(resumeId, BuildResumeConfig(askLayer), sessionCt);
                var abandoned = _isDisposed || sessionCt.IsCancellationRequested || !_dataStore.Data.Chats.Contains(chat);
                if (abandoned || !CanSandbox(chat, session.Capabilities))
                {
                    var release = TrackSessionRelease(chat.Id, session);
                    pendingMcpProxyPlan?.ReleaseRejectedSession(release, McpProxyLeaseReleaseGracePeriod);
                    if (abandoned)
                        throw new OperationCanceledException(sessionCt);
                    throw new InvalidOperationException(Loc.Get("AgentRuntime_Sandbox", owner.Name));
                }
                await PrepareSessionPermissionsAsync(session, chat, askLayer, sessionCt);
                // Some approvals are fixed when a session starts, and the user can pick others while it does.
                if (session.IsConnected && HasCurrentAskLayer(chat) || attempt == 3)
                    return session;
                _ = TrackSessionRelease(chat.Id, session);
                await AwaitPendingSessionReleaseAsync(chat.Id, sessionCt);
            }
        }

        async Task<bool> OpenAsync(string? resumeId)
        {
            var session = await OpenWithApprovalsAsync(resumeId);
            await PrepareResponseDetailAsync(session, chat, sessionCt);

            var replaced = savedId is not null && resumeId is null;
            var tracksCredits = features.AcceptsAccountModels && !disableGitHubCapi && !modelRoute.IsByok;
            void RecordSession()
            {
                if (resumeId is null && session.Capabilities.PersistsOnCreate)
                {
                    chat.RuntimeSessionId = session.SessionId;
                    BeginCopilotUsageSession(chat, session.SessionId, tracksCredits, replaced);
                }
                else if (resumeId is not null && tracksCredits && chat.ForkedFromChatId is not null && chat.CopilotCreditUsage is null)
                    chat.CopilotCreditUsage = new(session.SessionId, EarlierPartial: true, InheritedNanoAiu: null);
                _dataStore.MarkChatChanged(chat);
            }

            if (!TryPublishSession(session, chat, workDir, mcpPlan, pendingMcpProxyPlan, beforeAttach: RecordSession))
                return false;

            var runtime = GetOrCreateRuntimeState(chat.Id);
            runtime.SessionForComputerQuestion = computerQuestion;
            // My Lumi can keep this runtime state while moving away from Copilot.
            runtime.ProviderSettingsVersion = features.AcceptsAccountModels ? providerSettingsVersion : null;
            runtime.SessionDisableGitHubCapi = features.AcceptsAccountModels && disableGitHubCapi;
            runtime.SessionPromptDetail = promptDetail;
            runtime.RegisteredByokModelIds = features.AcceptsAccountModels
                ? sessionProviderCatalog.RegisteredModels
                    .Select(static model => model.Id)
                    .ToHashSet(StringComparer.Ordinal)
                : null;
            if (features.AcceptsAccountModels && (providerSettingsVersion != _providerSettingsVersion
                || disableGitHubCapi != _dataStore.Data.Settings.UseBYOKOnly))
            {
                InvalidateSessionConfiguration(chat);
                return false;
            }
            if (!preserveMcpSelection)
                ApplySessionDiscoveredConnectors(chat, capabilities, mcpPlan, startingMessage);
            if (resumeId is not null && chat.CopilotCreditUsage is { InheritedNanoAiu: null } forkUsage
                && forkUsage.SessionId == session.SessionId && features.AcceptsAccountModels)
                await RefreshChatCopilotUsageAsync(chat, session, sessionCt, beforeForkWork: true);

            if (session.Capabilities.HasSandbox && !await CatchUpSessionSandboxAsync(chat))
                return false;
            await RestorePendingPermissionsAsync(session, chat, sessionCt);

            // For queued models a resume sets only a preference. Apply it before the connector wait,
            // which can outlast the setup timeout while the user signs in.
            if (resumeId is not null && features.HasModelQueue && !string.IsNullOrWhiteSpace(selectedModel)
                && (modelRoute.IsByok || !session.HasTrackedAccount))
            {
                try
                {
                    await session.SetModelAsync(
                        modelRoute.SessionModelId!,
                        SessionConfigBuilder.CreateSetModelOptions(
                            modelRoute.SelectionToken, effort, contextTier, byokModelCapabilities, modelRoute.ByokModel),
                        sessionCt);
                }
                catch (Exception ex) when (!CopilotModelCatalog.IsAutoTierSelection(modelRoute.SelectionToken))
                {
                    // Keep the resumed session and its history; a send verifies the model again.
                    Trace.TraceWarning("[Chat] Could not restore the resumed session's model: {0}", ex.Message);
                }
            }
            if (mcpPlan.Servers.Count > 0)
            {
                if (resumeId is not null)
                    SetSessionSetupStatus(chat, Loc.Status_ConnectingMcp);
                await BeginMcpServerStatusCheckAsync(
                    session, chat.Id, mcpPlan.Servers, mcpPlan.UsesProxy, holdForConnectorSignIn, ct);
            }
            if (replaced)
                await SaveChatAsync(chat, saveIndex: true);
            _staleBackgroundJobPromptChats.Remove(chat.Id);
            return true;
        }

        try
        {
            for (var attempt = 0; savedId is not null; attempt++)
            {
                SetSessionSetupStatus(chat, attempt > 0 ? Loc.Status_Reconnecting : Loc.Status_Resuming);
                try
                {
                    return await OpenAsync(savedId);
                }
                catch (Exception ex) when (!sessionCt.IsCancellationRequested && !_isDisposed
                    && _dataStore.Data.Chats.Contains(chat) && (service.CanRetryResume(ex) || service.CanReplaceMissingSession(ex)))
                {
                    if (!await service.IsHealthyAsync(TimeSpan.FromSeconds(2)))
                        await TryReconnectAsync(service, ct);
                    if (attempt < 2 && service.CanRetryResume(ex))
                    {
                        await Task.Delay(500 * (attempt + 1), ct);
                        continue;
                    }
                    if (!allowCreateFallback)
                    {
                        Trace.TraceWarning("[Chat] Could not resume chat {0}: {1}", chat.Id, ex.Message);
                        return false;
                    }
                    // Only the session's owner can confirm that its saved history is gone.
                    if (!service.CanReplaceMissingSession(ex))
                        throw;
                    SetSessionSetupStatus(chat, mcpPlan.Servers.Count > 0 ? Loc.Status_ConnectingMcp : Loc.Status_SessionExpired);
                    // A runtime that saves its session with the first message mustn't keep the lost one's id until then.
                    if (!features.PersistsOnCreate)
                        chat.RuntimeSessionId = null;
                    break;
                }
            }
            return await OpenAsync(null);
        }
        catch (OperationCanceledException) when (sessionCts is not null && sessionCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException(CopilotService.McpSetupTimeoutMessage);
        }
    }

    private async Task PrepareResponseDetailAsync(IAgentSession session, Chat chat, CancellationToken ct)
    {
        try
        {
            if (!await session.SetResponseDetailAsync(_dataStore.Data.Settings.ResponseDetail, ct))
                throw new InvalidOperationException(Loc.Get("ResponseDetail_ApplyFailed"));
        }
        catch
        {
            _ = TrackSessionRelease(chat.Id, session);
            throw;
        }
    }

    public async Task LoadChatAsync(Chat chat, CancellationToken cancellationToken = default)
    {
        var (requestId, loadCts) = BeginChatLoad(cancellationToken);
        var loadToken = loadCts.Token;
        var previousChat = CurrentChat?.Id != chat.Id ? CurrentChat : null;

        if (CurrentChat?.Id == chat.Id && chat.Messages.Count > 0)
        {
            try
            {
                await _dataStore.LoadChatMessagesAsync(chat, loadToken);
                var settledJobRuns = SettleInterruptedJobRuns(chat);
                if ((!OwnsLiveChat(chat.Id) && InteractionHistory.SettleInterrupted(chat)) || settledJobRuns)
                {
                    _dataStore.MarkChatChanged(chat);
                    await SaveChatAsync(chat, saveIndex: false, cancellationToken: loadToken);
                }

                if (loadToken.IsCancellationRequested || !IsCurrentChatLoad(requestId, loadCts))
                    return;

                _suggestionDisplayChatId = chat.Id;
                if (IsDisplayedSurface)
                    chat.HasUnreadMessages = false;
                RestorePausedSendQueue(chat);
                SynchronizeDisplayedMessagesFromChat(chat, forceRebuild: true);
                RestoreSuggestionsForChat(chat);
                SweepInactiveChatStates();
            }
            finally
            {
                lock (_chatLoadSync)
                {
                    if (ReferenceEquals(_chatLoadCts, loadCts))
                    {
                        _chatLoadCts = null;
                        IsLoadingChat = false;
                    }
                }

                loadCts.Dispose();
            }

            return;
        }

        if (CurrentChat?.Id != chat.Id)
        {
            _suggestionDisplayChatId = chat.Id;
            if (IsEditingMessage)
                CancelComposerEditInternal(restoreComposer: true, focusComposer: false);
            EndCompanionEdit();

            // Save unsent composer draft for the chat we're leaving
            var leavingId = CurrentChat?.Id ?? Guid.Empty;
            if (!string.IsNullOrEmpty(PromptText))
                _chatDrafts[leavingId] = PromptText!;
            else
                _chatDrafts.Remove(leavingId);

            BrowserHideRequested?.Invoke();
            DiffHideRequested?.Invoke();
            CloseApp();
            CloseFilePreview();
            ClearSuggestions();
        }

        IsLoadingChat = true;
        try
        {
            // Read the chat's live tail (its newest exchange); older history stays in the database.
            await _dataStore.LoadChatMessagesAsync(chat, loadToken);
            var settledJobRuns = SettleInterruptedJobRuns(chat);
            if ((!OwnsLiveChat(chat.Id) && InteractionHistory.SettleInterrupted(chat)) || settledJobRuns)
            {
                _dataStore.MarkChatChanged(chat);
                await SaveChatAsync(chat, saveIndex: false, cancellationToken: loadToken);
            }

            if (loadToken.IsCancellationRequested || !IsCurrentChatLoad(requestId, loadCts))
                return;

            // Only the older exchanges' outline is needed until the viewport asks for their content.
            await _history.LoadAsync(chat, GetChatOrigin(chat), loadToken);
            if (loadToken.IsCancellationRequested || !IsCurrentChatLoad(requestId, loadCts))
                return;

            RestorePausedSendQueue(chat);

            // Yield so the UI thread can render the loading overlay before heavy synchronous work
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);

            // Reuse the cached session only while the current CLI connection can still talk to it.
            // Inactive chats are evicted separately, and AutoRestart can still leave stale session handles.
            _activeSession = await TryGetReusableCachedSessionAsync(chat, loadToken);

            // Clear pending state from any previous chat
            _pendingSkillInjections.Clear();
            _pendingExternalSkillInjections.Clear();
            _activeExternalSkillNames.Clear();

            // Restore real runtime state for this session/chat
            var runtime = GetOrCreateRuntimeState(chat.Id);
            ApplyKnownContextTokenLimit(chat, runtime, ResolveSelectedModelForChat(chat), updateDisplayed: false);
            IsBusy = runtime.IsBusy;
            IsStreaming = runtime.IsStreaming;
            StatusText = runtime.StatusText;
            IsSessionActive = runtime.IsSessionActive;
            TotalInputTokens = runtime.TotalInputTokens;
            TotalOutputTokens = runtime.TotalOutputTokens;
            ContextCurrentTokens = runtime.ContextCurrentTokens;
            ContextTokenLimit = runtime.ContextTokenLimit;
            // The browser toggle/panel follow the live BrowserService, which persists across chat
            // switches, so derive visibility from the service rather than the transient runtime flag.
            HasUsedBrowser = _chatBrowserServices.ContainsKey(chat.Id);

            _isBulkLoadingMessages = true;
            try
            {
                var unverifiedTail = MarkUnownedTailSubagentsUnverified(chat);
                Messages.Clear();
                foreach (var msg in GetDisplayMessagesForChat(chat))
                    Messages.Add(new ChatMessageViewModel(msg));

                CurrentChat = chat;
                // Jobs also load hidden surfaces. A window opening one later acknowledges it in AddDisplayHost.
                if (IsDisplayedSurface)
                    chat.HasUnreadMessages = false;

                // Restore unsent composer draft for this chat
                PromptText = _chatDrafts.TryGetValue(chat.Id, out var draft) ? draft : "";
                RestoreSuggestionsForChat(chat);

                if (previousChat is not null)
                {
                    var previousRuntime = GetOrCreateRuntimeState(previousChat.Id);
                    if (!previousRuntime.IsBusy && !previousRuntime.IsStreaming)
                        QueueSaveChat(previousChat, saveIndex: false, releaseIfInactive: true);
                }

                // Release all non-active, non-busy runtime states that may have
                // accumulated (e.g. from chats the user left while they were streaming).
                SweepInactiveChatStates();

                // If this chat's browser was left open, restore its panel (after CurrentChat is set
                // so ActiveChatId is already updated when the MainWindow handler runs). A live browser
                // service outlives a closed panel, so gate on IsBrowserOpen to avoid reopening a browser
                // the user closed.
                if (_chatBrowserServices.ContainsKey(chat.Id) && IsBrowserOpen)
                    BrowserShowRequested?.Invoke(chat.Id);

                // Rebuild transcript items from the fully loaded message list before
                // re-enabling live incremental transcript processing.
                RebuildTranscript();
                if (unverifiedTail)
                    QueueSaveChat(chat, saveIndex: false);
                // The Workspace and Agents index list older exchanges too; read their rows.
                StartWorkspaceHistoryLoad(chat);
            }
            finally
            {
                _isBulkLoadingMessages = false;
            }

            // Restore active skills from chat
            ActiveSkillIds.Clear();
            _activeExternalSkillNames.Clear();
            ActiveSkillChips.Clear();
            foreach (var skillId in chat.ActiveSkillIds)
                ActiveSkillIds.Add(skillId);
            foreach (var skillName in chat.ActiveExternalSkillNames)
                _activeExternalSkillNames.Add(skillName);
            RefreshActiveSkillChipsFromState();

            // Restore active MCP servers from chat (default to all available for older chats with no saved selection)
            ActiveMcpServerNames.Clear();
            ActiveMcpChips.Clear();
            var capabilitySnapshot = GetCapabilities(chat);
            var availableMcpByName = new Dictionary<string, CapabilityDescriptor>(StringComparer.OrdinalIgnoreCase);
            foreach (var server in capabilitySnapshot.UserInvocable(CapabilityKind.McpServer))
                availableMcpByName.TryAdd(server.Name, server);

            void AddActiveMcp(string name, CapabilityDescriptor? server)
            {
                if (ActiveMcpServerNames.Contains(name))
                    return;

                ActiveMcpServerNames.Add(name);
                ActiveMcpChips.Add(WithMcpIssue(ToMcpChip(name, server)));
            }

            if (chat.HasExplicitMcpServerSelection || chat.ActiveMcpServerNames.Count > 0)
            {
                // Keep a saved name even when the catalog has not resolved it yet: Copilot discovery
                // may still be in flight, and dropping it here would silently lose the selection.
                foreach (var name in chat.ActiveMcpServerNames)
                    AddActiveMcp(name, availableMcpByName.GetValueOrDefault(name));
            }
            else
            {
                // Older chats did not store whether an empty list was intentional, so default them
                // to every capability the pipeline currently offers.
                foreach (var server in availableMcpByName.Values)
                    AddActiveMcp(server.Name, server);
            }

            // Restore active agent from chat
            ActiveAgent = chat.AgentId.HasValue
                ? _dataStore.Data.Agents.FirstOrDefault(a => a.Id == chat.AgentId.Value)
                : null;

            // Restore SDK agent selection
            SelectedSdkAgentName = chat.SdkAgentName;

            // Restore per-chat model selection (falls back to global preferred model)
            ApplyModelSelection(
                chat.LastModelUsed ?? _dataStore.Data.Settings.PreferredModel,
                chat.LastReasoningEffortUsed ?? _dataStore.Data.Settings.ReasoningEffort,
                chat.LastContextWindowTierUsed ?? _dataStore.Data.Settings.ContextWindowTier);

            // Git status can be slow in large repos/worktrees. Do not keep the chat
            // loading overlay up after the transcript is already interactive.
            QueueRefreshCodingProjectState();

            _historyPlanCard = null;
            if (_activeSession is not null)
            {
                _ = RefreshPlanAsync(chat);
            }
            else if (!string.IsNullOrWhiteSpace(chat.PlanContent))
            {
                // Restore plan from persisted data (no active session, e.g. after restart)
                HasPlan = true;
                PlanContent = chat.PlanContent;
                RestorePlanCard();
            }
            else
            {
                HasPlan = false;
                PlanContent = null;
            }

            // Paint immediately from live Lumi data and cached discovery, then refresh this context
            // without making chat opening (or forking) wait on the Copilot runtime.
            RefreshComposerCatalogs();
            QueueCapabilityRefresh(BuildCapabilityQuery(), forceRefresh: true);
        }
        catch (OperationCanceledException) when (loadToken.IsCancellationRequested)
        {
            // A newer chat selection or external cancellation superseded this load.
            if (IsCurrentChatLoad(requestId, loadCts))
                _suggestionDisplayChatId = CurrentChat?.Id;
        }
        finally
        {
            lock (_chatLoadSync)
            {
                if (ReferenceEquals(_chatLoadCts, loadCts))
                {
                    _chatLoadCts = null;
                    IsLoadingChat = false;
                }
            }
            loadCts.Dispose();
        }
    }

    /// <summary>Refreshes plan state for a chat when a session is available.</summary>
    private async Task RefreshPlanAsync(Chat chat)
    {
        if (_activeSession is not { } session) return;
        try
        {
            var (exists, content) = await session.ReadSessionPlanAsync();
            if (_activeSession != session || CurrentChat != chat) return;
            HasPlan = exists;
            PlanContent = content;
            if (exists)
                RestorePlanCard();
        }
        catch { /* best effort */ }
    }

    /// <summary>Stages a plan card for insertion at end of the current turn via TranscriptBuilder.</summary>
    private void StagePlanCard(string statusText)
    {
        _transcriptBuilder.SetPendingPlanCard(statusText, () => PlanShowRequested?.Invoke());
    }

    /// <summary>
    /// Opens a loaded skill's markdown as the Workspace's skill page.
    /// Invoked when the user clicks a skill chip in the transcript.
    /// </summary>
    public void OpenSkillPreview(SkillReference? skill)
    {
        if (skill is null || string.IsNullOrWhiteSpace(skill.Name))
            return;

        SkillPreviewTitle = skill.Name;
        SkillPreviewContent = ResolveSkillMarkdown(skill);
        SkillShowRequested?.Invoke();
    }

    /// <summary>Resolves the markdown body for a skill chip — internal skills first, then external catalog skills.</summary>
    internal string ResolveSkillMarkdown(SkillReference skill)
    {
        var internalSkill = _dataStore.Data.Skills
            .FirstOrDefault(s => s.Name.Equals(skill.Name, StringComparison.OrdinalIgnoreCase));
        if (internalSkill is not null)
        {
            if (!string.IsNullOrWhiteSpace(internalSkill.Content))
                return internalSkill.Content;
            return string.IsNullOrWhiteSpace(internalSkill.DisplayDescription)
                ? Loc.Chat_SkillHasNoContent
                : internalSkill.DisplayDescription;
        }

        // Content captured from the SDK's skill.invoked event renders directly — this is the only
        // path that works for builtin/plugin/remote skills, which have no SKILL.md to re-discover.
        if (!string.IsNullOrWhiteSpace(skill.Content))
            return skill.Content;

        var externalSkill = GetCapabilities().FindSkill(skill.Name);
        if (externalSkill is not null)
        {
            if (!string.IsNullOrWhiteSpace(externalSkill.Content))
                return externalSkill.Content;

            // The runtime reports a skill's location but not its body, so render the exact file it
            // named. This reads one known path for display only — it is not discovery.
            if (CapabilityContent.TryReadBody(externalSkill, out var body))
                return body;

            if (!string.IsNullOrWhiteSpace(externalSkill.Description))
                return externalSkill.Description;
        }

        return string.IsNullOrWhiteSpace(skill.Description)
            ? Loc.Chat_SkillContentUnavailable
            : skill.Description;
    }

    public void ClearChat()
    {
        CancelVoice();
        lock (_chatLoadSync)
        {
            _chatLoadRequestId++;
            try { _chatLoadCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (IsEditingMessage)
            CancelComposerEditInternal(restoreComposer: true, focusComposer: false);
        EndCompanionEdit();

        // Save unsent composer draft for the chat we're leaving
        var leavingId = CurrentChat?.Id ?? Guid.Empty;
        if (!string.IsNullOrEmpty(PromptText))
            _chatDrafts[leavingId] = PromptText!;
        else
            _chatDrafts.Remove(leavingId);

        BrowserHideRequested?.Invoke();
        DiffHideRequested?.Invoke();
        PlanHideRequested?.Invoke();
        SkillHideRequested?.Invoke();
        SubagentRunHideRequested?.Invoke();
        CloseApp();
        CloseFilePreview();
        HasUsedBrowser = false;
        Workspace.Category = WorkspaceCategory.All;

        // Detach from the visible chat; inactive chat state is released later when it is safe.
        _activeSession = null;
        _suggestionDisplayChatId = null;
        ClearSuggestions();

        _history.Reset();
        ResetWorkspaceHistory();
        Messages.Clear();
        TranscriptTurns.Clear();
        _transcriptBuilder.ResetState();
        CurrentChat = null;
        QueueRefreshCodingProjectState();
        IsBusy = false;
        IsSessionActive = false;
        IsStreaming = false;
        TotalInputTokens = 0;
        TotalOutputTokens = 0;
        ContextCurrentTokens = 0;
        ContextTokenLimit = 0;
        ActiveSkillIds.Clear();
        ActiveSkillChips.Clear();
        // Clearing the chips raises Reset, which the collection handler treats as user curation.
        // Suppress it: this is teardown, not a choice the user made about the next draft.
        _suppressActiveMcpCollectionSync = true;
        try
        {
            ActiveMcpServerNames.Clear();
            ActiveMcpChips.Clear();
        }
        finally
        {
            _suppressActiveMcpCollectionSync = false;
        }
        PendingAttachments.Clear();
        PendingAttachmentItems.Clear();
        AvailableFileSuggestions = null;
        _fileSearchCts?.Cancel();
        _fileSearchCts?.Dispose();
        _fileSearchCts = null;
        PopulateDefaultMcps();
        // A fresh draft starts uncurated, so newly discovered servers are offered again. Set this
        // after the collections settle: clearing and repopulating them would otherwise flip it.
        _draftMcpSelectionCurated = false;
        _pendingProjectId = null;
        _pendingSkillInjections.Clear();
        _pendingExternalSkillInjections.Clear();
        _activeExternalSkillNames.Clear();
        StatusText = "";
        ActiveAgent = null;
        RestoreDefaultModelSelection();

        // Reset plan/SDK agent state
        HasPlan = false;
        PlanContent = null;
        SkillPreviewContent = null;
        ResetSubagentRunState();
        SelectedSdkAgentName = null;
        SdkAgentChips.Clear();

        // Restore unsent composer draft for the "new chat" state
        PromptText = _chatDrafts.TryGetValue(Guid.Empty, out var draft) ? draft : "";

        SyncComposerProjectSelectionFromState();
        RefreshProjectBadge();
    }

    /// <summary>
    /// Called when MCP server config changes so the next Copilot session create/resume uses the updated MCP catalog.
    /// </summary>
    public void InvalidateMcpSession()
    {
        if (CurrentChat is null)
            return;

        // The session is rebuilt with the new connector setup, so every connector is tried again.
        MarkMcpIssuesRetrying(CurrentChat.Id);
        InvalidateSessionConfiguration();
        _pendingSkillInjections.Clear();
    }

    /// <summary>
    /// Called when project settings change so the next message resumes the existing session
    /// with updated project instructions, context folders, file-based skills/agents, and MCPs.
    /// </summary>
    public void InvalidateProjectSession()
    {
        if (CurrentChat is null)
            return;

        InvalidateSessionConfiguration();
        _pendingSkillInjections.Clear();
    }

    /// <summary>
    /// Refreshes agent definitions and Lumi-injected tools while preserving the resumable Copilot session history.
    /// Busy turns finish on their existing configuration; the refresh is consumed before the next send.
    /// </summary>
    public void InvalidateAgentSession() => InvalidateSessionConfiguration();

    /// <summary>
    /// Refreshes the system prompt while preserving the resumable Copilot session history.
    /// Busy turns finish with the previous prompt; the new prompt is used on the next send.
    /// </summary>
    public void InvalidateSystemPromptSession() => InvalidateSessionConfiguration();

    // Apply the new level on a clean resume after any current work finishes.
    public void InvalidateResponseDetailSession() => InvalidateSessionConfiguration();

    // Apply the new prompt & tool detail level on a clean resume after any current work finishes.
    public void InvalidatePromptDetailSession() => InvalidateSessionConfiguration();

    internal PromptDetailLevel ResolveEffectivePromptDetail(Chat chat, string? selectedModel = null)
    {
        // The local API builds its own prompt and offers no Lumi tools, so no level applies to it.
        if (chat.LocalApiKeyId is not null)
            return PromptDetailLevel.Full;

        var modelRoute = ResolveModelRouteForChat(selectedModel ?? ResolveSelectedModelForChat(chat));
        return PromptDetailPolicy.Resolve(
            _dataStore.Data.Settings,
            AgentFor(chat),
            modelRoute.ByokModel,
            chat.IsCompanion);
    }

    /// <summary>True when the chat's session opened with another level than its agent and model now call for.</summary>
    private bool HasPromptDetailMismatch(Chat chat, string? requestedModel = null)
        => CachedSession(chat.Id) is not null
           && _runtimeStates.TryGetValue(chat.Id, out var runtime)
           && runtime.SessionPromptDetail is { } sessionLevel
           && sessionLevel != ResolveEffectivePromptDetail(chat, requestedModel);

    internal void OnByokConfigurationChanged()
    {
        _providerSettingsVersion++;
        foreach (var chatId in _sessionCache.Keys.ToArray())
            if (CachedSession(chatId)?.Capabilities.AcceptsAccountModels == true && _runtimeStates.TryGetValue(chatId, out var runtime) && runtime.Chat is { } chat)
                InvalidateSessionConfiguration(chat);
    }

    internal void OnUseByokOnlyChanged()
    {
        OnByokConfigurationChanged();
        if (_dataStore.Data.Settings.UseBYOKOnly)
        {
            // Idle handles were released above. Don't let the sessions still doing work
            // start another Copilot call while waiting for their same-ID refresh, and drop
            // any queued Copilot model switch that is now blocked.
            foreach (var chatId in _sessionCache.Keys.ToArray())
            {
                if (!_runtimeStates.TryGetValue(chatId, out var runtime) || runtime.Chat is not { } chat)
                    continue;
                if (CachedSession(chatId) is { Capabilities.AcceptsAccountModels: true } session)
                {
                    if (runtime.PendingModelSwitch is { } pending
                        && !ByokConfigHelper.IsByokModel(pending.SelectionToken))
                    {
                        runtime.PendingModelSwitch = null;
                        if (pending.QueueIds.Count > 0)
                            _ = session.RemoveQueuedSwitchAsync(pending.QueueIds);
                        NotifyModelSwitchChanged(chatId);
                    }
                    if (!runtime.SessionDisableGitHubCapi)
                        _ = DisableCopilotInferenceAsync(chat, session);
                }
            }
        }
        RefreshComposerRunOptions();
        OnPropertyChanged(nameof(AgentNotice));
        if (IsModelBlockedByByokOnlyFlag(SelectedModel))
            StatusText = Loc.Byok_Error_ByokOnly;
        else if (string.Equals(StatusText, Loc.Byok_Error_ByokOnly, StringComparison.Ordinal))
            StatusText = string.Empty;
        NotifyCopilotCreditUsageChanged();
    }

    private async Task DisableCopilotInferenceAsync(Chat chat, IAgentSession session)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (await session.DisableGitHubInferenceAsync(timeout.Token).WaitAsync(timeout.Token))
                return;
            Trace.TraceWarning("[Chat] The runtime rejected disabling Copilot inference for {0}.", chat.Id);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Chat] Could not disable Copilot inference for {0}: {1}", chat.Id, ex.Message);
        }

        if (_dataStore.Data.Settings.UseBYOKOnly
            && CachedSession(chat.Id) == session
            && IsChatRuntimeActive(chat.Id))
        {
            await StopGenerationInternal(chat, resolvePendingSteersAsFailed: true);
        }
    }

    private void InvalidateSessionConfiguration()
    {
        if (CurrentChat is not { } chat)
            return;

        InvalidateSessionConfiguration(chat);
    }

    private void InvalidateSessionConfiguration(Chat chat)
    {
        if (OwnsLiveChat(chat.Id))
        {
            _pendingSessionReconfigurations.Add(chat.Id);
            return;
        }

        if (chat.RuntimeSessionId is null)
            return;

        ReconfigureSession(chat);
    }

    /// <summary>
    /// Called when the current chat's project assignment was changed from outside the composer
    /// (e.g. moved between projects via the sidebar context menu). Mirrors the refresh performed by
    /// <see cref="SetProjectId"/>/<see cref="ClearProjectId"/> so the live surface stays in sync:
    /// reconfigures the session so the next turn uses the new project's system prompt and working
    /// directory, updates the composer project chip/selection, and rescans project-scoped catalogs.
    /// </summary>
    public void OnCurrentChatProjectChangedExternally()
    {
        if (CurrentChat is null)
            return;

        // A busy turn finishes on its current configuration. The next send resumes the same server
        // session with the new project context; an idle session is released immediately for that
        // same-ID resume. No-session chats simply build from the new project on first send.
        InvalidateProjectSession();
        // The project's approvals and sandbox apply at once, as a mode chosen in the picker does.
        ApplyPoliciesToLiveSession(CurrentChat);

        SyncComposerProjectSelectionFromState();
        RefreshProjectBadge();
        RefreshCapabilities();
        RefreshActiveSkillChipsFromState();
        QueueRefreshCodingProjectState();
    }

    /// <summary>
    /// A chat this surface runs but isn't showing moved to another project. Like the open chat, its
    /// session takes the project's approvals and sandbox at once, and its folder and instructions with
    /// its next turn.
    /// </summary>
    public void OnBackgroundChatProjectChanged(Chat chat)
    {
        if (CachedSession(chat.Id) is null)
            return;
        InvalidateSessionConfiguration(chat);
        ApplyPoliciesToLiveSession(chat);
    }

    /// <summary>Discards the current chat's session so a fresh one is created on the next message.</summary>
    private void InvalidateCurrentSession()
    {
        if (CurrentChat is null) return;
        var chatId = CurrentChat.Id;

        _pendingSessionReconfigurations.Remove(chatId);
        CancelPendingQuestions(CurrentChat);
        ReleaseSessionResources(chatId, cancelActiveRequest: true);
        RemoveSuggestionTracking(chatId);
        CurrentChat.RuntimeSessionId = null;
        ResetContextForSessionInvalidation(CurrentChat);
        _dataStore.MarkChatChanged(CurrentChat);
        _activeSession = null;
    }

    /// <summary>Discards <paramref name="chat"/>'s session so a fresh one is created on its next message, shown or not.</summary>
    private void InvalidateChatSession(Chat chat)
    {
        if (CurrentChat?.Id == chat.Id)
        {
            InvalidateCurrentSession();
            return;
        }

        _pendingSessionReconfigurations.Remove(chat.Id);
        CancelPendingQuestions(chat);
        ReleaseSessionResources(chat.Id, cancelActiveRequest: true);
        RemoveSuggestionTracking(chat.Id);
        chat.RuntimeSessionId = null;
        ResetContextForSessionInvalidation(chat);
        _dataStore.MarkChatChanged(chat);
    }

    private void ScheduleStoredSessionRecovery(Chat chat, IReadOnlyList<ChatMessage> retainedContext)
    {
        // A canceled pre-send recovery can leave user bubbles after the saved error.
        var retainedTail = retainedContext.LastOrDefault(static message => message.Role != "user");
        if (retainedTail is { Role: "error" }
            && _agentRuntimes.ForChat(chat).Service?.ClassifyPersistedSendFailure(
                retainedTail.FailureDisposition, retainedTail.Content).RequiresSessionRebuild == true)
        {
            _pendingSessionInvalidations.Add(chat.Id);
        }
    }

    internal bool ConsumePendingSessionInvalidation(Chat chat, string? requestedModel = null)
    {
        var moves = AgentRuntimeRegistry.Moves(chat, requestedModel);
        if (_pendingSessionInvalidations.Remove(chat.Id) || moves)
        {
            _pendingSessionReconfigurations.Remove(chat.Id);
            if (CurrentChat?.Id == chat.Id || !string.IsNullOrWhiteSpace(chat.RuntimeSessionId))
                InvalidateChatSession(chat);

            if (moves)
            {
                chat.AgentRuntimeId = AgentRuntimeRegistry.RuntimeId(requestedModel ?? chat.LastModelUsed);
                // One it had there before hasn't heard what was said since.
                chat.RuntimeSessionId = null;
                // Opening can fail (for example, sign-in). A retry is still a handover, even after a restart.
                chat.NeedsCompanionHandover = true;
            }
            return true;
        }

        if (!_pendingSessionReconfigurations.Remove(chat.Id) && !HasPromptDetailMismatch(chat, requestedModel))
            return false;

        ReconfigureSession(chat);
        return true;
    }

    private bool HasPendingSessionRefresh(Guid chatId)
        => _pendingSessionInvalidations.Contains(chatId)
           || _pendingSessionReconfigurations.Contains(chatId);

    private bool HasActiveSessionConfigurationConflict(Chat chat, string? requestedModel = null)
        => HasWorkSendsWaitFor(chat.Id)
           && (_pendingSessionInvalidations.Contains(chat.Id) || AgentRuntimeRegistry.Moves(chat, requestedModel)
               || ((_pendingSessionReconfigurations.Contains(chat.Id) || HasPromptDetailMismatch(chat, requestedModel))
                   && (IsAssistantBusy(chat.Id) || !CapabilitiesFor(chat).KeepsWorkOnReopen))
               || (_runtimeStates.TryGetValue(chat.Id, out var runtime)
                   && HasRunningTurnProviderMismatch(chat, runtime, requestedModel))
               || CachedSession(chat.Id)?.WouldChangeAccount(requestedModel ?? ResolveSelectedModelForChat(chat)) == true);

    private void ReconfigureSession(Chat chat)
    {
        _pendingSessionReconfigurations.Remove(chat.Id);
        CancelPendingQuestions(chat);
        if (_runtimeStates.TryGetValue(chat.Id, out var runtime) && runtime.IsSessionActive)
            InvalidateLocalSessionCache(chat);
        else
            ReleaseSessionResources(chat.Id, cancelActiveRequest: true);
        RemoveSuggestionTracking(chat.Id);
        if (CurrentChat?.Id == chat.Id)
            _activeSession = null;
    }

    [RelayCommand]
    private async Task SelectSuggestion(string suggestion)
    {
        if (string.IsNullOrWhiteSpace(suggestion)) return;
        PromptText = suggestion;
        await SendMessage();
    }

    public bool IsChatBusy(Guid chatId)
    {
        return OwnsLiveChat(chatId) || IsExternalSendReserved(chatId);
    }

    /// <summary>Assistant readiness, independent of session/background resource ownership.</summary>
    public bool IsAssistantBusy(Guid chatId)
        => (_runtimeStates.TryGetValue(chatId, out var runtime) && (runtime.IsBusy || runtime.IsStreaming))
           || (CurrentChat?.Id == chatId && (IsBusy || IsStreaming));

    internal bool IsChatBusyForSend(Guid chatId)
        => HasPendingAssistantWork(chatId) || IsExternalSendReserved(chatId);

    private bool HasPendingAssistantWork(Guid chatId)
        => _dataStore.Data.Chats.Find(chat => chat.Id == chatId)?.IsPaused == true
           || IsAssistantBusy(chatId)
           || (_runtimeStates.TryGetValue(chatId, out var runtime) && runtime.IsStopping)
           || HasPendingQuestion(chatId)
           || HasPendingPermissionRequest(chatId)
           || (_queuedBusySendPrompts.TryGetValue(chatId, out var queued) && queued.Count > 0)
           || HasLiveWaitingSends(chatId, aheadOfUser: true);

    internal sealed class ExternalSendReservation : IDisposable
    {
        private ChatViewModel? _owner;
        private readonly Guid _chatId;
        private readonly CancellationTokenSource _cancellation;

        internal ExternalSendReservation(
            ChatViewModel owner,
            Guid chatId,
            Guid token,
            CancellationTokenSource cancellation)
        {
            _owner = owner;
            _chatId = chatId;
            _cancellation = cancellation;
            Token = token;
        }

        public Guid Token { get; }
        internal CancellationToken CancellationToken => _cancellation.Token;
        public bool IsCancellationRequested => _cancellation.IsCancellationRequested;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)
                ?.ReleaseExternalSendReservation(_chatId, Token);
        }
    }

    public bool IsPreparingEditedResend
    {
        get
        {
            lock (_externalSendReservationLock)
                return CurrentChat is { } chat
                    && _externalSendReservations.TryGetValue(chat.Id, out var reservation)
                    && reservation.IsEditedResend;
        }
    }

    internal ExternalSendReservation? TryReserveExternalSend(Guid chatId, bool isEditedResend = false, bool isSavingReceipt = false)
    {
        lock (_externalSendReservationLock)
        {
            if (_externalSendReservations.ContainsKey(chatId)
                || (HasPendingAssistantWork(chatId) && !(isEditedResend && IsChatRuntimeActive(chatId))))
                return null;

            var token = Guid.NewGuid();
            var cancellation = new CancellationTokenSource();
            _externalSendReservations[chatId] = new ExternalSendReservationState(
                token,
                cancellation,
                isEditedResend,
                isSavingReceipt);
            return new ExternalSendReservation(this, chatId, token, cancellation);
        }
    }

    internal bool IsExternalSendReserved(Guid chatId)
    {
        lock (_externalSendReservationLock)
            return _externalSendReservations.ContainsKey(chatId);
    }

    private bool IsExternalSendReservedByAnother(Guid chatId, Guid? token)
    {
        lock (_externalSendReservationLock)
        {
            return _externalSendReservations.TryGetValue(chatId, out var reservation)
                   && reservation.Token != token;
        }
    }

    private bool IsExternalSendReservationCanceled(Guid chatId, Guid token)
    {
        lock (_externalSendReservationLock)
        {
            return !_externalSendReservations.TryGetValue(chatId, out var reservation)
                   || reservation.Token != token
                   || reservation.Cancellation.IsCancellationRequested;
        }
    }

    internal bool CancelExternalSendReservation(Guid chatId)
    {
        lock (_externalSendReservationLock)
        {
            if (!_externalSendReservations.TryGetValue(chatId, out var reservation) || reservation.IsEditedResend)
                return false;

            reservation.Cancellation.Cancel();
            return true;
        }
    }

    private void ReleaseExternalSendReservation(Guid chatId, Guid token)
    {
        bool wasEditedResend;
        lock (_externalSendReservationLock)
        {
            if (!_externalSendReservations.TryGetValue(chatId, out var reservation) || reservation.Token != token)
                return;

            _externalSendReservations.Remove(chatId);
            reservation.Cancellation.Dispose();
            wasEditedResend = reservation.IsEditedResend;
        }

        if (wasEditedResend && CurrentChat?.Id == chatId)
            OnPropertyChanged(nameof(IsPreparingEditedResend));
    }

    private sealed record ExternalSendReservationState(
        Guid Token,
        CancellationTokenSource Cancellation,
        bool IsEditedResend,
        bool IsSavingReceipt);

    internal readonly record struct ExternalMessageStartResult(
        bool Accepted,
        string? Error)
    {
        public static ExternalMessageStartResult Success { get; } = new(true, null);

        public static ExternalMessageStartResult Rejected(string error) => new(false, error);
    }

    public Task SendBackgroundJobMessageAsync(
        BackgroundJob job,
        string triggerContext,
        CancellationToken cancellationToken = default,
        Action? validateDelivery = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        validateDelivery?.Invoke();

        var targetChat = _dataStore.Data.Chats.FirstOrDefault(chat => chat.Id == job.ChatId)
            ?? throw new InvalidOperationException(Loc.Get(nameof(Loc.Jobs_BackgroundChatMissing), job.ChatId));

        // ── Non-BYOK block ──
        // Background jobs run without a UI prompt, so enforce the block explicitly before any
        // network activity to avoid leaking job content to GitHub's endpoints.
        var bgModel = string.IsNullOrWhiteSpace(targetChat.LastModelUsed)
            ? ResolveSelectedModelForChat(targetChat)
            : targetChat.LastModelUsed;
        if (IsModelBlockedByByokOnlyFlag(bgModel))
        {
            throw new ByokOnlyRequestBlockedException(
                Loc.Jobs_ByokOnlyBlocked);
        }

        // A queued chat-event run carries the job as it was when queued: compare with the live status.
        var prompt = BuildBackgroundJobPrompt(job, triggerContext, FindBackgroundJob(job.Id)?.LastReportedStatus);
        if (job.HasQuietDelivery)
            return SendQuietJobMessageAsync(targetChat, job, prompt, cancellationToken, validateDelivery);

        // Only an actual chat event has a source. Scheduled reminders and Run now stay job wakes.
        var author = $"Lumi Job - {job.Name}";
        var sender = job.IsChatEventTriggered && ChatStrategies.HasBackgroundInbox(_dataStore, targetChat)
            ? job.SourceChatId : null;
        return SendExternalMessageAsync(targetChat, prompt, author, cancellationToken,
            validateBeforeSend: validateDelivery, senderChatId: sender);
    }

    private async Task SendQuietJobMessageAsync(
        Chat targetChat,
        BackgroundJob job,
        string prompt,
        CancellationToken cancellationToken,
        Action? validateDelivery)
    {
        var run = new JobRunRequest(job);
        try
        {
            await SendExternalMessageAsync(
                targetChat,
                prompt,
                $"Lumi Job - {job.Name}",
                cancellationToken,
                validateBeforeSend: validateDelivery,
                jobRun: run).ConfigureAwait(true);
        }
        catch (BackgroundJobDeliveryInvalidatedException)
        {
            // The wake was withdrawn before it was sent: there is no run to report.
            var runtime = GetOrCreateRuntimeState(targetChat.Id);
            if (run.Run is { } started && ReferenceEquals(runtime.BackgroundTurn, started))
                runtime.BackgroundTurn = null;
            throw;
        }
        catch
        {
            // A run that couldn't start is news: it shows as any run would.
            if (run.Run is { } started)
                NotifyJobRun(targetChat, started);
            throw;
        }
    }

            /// <summary>
            /// Sends an externally-authored message (a background job trigger, or an orchestrated instruction
            /// from Lumi acting as a manager over another chat) to <paramref name="targetChat"/> and runs a full
            /// turn, whether or not the chat is the currently displayed one. This is the shared, robust
            /// target-chat send path: it loads the chat, ensures/recreates its Copilot session, tracks the
            /// pending turn, and streams the response — updating the visible surface when the target chat is the
            /// active one and marking it unread otherwise. <paramref name="author"/> labels the injected user
            /// message so the transcript shows where it came from.
            /// </summary>
            internal async Task<ExternalMessageStartResult> StartExternalMessageAsync(
                Chat targetChat,
                string prompt,
                string author,
                CancellationToken cancellationToken = default,
                string? modelOverride = null,
                string? reasoningEffortOverride = null,
                Guid? reservationToken = null,
                Guid? reservedProjectId = null,
                string? reservedProjectDirectory = null,
                string? remoteDeviceId = null,
                string? remoteRequestId = null,
                InteractionReceipt? interactionReceipt = null,
                ChatRunOptions runOptions = ChatRunOptions.None,
                List<ChatReference>? referencedChats = null,
                MessageReply? replyTo = null,
                List<MessageComment>? comments = null)
            {
            var accepted = new TaskCompletionSource<ExternalMessageStartResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            _ = RunAsync();
            return await accepted.Task.ConfigureAwait(true);

            async Task RunAsync()
            {
                try
                {
                    await SendExternalMessageAsync(
                        targetChat,
                        prompt,
                        author,
                        cancellationToken,
                        modelOverride,
                        reasoningEffortOverride,
                        onAccepted: () => accepted.TrySetResult(ExternalMessageStartResult.Success),
                        reservationToken: reservationToken,
                        reservedProjectId: reservedProjectId,
                        reservedProjectDirectory: reservedProjectDirectory,
                        remoteDeviceId: remoteDeviceId,
                        remoteRequestId: remoteRequestId,
                        interactionReceipt: interactionReceipt,
                        runOptions: runOptions,
                        referencedChats: referencedChats,
                        replyTo: replyTo,
                        comments: comments).ConfigureAwait(true);

                    // A completed no-op path is still an accepted request.
                    accepted.TrySetResult(ExternalMessageStartResult.Success);
                }
                catch (Exception ex)
                {
                    if (!accepted.TrySetResult(ExternalMessageStartResult.Rejected(ex.Message)))
                        Trace.TraceWarning($"[ExternalSend] Turn failed after acceptance: {ex.Message}");
                }
            }
            }

            internal async Task SendExternalMessageAsync(
            Chat targetChat,
            string prompt,
            string author,
            CancellationToken cancellationToken = default,
            string? modelOverride = null,
            string? reasoningEffortOverride = null,
            Action? onAccepted = null,
            Guid? reservationToken = null,
            Guid? reservedProjectId = null,
            string? reservedProjectDirectory = null,
            string? remoteDeviceId = null,
            string? remoteRequestId = null,
            Action? validateBeforeSend = null,
            InteractionReceipt? interactionReceipt = null,
            ChatRunOptions runOptions = ChatRunOptions.None,
            Action? onTurnStarted = null,
            JobRunRequest? jobRun = null,
            List<ChatReference>? referencedChats = null,
            MessageReply? replyTo = null,
            List<MessageComment>? comments = null,
            Guid? senderChatId = null)
            {
            ArgumentNullException.ThrowIfNull(targetChat);
            validateBeforeSend?.Invoke();

        if (targetChat.IsPaused)
            throw new InvalidOperationException(Loc.Get("Chat_PausedSendBlocked"));
        if (_dataStore.Data.Settings.MyLumi.IsAsleep(targetChat))
            throw new InvalidOperationException(Loc.MyLumi_OffSendBlocked);
        if (HasPendingAssistantWork(targetChat.Id)
            || IsExternalSendReservedByAnother(targetChat.Id, reservationToken))
            throw new InvalidOperationException(Loc.Get(nameof(Loc.Chat_AlreadyRunning), targetChat.Title));
        if (reservationToken is { } initialReservationToken
            && IsExternalSendReservationCanceled(targetChat.Id, initialReservationToken))
        {
            throw new OperationCanceledException(Loc.Chat_TurnStartCanceled);
        }
        if (reservationToken is not null &&
            !IsExternalProjectContextCurrent(
                targetChat,
                reservedProjectId,
                reservedProjectDirectory))
            throw new InvalidOperationException(Loc.Chat_ProjectChangedDuringStart);

        await _dataStore.LoadChatMessagesAsync(targetChat, cancellationToken);
        validateBeforeSend?.Invoke();

        // Explicit per-send model / reasoning-effort override (used by manage_chats send). Overwriting the
        // chat's persisted selection makes both a fresh session (applied via EnsureSessionAsync) and an
        // already-cached session (applied via SetModelAsync below) honour the requested model/effort. When
        // omitted, the chat keeps its current selection — which for a manager-created chat is the new-chat
        // default (Settings.PreferredModel / Settings.ReasoningEffort).
        var hasModelOverride = !string.IsNullOrWhiteSpace(modelOverride);
        var hasEffortOverride = !string.IsNullOrWhiteSpace(reasoningEffortOverride);
        var requestedModel = hasModelOverride
            ? modelOverride!.Trim()
            : ResolveSelectedModelForChat(targetChat);
        if (RuntimeBlockReason(targetChat, requestedModel, runOptions) is { } blocked)
            throw new InvalidOperationException(blocked);
        var runtimeOwner = _agentRuntimes.ForModel(requestedModel);
        var service = runtimeOwner.RequireService();
        var modelRoute = RequireExternalModelRoute(requestedModel);
        if ((runOptions & ChatRunOptions.Research) != 0
            && ResearchUnavailableReason(modelRoute.SelectionToken) is { } researchReason)
            throw new InvalidOperationException(researchReason);

        var mustDeferSessionRefresh = HasActiveSessionConfigurationConflict(targetChat, modelRoute.SelectionToken);

        targetChat.LastModelUsed = modelRoute.SelectionToken;
        if (hasEffortOverride)
            targetChat.LastReasoningEffortUsed = reasoningEffortOverride!.Trim();

        if (mustDeferSessionRefresh && (hasModelOverride || hasEffortOverride))
        {
            if (CurrentChat?.Id != targetChat.Id)
                throw new InvalidOperationException(Loc.Chat_ConfigurationQueueFailed);
            ApplyModelSelection(
                targetChat.LastModelUsed,
                targetChat.LastReasoningEffortUsed,
                targetChat.LastContextWindowTierUsed);
        }

        if (!mustDeferSessionRefresh && !service.IsConnected)
            await service.ConnectAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(targetChat.LastModelUsed))
        {
            var targetModel = ResolveSelectedModelForChat(targetChat);
            if (!string.IsNullOrWhiteSpace(targetModel))
                targetChat.LastModelUsed = targetModel;
        }

        if (string.IsNullOrWhiteSpace(targetChat.LastReasoningEffortUsed))
        {
            var targetEffort = ResolvePersistedReasoningEffortForChat(targetChat, targetChat.LastModelUsed);
            if (!string.IsNullOrWhiteSpace(targetEffort))
                targetChat.LastReasoningEffortUsed = targetEffort;
        }

        if (string.IsNullOrWhiteSpace(targetChat.LastContextWindowTierUsed))
        {
            var targetTier = ResolveSelectedContextWindowTierForChat(targetChat, targetChat.LastModelUsed);
            if (!string.IsNullOrWhiteSpace(targetTier))
                targetChat.LastContextWindowTierUsed = targetTier;
        }

        if (reservationToken is { } activeReservationToken
            && IsExternalSendReservationCanceled(targetChat.Id, activeReservationToken))
        {
            throw new OperationCanceledException(Loc.Chat_TurnStartCanceled);
        }
        if (reservationToken is not null &&
            !IsExternalProjectContextCurrent(
                targetChat,
                reservedProjectId,
                reservedProjectDirectory))
            throw new InvalidOperationException(Loc.Chat_ProjectChangedDuringStart);

        validateBeforeSend?.Invoke();
        if (targetChat.IsPaused)
            throw new InvalidOperationException(Loc.Get("Chat_PausedSendBlocked"));
        var strategy = ChatStrategies.FromOption(runOptions);
        if (strategy is not null && ActivationError(strategy, targetChat) is { } reason)
            throw new InvalidOperationException(reason);
        // Keep the phone's place until its receipt is saved. Follow-ups can arrive during the write.
        var saveReceipt = remoteDeviceId is { Length: > 0 } && remoteRequestId is { Length: > 0 };
        using var receiptReservation = reservationToken is null && saveReceipt
            ? TryReserveExternalSend(targetChat.Id, isSavingReceipt: true)
                ?? throw new InvalidOperationException(Loc.Get(nameof(Loc.Chat_AlreadyRunning), targetChat.Title))
            : null;
        reservationToken ??= receiptReservation?.Token;

        // A remote receipt can also belong to another Lumi, not the user at a remote composer.
        if (remoteDeviceId is null || Remote.Protocol.RemoteChatSender.IsFromComputer(author))
            MarkTurnUnattended(targetChat.Id);
        else
            MarkTurnAttended(targetChat.Id);
        // As in SendMessage: the saved suggestions answered the reply this message moves past.
        ClearPersistedSuggestions(targetChat);
        // My Lumi can move to a different runtime while the session opens.
        var captureModel = !service.Capabilities.HasModelQueue || targetChat.IsCompanion || hasModelOverride || hasEffortOverride;
        var userMsg = new ChatMessage
        {
            Role = "user",
            Content = prompt,
            Author = author,
            SenderChatId = senderChatId,
            RemoteRequestId = remoteRequestId,
            InteractionReceipt = interactionReceipt,
            ReferencedChats = WithParentOnFirstMessage(targetChat, referencedChats),
            ReplyTo = replyTo,
            Comments = comments is { Count: > 0 } ? comments : null,
            HasExternalModelSelection = hasModelOverride || hasEffortOverride,
            Model = captureModel ? modelRoute.SelectionToken : null,
            ReasoningEffort = captureModel
                ? ResolveReasoningEffortForModel(targetChat.LastReasoningEffortUsed, modelRoute.SelectionToken)
                : null,
            ContextWindowTier = captureModel
                ? ResolveSelectedContextWindowTierForChat(targetChat, modelRoute.SelectionToken)
                : null,
            ActiveSkills = BuildSkillReferences(targetChat.ActiveSkillIds, targetChat.ActiveExternalSkillNames),
            RunOptions = strategy is null ? runOptions : ChatRunOptions.None
        };

        var previousDraftRunOptions = targetChat.DraftRunOptions;
        var clearedDraftRunOptions = remoteDeviceId is not null
            && runOptions != ChatRunOptions.None && previousDraftRunOptions == runOptions;
        if (clearedDraftRunOptions)
            targetChat.DraftRunOptions = ChatRunOptions.None;

        if (jobRun is not null)
            jobRun.Run = BeginJobRun(targetChat, jobRun.Job, userMsg);
        else
        {
            ApplyDelivery(targetChat, userMsg);
            // A job's delivery belongs to its subscription, never to an unguarded inbox retry.
            if (validateBeforeSend is null)
                ChatQueue.BeginSubmission(targetChat, userMsg);
        }

        // The first message ties the chat to its agent, as one from the composer does.
        var previousRuntimeId = targetChat.AgentRuntimeId;
        if (!targetChat.IsCompanion)
            targetChat.AgentRuntimeId ??= runtimeOwner.Id;
        targetChat.Messages.Add(userMsg);
        if (CurrentChat?.Id == targetChat.Id)
        {
            Messages.Add(new ChatMessageViewModel(userMsg));
            if (clearedDraftRunOptions && !IsEditingMessage)
                OnPropertyChanged(nameof(ComposerRunOptions));
            ScrollToEndRequested?.Invoke();
        }

        if (userMsg.Activity is null)
            TryPrepareFirstExternalMessageTitle(targetChat, prompt);

        // A background surface holds the target chat as its CurrentChat without being on screen, so
        // unread state follows what the user can actually see, not what this surface has loaded.
        // Internal inputs don't mark a chat unread just by being received.
        var markedUnread = !targetChat.HasUnreadMessages && !IsChatOnScreen(targetChat.Id)
            && userMsg.Run is null && !userMsg.ReplyToSender;
        if (markedUnread)
            targetChat.HasUnreadMessages = true;

        if (saveReceipt)
        {
            var previousDeviceId = targetChat.LastRemoteDeviceId;
            var previousRequestId = targetChat.LastRemoteRequestId;
            var previousUpdatedAt = targetChat.UpdatedAt;
            var previousPreview = targetChat.Preview;
            targetChat.LastRemoteDeviceId = remoteDeviceId;
            targetChat.LastRemoteRequestId = remoteRequestId;
            targetChat.UpdatedAt = DateTimeOffset.Now;
            try
            {
                _dataStore.MarkChatChanged(targetChat);
                await _dataStore.SaveChatAsync(targetChat, cancellationToken).ConfigureAwait(true);
                await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(true);
            }
            catch
            {
                WithdrawPhoneMessage();
                throw;
            }

            // Stop or Pause can win while SQLite commits. Withdraw the message and receipt on disk too, before
            // releasing the reservation, so retrying the request after a restart isn't a false success.
            var cancelled = reservationToken is { } savedToken && IsExternalSendReservationCanceled(targetChat.Id, savedToken);
            if (cancelled || targetChat.IsPaused)
            {
                WithdrawPhoneMessage();
                await _dataStore.SaveChatAsync(targetChat);
                if (cancelled)
                    throw new OperationCanceledException(Loc.Chat_TurnStartCanceled);
                throw new InvalidOperationException(Loc.Get("Chat_PausedSendBlocked"));
            }

            void WithdrawPhoneMessage()
            {
                targetChat.LastRemoteDeviceId = previousDeviceId;
                targetChat.LastRemoteRequestId = previousRequestId;
                targetChat.UpdatedAt = previousUpdatedAt;
                targetChat.Preview = previousPreview;
                if (markedUnread)
                    targetChat.HasUnreadMessages = false;
                if (clearedDraftRunOptions && targetChat.DraftRunOptions == ChatRunOptions.None)
                    targetChat.DraftRunOptions = previousDraftRunOptions;
                targetChat.AgentRuntimeId = previousRuntimeId;
                targetChat.Messages.Remove(userMsg);
                if (CurrentChat?.Id == targetChat.Id)
                {
                    var visible = Messages.FirstOrDefault(item => ReferenceEquals(item.Message, userMsg));
                    if (visible is not null)
                        Messages.Remove(visible);
                    if (clearedDraftRunOptions && !IsEditingMessage)
                        OnPropertyChanged(nameof(ComposerRunOptions));
                }
            }
        }
        // Stop, Pause or a failed receipt can still withdraw a phone message above. Only an accepted
        // message starts a strategy; the activation is never an option for the provider or a resend.
        if (strategy is not null)
        {
            Strategies!.Activate(strategy, targetChat, prompt, author);
            runOptions = ChatRunOptions.None;
        }
        if (!saveReceipt || strategy is not null)
        {
            QueueSaveChat(targetChat, saveIndex: true, touchIndex: userMsg.Activity is null);
        }
        ChatUpdated?.Invoke();

        // Configuration may have changed while the receipt was persisted. Keep that accepted
        // message in the existing queue instead of replacing a session that still owns work.
        if (HasActiveSessionConfigurationConflict(targetChat, modelRoute.SelectionToken))
        {
            // A queued message joins work already running, so its run can't be told apart from it.
            if (jobRun?.Run is { } queuedRun)
                NotifyJobRun(targetChat, queuedRun);
            // A background report from the old agent can start a steerable turn before this message is sent.
            userMsg.RequiresFreshTurn |= !service.Capabilities.HasModelQueue || AgentRuntimeRegistry.Moves(targetChat, modelRoute.SelectionToken);
            userMsg.SteerDelivery = MessageSteerState.Queued;
            if (ResolveQueuedViewModel(userMsg) is { } queuedViewModel)
                queuedViewModel.SteerState = MessageSteerState.Queued;
            QueueBusySendPrompt(targetChat.Id, prompt, userMsg);
            onAccepted?.Invoke();
            return;
        }

        if (!service.IsConnected)
            await service.ConnectAsync(cancellationToken);

        CancellationTokenSource? cts = null;
        MessageOptions? sendOptions = null;
        var retainedContext = targetChat.Messages.Take(Math.Max(targetChat.Messages.Count - 1, 0)).ToList();
        var promptAdditions = BuildSendPromptAdditions(
            consumePendingSkillInjections: false,
            targetChat);
        var skillDirectives = string.Empty;
        var modelPrompt = ComposeChatPrompt(targetChat, prompt, userMsg);
        var localUserMessageCount = 0;
        var localAssistantMessageCount = 0;

        try
        {
            var chatId = targetChat.Id;
            // Admission reserved a ready assistant. A background continuation may start during the
            // preparation awaits; enqueue the new prompt without cancelling that session's work.
            _ctsSources.Remove(chatId);

            var runtime = GetOrCreateRuntimeState(chatId);
            var acceptedModel = AcceptedTurnModel(targetChat, userMsg);
            var needsSessionSetup = NeedsSessionSetup(targetChat, acceptedModel);
            ScheduleStoredSessionRecovery(targetChat, retainedContext);
            if (ConsumePendingSessionInvalidation(targetChat, acceptedModel))
                needsSessionSetup = true;

            targetChat.RuntimeCanPause = service.Capabilities.CanPause;
            BeginChatLifecycleTurn(targetChat, userMsg);
            if (jobRun?.Run is { } startedRun)
                startedRun.TurnSequence = runtime.LifecycleTurnSequence;
            BeginInteractionReceiptTurn(runtime, userMsg);
            TrackSentTurn(targetChat, userMsg);
            MarkRuntimeActive(runtime, Loc.Status_Thinking);
            if (reservationToken is { } token)
            {
                ReleaseExternalSendReservation(chatId, token);
                reservationToken = null;
            }
            if (CurrentChat?.Id == chatId)
                ApplyDisplayedRuntimeState(runtime);
            // Only here does the message have a turn of its own; one queued above waits behind work whose end comes first.
            onTurnStarted?.Invoke();
            onAccepted?.Invoke();

            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _ctsSources[chatId] = cts;
            // Every turn carries the reader's widget states from the whole chat.
            promptAdditions += await BuildInteractionContextAsync(targetChat, cts.Token);

            var needsReplayPrompt = false;
            var sessionLostSkillLoads = false;
            if (needsSessionSetup)
            {
                var previousSessionId = targetChat.RuntimeSessionId;
                var ok = await EnsureSessionAsync(
                    targetChat,
                    cts.Token,
                    allowCreateFallback: true, startingMessage: userMsg);
                if (!ok)
                    throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);

                needsReplayPrompt = ShouldReplayTranscriptAfterSessionReset(
                    chatWasCreatedThisTurn: false,
                    previousSessionId,
                    targetChat.RuntimeSessionId,
                    CountRetainedMessages(targetChat, retainedContext));

                // A replacement session holds none of this chat's earlier skill loads, so the
                // selection persisted on the chat has to be activated again for this turn.
                sessionLostSkillLoads = SessionChanged(previousSessionId, targetChat.RuntimeSessionId);

                _ = RefreshQuotaAsync(service);
            }

            var agent = SessionForTurn(targetChat);
            RestoreDisplayedSessionFromCache();

            // Setup may have normalized the saved effort against an older composer selection.
            if (hasEffortOverride && service.Capabilities.HasModelQueue && !AgentRuntimeRegistry.Moves(targetChat))
                targetChat.LastReasoningEffortUsed = reasoningEffortOverride!.Trim();

            modelPrompt += await BuildReferencedChatsContextAsync(userMsg, cts.Token);
            var replaysHistory = needsReplayPrompt || targetChat.NeedsCompanionHandover;
            var basePrompt = replaysHistory
                ? await BuildSessionReplayAsync(targetChat, retainedContext, modelPrompt, cts.Token)
                : modelPrompt;
            // Background/orchestrated turns carry the skill selection persisted on the chat, not the
            // live composer state — the target chat is usually not the displayed one.
            skillDirectives = sessionLostSkillLoads
                ? await ActivateExternalSkillsAsync(
                    agent,
                    targetChat,
                    targetChat.ActiveExternalSkillNames,
                    cts.Token)
                : string.Empty;
            sendOptions = new MessageOptions
            {
                Prompt = skillDirectives + basePrompt + promptAdditions,
                // A replayed transcript isn't the message alone, so its turn isn't found by the message's ID.
                ClientTurnId = replaysHistory ? null : SentTurn.IdOf(userMsg.Id)
            };
            ApplyMessageAttachments(sendOptions, null, userMsg.Comments);
            localUserMessageCount = _dataStore.CountUserMessages(targetChat);
            localAssistantMessageCount = CountCompletedAssistantMessages(targetChat);

            await PrepareTurnTrackingAsync(targetChat, agent, localUserMessageCount, localAssistantMessageCount,
                verifyWithLiveEvents: false, cts.Token, startingMessage: userMsg);
            await SendPauseAwareAsync(targetChat, agent, sendOptions, cts.Token,
                useStoredModelOptions: hasModelOverride || hasEffortOverride, validateBeforeSubmit: validateBeforeSend,
                runOptions: runOptions, startingMessage: userMsg);
        }
        catch (Exception ex) when (cts is not null && sendOptions is not null && service.GetSendRecovery(ex) == SendRecovery.Resume)
        {
            try
            {
                var previousSessionId = targetChat.RuntimeSessionId;
                EvictSessionHandleForSameIdResume(targetChat, ex);
                var ok = await EnsureSessionAsync(targetChat, cts.Token, allowCreateFallback: true, startingMessage: userMsg);
                if (!ok)
                    throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);

                var recovered = SessionForTurn(targetChat);
                RestoreDisplayedSessionFromCache();
                if (SessionChanged(previousSessionId, targetChat.RuntimeSessionId))
                {
                    // Only a replacement needs text replay; a resumed session keeps the original send.
                    skillDirectives = await ActivateExternalSkillsAsync(
                        recovered,
                        targetChat,
                        targetChat.ActiveExternalSkillNames,
                        cts.Token);
                    sendOptions.Prompt = skillDirectives
                        + await BuildSessionReplayAsync(targetChat, retainedContext, modelPrompt, cts.Token)
                        + promptAdditions;
                    sendOptions.ClientTurnId = null;
                }
                await PrepareTurnTrackingAsync(targetChat, recovered, localUserMessageCount, localAssistantMessageCount,
                    verifyWithLiveEvents: true, cts.Token, retry: true);
                if (hasEffortOverride && service.Capabilities.HasModelQueue && !AgentRuntimeRegistry.Moves(targetChat))
                    targetChat.LastReasoningEffortUsed = reasoningEffortOverride!.Trim();
                await SendPauseAwareAsync(targetChat, recovered, sendOptions, cts.Token,
                    useStoredModelOptions: hasModelOverride || hasEffortOverride, validateBeforeSubmit: validateBeforeSend,
                    runOptions: runOptions, startingMessage: userMsg);
            }
            catch (BackgroundJobDeliveryInvalidatedException)
            {
                RemoveUnsentExternalMessage(targetChat, userMsg);
                throw;
            }
            catch (Exception retryEx)
            {
                ClearPendingTurnTracking(targetChat.Id);
                HandleSendError(retryEx, cts.IsCancellationRequested, chat: targetChat);
                throw;
            }
        }
        catch (BackgroundJobDeliveryInvalidatedException)
        {
            RemoveUnsentExternalMessage(targetChat, userMsg);
            throw;
        }
        catch (Exception ex) when (sendOptions is not null && service.GetSendRecovery(ex) == SendRecovery.Reconnect)
        {
            var recovery = await TryRecoverTransportSendAsync(
                targetChat, sendOptions, userMsg, useStoredModelOptions: hasModelOverride || hasEffortOverride,
                validateBeforeSubmit: validateBeforeSend, runOptions: runOptions);
            RestoreDisplayedSessionFromCache();
            if (recovery.Recovered)
                return;

            ClearPendingTurnTracking(targetChat.Id);
            HandleSendError(ex, cts?.IsCancellationRequested == true, recovery.FailureMessage, chat: targetChat);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var runtime = GetOrCreateRuntimeState(targetChat.Id);
            // The runtime can already be working before session.send acknowledges receipt.
            // Leave the turn live for its caller to interrupt, not the whole session.
            if (runtime.LocalTurn?.Token == cancellationToken && !runtime.ManualStopRequested
                && _sessionCache.ContainsKey(targetChat.Id))
                throw;

            ClearPendingTurnTracking(targetChat.Id);
            ReconcileInProgressSubagentTools(targetChat, "Stopped");
            MarkRuntimeTerminal(runtime);
            if (CurrentChat?.Id == targetChat.Id)
            {
                StatusText = runtime.StatusText;
                IsBusy = false;
                IsStreaming = false;
                _transcriptBuilder.HideTypingIndicator();
                _transcriptBuilder.CloseCurrentToolGroup();
                _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
            }

            throw;
        }
        catch (OperationCanceledException) when (cts is not null && !cts.IsCancellationRequested)
        {
            ClearPendingTurnTracking(targetChat.Id);
            var errorText = string.Format(Loc.Status_Error, Loc.Status_BackgroundSessionCanceled);
            var runtime = GetOrCreateRuntimeState(targetChat.Id);
            ReconcileInProgressSubagentTools(targetChat, "Failed");
            MarkRuntimeTerminal(runtime, errorText);
            PublishTerminalChatLifecycleEventOnce(
                targetChat,
                ChatLifecycleEventTypes.Error,
                Loc.Status_BackgroundSessionCanceled);
            RestoreUnsubmittedInput(targetChat, userMsg);
            if (CurrentChat?.Id == targetChat.Id)
            {
                StatusText = errorText;
                IsBusy = false;
                IsStreaming = false;
                _transcriptBuilder.HideTypingIndicator();
                _transcriptBuilder.CloseCurrentToolGroup();
                _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
            }
            throw;
        }
        catch (Exception ex) when (cts is not null)
        {
            ClearPendingTurnTracking(targetChat.Id);
            HandleSendError(ex, cts.IsCancellationRequested, chat: targetChat);
            throw;
        }
    }

    private void RemoveUnsentExternalMessage(Chat chat, ChatMessage message)
    {
        if (!chat.Messages.Remove(message))
            return;

        if (CurrentChat?.Id == chat.Id)
        {
            var visibleMessage = Messages.FirstOrDefault(item => ReferenceEquals(item.Message, message));
            if (visibleMessage is not null)
                Messages.Remove(visibleMessage);
        }

        QueueSaveChat(chat, saveIndex: true, touchIndex: true);
        ChatUpdated?.Invoke();
    }

    internal static string BuildBackgroundJobPrompt(BackgroundJob job, string triggerContext, string? lastReportedStatus = null)
    {
        var builder = new StringBuilder();
        builder.Append("Background job triggered: ")
            .Append(job.Name)
            .Append("\n\nJob instructions:\n")
            .Append(string.IsNullOrWhiteSpace(job.Prompt) ? job.Description : job.Prompt);

        if (!string.IsNullOrWhiteSpace(triggerContext))
        {
            builder.Append("\n\nTrigger context:\n")
                .Append(triggerContext.Trim());
        }

        if (!job.HasQuietDelivery)
        {
            builder.Append("\n\nRespond as Lumi in this chat. Be concise, explain what changed or what you found, and mention what you will keep watching if the job remains enabled.");
            return builder.ToString();
        }

        var status = ChatRunVisibility.NormalizeStatus(lastReportedStatus ?? job.LastReportedStatus);
        var shown = BackgroundJobNoChangeBehaviors.Normalize(job.NoChangeBehavior) == BackgroundJobNoChangeBehaviors.StatusLine
            ? "only its status line"
            : "nothing";
        // Wake parsers (including older mobile clients) end the trigger context at "Respond as Lumi".
        builder.Append("\n\nRespond as Lumi in this chat only if this run notifies the user; otherwise it shows the user ")
            .Append(shown)
            .Append(". After checking, call manage_jobs(action: \"report_outcome\") once: notify=true if the job's condition is met or the user should hear something (including when you could not check), otherwise notify=false; status is a short user-facing line on where things stand. ")
            .Append("Last reported status: ")
            .Append(status.Length > 0 ? status : "none yet.");
        return builder.ToString();
    }

    private void BeginComposerEdit(ChatMessage userMessage)
    {
        if (CurrentChat is null || userMessage.Role != "user")
            return;

        if (IsBusy || IsPreparingEditedResend)
            return;

        // Editing rewinds the chat's Copilot session by the positions of its turns, which only line
        // up when every message of the chat could be read.
        if (_dataStore.IsMissingLegacyMessages(CurrentChat))
        {
            StatusText = Loc.Get("Chat_EditUnavailableMissingMessages");
            return;
        }

        if (_editingUserMessage?.Id == userMessage.Id && IsEditingMessage)
        {
            FocusComposerRequested?.Invoke();
            return;
        }

        if (_editingUserMessage is not null && _editingUserMessage.Id != userMessage.Id)
        {
            FocusComposerRequested?.Invoke();
            return;
        }

        CancelVoice();
        _preEditComposerSnapshot ??= CaptureComposerEditSnapshot();
        _editingUserMessage = userMessage;
        _editingRunOptions = userMessage.RunOptions;
        IsEditingMessage = true;
        EditingMessageStatusText = Loc.Get("Chat_EditStatus");
        ClearSuggestions();

        PromptText = userMessage.Content;
        // A reply being edited shows its quote in the composer, where it can be kept or dismissed.
        PendingReply = userMessage.ReplyTo?.Clone();
        // So do its comments and the chats it brought in.
        ReplacePendingComments(userMessage.Comments);
        ReplaceReferencedChats(userMessage.ReferencedChats);
        ReplacePendingAttachments(userMessage.Attachments);
        ReplaceActiveSkillsFromMessage(userMessage, syncToChat: false);
        ApplyMessageAgentSelection(userMessage, syncToChatAndSession: false);
        ApplyMessageModelSelection(userMessage);
        ApplyMessageMcpSelection(userMessage, syncToChat: false);
        OfferEditFileRewind(CurrentChat, userMessage);

        FocusComposerAtEndRequested?.Invoke();
    }

    private void UpdateUserMessageEditState(IReadOnlyList<TranscriptTurn> turns)
    {
        var editing = IsEditingMessage ? _editingUserMessage : null;
        foreach (var userItem in turns
                     .SelectMany(static turn => turn.Items)
                     .OfType<UserMessageItem>())
        {
            userItem.UpdateEditState(editing?.Id, IsBusy);
        }

        var owner = editing is { StorageSeq: > 0 } ? _history.FindSegment(editing.StorageSeq) : null;
        MarkTurnsReplacedByEdit(turns, editing, owner);
    }

    // The edited exchange can be evicted while the edit stays open. In that case there is no
    // control or turn for the message, but every later exchange and the live tail still fade.
    internal static void MarkTurnsReplacedByEdit(IEnumerable<TranscriptTurn> turns, ChatMessage? edited,
        TranscriptHistorySegment? owner = null)
    {
        var replaced = false;
        foreach (var turn in turns)
        {
            if (owner is not null && (turn.HistorySegment is not TranscriptHistorySegment segment || segment.StartSeq > owner.StartSeq))
                replaced = true;
            turn.IsReplacedByEdit = replaced;
            if (!replaced && edited is not null && turn.Items.Any(item => item is UserMessageItem user && user.Message.Id == edited.Id))
                replaced = true;
        }
    }

    private ComposerEditSnapshot CaptureComposerEditSnapshot()
        => new(
            PromptText ?? string.Empty,
            PendingAttachments.ToList(),
            ActiveSkillIds.ToList(),
            _activeExternalSkillNames.ToList(),
            ActiveAgent?.Id,
            SelectedSdkAgentName,
            SelectedModel,
            GetSelectedReasoningEffort(),
            GetSelectedContextWindowTier(),
            ActiveMcpServerNames.ToList(),
            CurrentChat?.LastModelUsed,
            CurrentChat?.LastReasoningEffortUsed,
            CurrentChat?.LastContextWindowTierUsed,
            _pendingSkillInjections.ToList(),
            _pendingExternalSkillInjections.ToList(),
            PendingReply,
            PeekPendingComments(),
            PeekReferencedChats(),
            DraftRunOptions);

    /// <summary>
    /// True when the composer's CURRENT selection (agent, MCP servers, or active skills) differs from
    /// the pre-edit snapshot — i.e. from what the live Copilot session was built with. Those settings
    /// are supplied at create/resume (system prompt + registered tools), so a divergence means the
    /// rewound server session must be resumed with updated configuration before the edit is resent.
    /// Compared against the snapshot (not CurrentChat), because by send time the composer selection
    /// has already been copied onto the chat and message.
    /// </summary>
    private bool ComposerSelectionDivergesFromSnapshot(ComposerEditSnapshot? snapshot)
    {
        if (snapshot is null)
            return false;

        if (snapshot.AgentId != ActiveAgent?.Id
            || !string.Equals(snapshot.SdkAgentName, SelectedSdkAgentName, StringComparison.Ordinal))
            return true;

        if (!new HashSet<string>(snapshot.ActiveMcpServerNames, StringComparer.OrdinalIgnoreCase)
                .SetEquals(ActiveMcpServerNames))
            return true;

        if (!new HashSet<Guid>(snapshot.ActiveSkillIds).SetEquals(ActiveSkillIds))
            return true;

        // File-based Copilot skills are deliberately not compared here: they are activated per-turn on
        // the resend, so changing them needs no session reconfiguration.

        // A skill selected before editing can already be active in the composer/chat while still
        // waiting for next-turn prompt injection because the live session predates it. Resume with the
        // updated system prompt so the edited turn receives that skill without replaying the transcript.
        if (snapshot.PendingSkillInjections.Any(snapshot.ActiveSkillIds.Contains))
            return true;

        return false;
    }

    private void ClearPendingSessionInvalidation(Guid chatId)
    {
        _pendingSessionInvalidations.Remove(chatId);
        _pendingSessionReconfigurations.Remove(chatId);
    }

    private void RestoreComposerEditSnapshot(ComposerEditSnapshot snapshot)
    {
        PromptText = snapshot.PromptText;
        PendingReply = snapshot.PendingReply;
        ReplacePendingComments(snapshot.PendingComments);
        ReplaceReferencedChats(snapshot.ReferencedChats);
        SetDraftRunOptions(snapshot.DraftRunOptions, syncToChat: true);
        ReplacePendingAttachments(snapshot.PendingAttachments);
        ReplaceActiveSkills(snapshot.ActiveSkillIds, snapshot.ActiveExternalSkillNames, syncToChat: true);
        // Restore the visible/persisted selection without treating the draft agent as live routing.
        // The explicit awaited reconciliation in CancelComposerEdit handles the session afterwards.
        ApplyAgentSelection(snapshot.AgentId, snapshot.SdkAgentName, syncToChatAndSession: false);
        ApplyModelSelection(snapshot.SelectedModel, snapshot.SelectedReasoningEffort, snapshot.SelectedContextWindowTier);
        ReplaceActiveMcpSelection(snapshot.ActiveMcpServerNames, syncToChat: true);

        // Restoring active skills above doesn't touch the pending-injection queue, so a skill added
        // during the edit (which AddSkill queued for prompt injection) would otherwise leak into the
        // next send even though it's no longer active. Reset the queue to its pre-edit contents.
        _pendingSkillInjections.Clear();
        _pendingSkillInjections.AddRange(snapshot.PendingSkillInjections);
        _pendingExternalSkillInjections.Clear();
        _pendingExternalSkillInjections.AddRange(snapshot.PendingExternalSkillInjections);

        // ApplyModelSelection restores the composer UI with side effects suppressed, so it neither
        // rolls back the per-chat persisted model fields nor re-syncs the live session — both of which
        // the in-edit model/quality/context changes mutated. Restore the persisted fields and re-sync
        // the live session explicitly so a cancelled edit leaves persisted + live state exactly as
        // before editing (otherwise Cancel could leave the chat/session on a discarded selection).
        if (CurrentChat is { } chat)
        {
            // An edit that came back unsent already gave the chat its agent (SendEditedMessage), and
            // the agent was restored above without touching the chat: the chat returns to it as well.
            chat.AgentId = snapshot.AgentId;
            chat.SdkAgentName = snapshot.SdkAgentName;
            chat.LastModelUsed = snapshot.ChatLastModelUsed;
            chat.LastReasoningEffortUsed = snapshot.ChatLastReasoningEffortUsed;
            chat.LastContextWindowTierUsed = snapshot.ChatLastContextWindowTierUsed;
            QueueModelSelectionSave();
            QueueMidSessionModelSelectionSync();
        }
    }

    [RelayCommand]
    private async Task CancelComposerEdit()
    {
        if (CompanionEditingMessage is not null)
        {
            CancelCompanionEdit();
            return;
        }

        var snapshot = CancelComposerEditInternal(restoreComposer: true, focusComposer: true);
        if (snapshot is not null)
            await ReconcileSessionAgentSelectionAsync(snapshot);
    }

    private ComposerEditSnapshot? CancelComposerEditInternal(bool restoreComposer, bool focusComposer)
    {
        var snapshot = _preEditComposerSnapshot;
        _editingUserMessage = null;
        _preEditComposerSnapshot = null;
        _editingRunOptions = ChatRunOptions.None;
        IsEditingMessage = false;
        EditingMessageStatusText = string.Empty;

        if (restoreComposer && snapshot is not null)
            RestoreComposerEditSnapshot(snapshot);

        if (focusComposer)
            FocusComposerRequested?.Invoke();

        return snapshot;
    }

    /// <summary>Re-applies the pre-edit agent route after Cancel. State restoration above is
    /// deliberately side-effect-free, so draft agent state can never trigger a spurious deselect;
    /// this awaited step makes the live session explicitly match the restored snapshot.</summary>
    private async Task ReconcileSessionAgentSelectionAsync(ComposerEditSnapshot snapshot)
    {
        if (_activeSession is null)
            return;

        if (snapshot.AgentId is { } agentId)
        {
            var agent = _dataStore.Data.Agents.FirstOrDefault(candidate => candidate.Id == agentId);
            if (agent is not null)
            {
                await SelectAgentOnSessionAsync(agent.Name);
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(snapshot.SdkAgentName))
        {
            await SelectAgentOnSessionAsync(snapshot.SdkAgentName);
            return;
        }

        await DeselectAgentOnSessionAsync();
    }

    private async Task SendEditedMessage()
    {
        if (CurrentChat is null || _editingUserMessage is not { } userMessage)
            return;

        // An edit can keep only comments, with nothing typed, as a new message can.
        if (string.IsNullOrWhiteSpace(PromptText) && !HasPendingComments)
            return;

        // The files the bar offers as the edit is sent; an offer that only appears later isn't taken. Ending the
        // edit below stops a read of them still running before it can resume the chat's session, and a read that
        // already resumed it is a pending release, which the resend waits for.
        var restoreFiles = EditFileRewind is { IsChosen: true } offer ? offer.Preview : null;

        var prompt = PromptText?.Trim() ?? "";
        var selectedReasoningEffort = GetPersistedReasoningEffortPreference();
        var attachments = TakePendingAttachments() ?? [];
        var edited = userMessage.CloneForEdit();

        edited.Content = prompt;
        edited.Attachments = attachments
            .OfType<AttachmentFile>()
            .Select(static attachment => attachment.Path)
            .ToList();
        // The composer's reply (kept, changed, or dismissed while editing) becomes the edited turn's reply.
        edited.ReplyTo = PendingReply;
        // Likewise its comments, the chats it brings in and its Strategy chips.
        edited.Comments = TakePendingComments(CurrentChat.Id);
        edited.ReferencedChats = TakeReferencedChats(edited.Content);
        edited.RunOptions = _editingRunOptions;
        ApplyCurrentComposerSelectionsToMessage(edited, selectedReasoningEffort);
        ApplyCurrentComposerSelectionsToChat(CurrentChat, selectedReasoningEffort);

        // Decide whether the edit changed agent/MCP/skills vs. the pre-edit (session-built) selection
        // NOW, while the snapshot still exists and before it's cleared below. Comparing against the
        // snapshot rather than the chat/message is essential: the two Apply* calls above have already
        // copied the composer selection onto both, so a chat-vs-message comparison would always match.
        var preEditSnapshot = _preEditComposerSnapshot;
        var requiresSessionReconfiguration = ComposerSelectionDivergesFromSnapshot(preEditSnapshot);

        _editingUserMessage = null;
        _preEditComposerSnapshot = null;
        _editingRunOptions = ChatRunOptions.None;
        IsEditingMessage = false;
        EditingMessageStatusText = string.Empty;
        PromptText = string.Empty;
        PendingReply = null;
        _chatDrafts.Remove(CurrentChat.Id);

        await ResendFromMessageAsync(
            edited,
            wasEdited: true,
            attachments,
            requiresSessionReconfiguration,
            restoreFiles: restoreFiles);

        // An edit that came back unsent (ReturnEditToComposer) is still measured, and cancelled,
        // against the composer and session it started from.
        if (ReferenceEquals(_editingUserMessage, edited))
            _preEditComposerSnapshot = preEditSnapshot;
    }

    private void ReplacePendingAttachments(IEnumerable<string> paths)
    {
        PendingAttachments.Clear();
        PendingAttachmentItems.Clear();

        foreach (var path in paths.Where(static p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            AddAttachment(path);
    }

    private void ReplaceActiveSkillsFromMessage(ChatMessage message, bool syncToChat)
    {
        var (skillIds, externalSkillNames) = ResolveSkillSelectionsFromReferences(message.ActiveSkills);
        ReplaceActiveSkills(skillIds, externalSkillNames, syncToChat);
    }

    /// <summary>
    /// The Lumi and Copilot skills <paramref name="skillReferences"/> name, as <paramref name="chat"/>'s folders offer
    /// them (a resend prepared while another chat is shown), or the chat on screen's.
    /// </summary>
    private (List<Guid> SkillIds, List<string> ExternalSkillNames) ResolveSkillSelectionsFromReferences(
        IEnumerable<SkillReference> skillReferences, Chat? chat = null)
    {
        var skillIds = new List<Guid>();
        var externalSkillNames = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CapabilitySnapshot? capabilities = null;

        foreach (var skillRef in skillReferences)
        {
            if (string.IsNullOrWhiteSpace(skillRef.Name) || !seen.Add(skillRef.Name))
                continue;

            var skill = FindSkillByName(skillRef.Name);
            if (skill is not null)
            {
                skillIds.Add(skill.Id);
                continue;
            }

            // A name is only a Copilot-owned skill if the capability pipeline still resolves it.
            // Names matching neither store are dangling references (a Lumi-managed skill deleted
            // after the message was sent, or a repo skill removed from disk); keeping those would
            // put a stale chip in the composer and surface a misleading activation error. Only a
            // resolved snapshot can prove a name is dangling — while discovery is in flight every
            // discovered skill looks missing, so the reference is kept.
            capabilities ??= chat is null ? GetCapabilities() : GetCapabilities(chat);
            if (capabilities.FindSkill(skillRef.Name) is { } externalSkill)
            {
                if (!externalSkill.Origin.IsLumi)
                    externalSkillNames.Add(externalSkill.Name);
            }
            else if (!capabilities.IsComplete)
            {
                externalSkillNames.Add(skillRef.Name);
            }
        }

        return (skillIds, externalSkillNames);
    }

    private void ReplaceActiveSkills(
        IEnumerable<Guid> skillIds,
        IEnumerable<string> externalSkillNames,
        bool syncToChat)
    {
        ActiveSkillIds.Clear();
        ActiveSkillChips.Clear();
        _activeExternalSkillNames.Clear();

        foreach (var skillId in skillIds.Distinct())
        {
            var skill = _dataStore.Data.Skills.FirstOrDefault(s => s.Id == skillId);
            if (skill is null)
                continue;

            ActiveSkillIds.Add(skill.Id);
            ActiveSkillChips.Add(new StrataComposerChip(skill.Name, skill.IconGlyph));
        }

        foreach (var name in externalSkillNames.Where(static n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            _activeExternalSkillNames.Add(name);
            var reference = FindSkillReferenceByName(name);
            ActiveSkillChips.Add(new StrataComposerChip(reference?.Name ?? name, reference?.Glyph ?? ExternalSkillGlyph));
        }

        if (syncToChat)
            SyncActiveSkillsToChat();
    }

    private void ApplyMessageAgentSelection(ChatMessage message, bool syncToChatAndSession)
    {
        if (!message.HasAgentSelection)
            return;

        ApplyAgentSelection(message.AgentId, message.SdkAgentName, syncToChatAndSession);
    }

    private void ApplyAgentSelection(
        Guid? agentId,
        string? sdkAgentName,
        bool syncToChatAndSession = true)
    {
        _suppressAgentSelectionSideEffects = !syncToChatAndSession;
        try
        {
            if (agentId.HasValue)
            {
                var agent = _dataStore.Data.Agents.FirstOrDefault(a => a.Id == agentId.Value);
                if (agent is not null)
                {
                    SelectedSdkAgentName = null;
                    SetActiveAgent(agent);
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(sdkAgentName))
            {
                SetActiveAgent(null);
                SelectedSdkAgentName = sdkAgentName;
                return;
            }

            SelectedSdkAgentName = null;
            SetActiveAgent(null);
        }
        finally
        {
            _suppressAgentSelectionSideEffects = false;
        }
    }

    private void ApplyMessageModelSelection(ChatMessage message)
    {
        var model = !string.IsNullOrWhiteSpace(message.Model)
            ? message.Model
            : ResolveModelForMessageEdit(message);

        ApplyModelSelection(
            model,
            message.ReasoningEffort ?? CurrentChat?.LastReasoningEffortUsed,
            message.ContextWindowTier ?? CurrentChat?.LastContextWindowTierUsed);
    }

    private string? ResolveModelForMessageEdit(ChatMessage message)
    {
        if (CurrentChat is not { } chat)
            return SelectedModel;

        // A message of an older exchange is followed by the rest of its exchange, which is built.
        var messages = chat.Messages.Contains(message)
            ? chat.Messages
            : _history.FindHydratedSegment(message.Id)?.Messages ?? chat.Messages;
        var index = messages.IndexOf(message);
        if (index >= 0)
        {
            for (var i = index + 1; i < messages.Count; i++)
            {
                var next = messages[i];
                if (next.Role == "user")
                    break;

                if (next.Role == "assistant" && !string.IsNullOrWhiteSpace(next.Model))
                    return next.Model;
            }
        }

        return chat.LastModelUsed ?? SelectedModel ?? _dataStore.Data.Settings.PreferredModel;
    }

    private void ApplyMessageMcpSelection(ChatMessage message, bool syncToChat)
    {
        if (!message.HasMcpSelection)
            return;

        ReplaceActiveMcpSelection(message.ActiveMcpServerNames, syncToChat);
    }

    private void ReplaceActiveMcpSelection(IEnumerable<string> serverNames, bool syncToChat)
    {
        _suppressActiveMcpCollectionSync = true;
        try
        {
            ActiveMcpServerNames.Clear();
            ActiveMcpChips.Clear();

            foreach (var name in serverNames.Where(static n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ActiveMcpServerNames.Add(name);
                // The session still runs these connectors: a restored chip keeps what it last reported.
                ActiveMcpChips.Add(WithMcpIssue(CreateMcpChip(name)));
            }
        }
        finally
        {
            _suppressActiveMcpCollectionSync = false;
        }

        if (syncToChat)
            SyncActiveMcpsToChat();
    }

    private StrataComposerChip CreateMcpChip(string name)
        => AvailableMcpChips
            .OfType<StrataComposerChip>()
            .FirstOrDefault(chip => chip.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
           ?? new StrataComposerChip(name);

    private void ApplyCurrentComposerSelectionsToMessage(ChatMessage message, string? selectedReasoningEffort)
    {
        message.Model = SelectedModel;
        message.ReasoningEffort = selectedReasoningEffort;
        message.ContextWindowTier = GetSelectedContextWindowTier();
        message.AgentId = ActiveAgent?.Id;
        message.SdkAgentName = SelectedSdkAgentName;
        message.HasAgentSelection = true;
        message.ActiveMcpServerNames = new List<string>(ActiveMcpServerNames);
        message.HasMcpSelection = true;
        message.ActiveSkills = BuildSkillReferences(ActiveSkillIds, _activeExternalSkillNames);
    }

    /// <summary>
    /// Records the model selection a send/session actually resolved to, without erasing the chat's
    /// remembered preference. <see cref="Chat.LastReasoningEffortUsed"/> and
    /// <see cref="Chat.LastContextWindowTierUsed"/> double as the per-chat preference the composer
    /// restores from, and both resolve to null for a model that has no reasoning efforts or no
    /// long-context tier (e.g. claude-sonnet-4.5). Writing that null through would destroy an explicit
    /// "Max"/"Long" choice the moment the user detours through such a model, and switching back could
    /// only fall back to the global default. Every consumer re-validates the stored value against the
    /// model actually in use, so keeping it is safe.
    /// </summary>
    private static void ApplyResolvedModelSelectionToChat(Chat chat, string? reasoningEffort, string? contextWindowTier)
    {
        if (!string.IsNullOrWhiteSpace(reasoningEffort))
            chat.LastReasoningEffortUsed = reasoningEffort;

        if (!string.IsNullOrWhiteSpace(contextWindowTier))
            chat.LastContextWindowTierUsed = contextWindowTier;
    }

    private void ApplyCurrentComposerSelectionsToChat(Chat chat, string? selectedReasoningEffort)
    {
        chat.AgentId = ActiveAgent?.Id;
        chat.SdkAgentName = SelectedSdkAgentName;
        chat.ActiveSkillIds = new List<Guid>(ActiveSkillIds);
        chat.ActiveExternalSkillNames = new List<string>(_activeExternalSkillNames);
        chat.ActiveMcpServerNames = new List<string>(ActiveMcpServerNames);
        chat.LastModelUsed = SelectedModel;
        ApplyResolvedModelSelectionToChat(chat, selectedReasoningEffort, GetSelectedContextWindowTier());
        QueueSaveChat(chat, saveIndex: true);
    }

    private void ApplyMessageSelectionsToChat(Chat chat, ChatMessage message, string? selectedReasoningEffort)
    {
        if (message.HasAgentSelection)
        {
            chat.AgentId = message.AgentId;
            chat.SdkAgentName = message.SdkAgentName;
        }

        var (skillIds, externalSkillNames) = ResolveSkillSelectionsFromReferences(message.ActiveSkills);
        chat.ActiveSkillIds = skillIds;
        chat.ActiveExternalSkillNames = externalSkillNames;

        if (message.HasMcpSelection)
            chat.ActiveMcpServerNames = new List<string>(message.ActiveMcpServerNames);

        if (!string.IsNullOrWhiteSpace(message.Model))
            chat.LastModelUsed = message.Model;
        ApplyResolvedModelSelectionToChat(chat, selectedReasoningEffort, message.ContextWindowTier);
        QueueSaveChat(chat, saveIndex: true);
    }

    internal static List<Attachment> BuildUserMessageAttachments(IEnumerable<string> attachmentPaths)
        => attachmentPaths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(static path => (Attachment)new AttachmentFile
            {
                Path = path,
                DisplayName = Path.GetFileName(path)
            })
            .ToList();

    internal static void ApplyMessageAttachments(
        MessageOptions sendOptions,
        IEnumerable<Attachment>? attachments,
        IReadOnlyList<MessageComment>? comments = null)
    {
        var materialized = attachments?.ToList();
        if (comments is not null)
        {
            for (var i = 0; i < comments.Count; i++)
            {
                if (comments[i].BrowserSource?.CropBase64 is not { } crop)
                    continue;
                (materialized ??= []).Add(new AttachmentBlob
                {
                    DisplayName = $"comment-{i + 1}.png",
                    MimeType = "image/png",
                    Data = crop
                });
            }
        }
        if (materialized is { Count: > 0 })
            sendOptions.Attachments = materialized;
    }

    private List<Attachment>? ResolveSendAttachments(ChatMessage? queuedMessage)
        => queuedMessage is null
            ? TakePendingAttachments()
            : BuildUserMessageAttachments(queuedMessage.Attachments);

    /// <summary>
    /// Concurrent executions are allowed on purpose. Steering a running turn goes through this same
    /// command, and the default <c>AsyncRelayCommand</c> behaviour reports <c>CanExecute == false</c>
    /// while the turn-start send is still awaiting — which silently swallowed every steer typed during
    /// that window, because Strata's composer no-ops when the bound command cannot execute.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SendMessage()
    {
        if (IsPreparingEditedResend)
            return;

        if (!await FinishVoiceBeforeSendAsync())
            return;
        if (IsPaused && _editingUserMessage is not null)
        {
            StatusText = Loc.Get("Chat_Paused");
            return;
        }
        if (_editingUserMessage is not null)
        {
            await SendEditedMessage();
            return;
        }
        if (CompanionEditingMessage is not null)
        {
            await SendCompanionEditAsync();
            return;
        }

        if (TryTakeStrategyCommand())
            await SendMessageCore(PromptText, consumeComposerPrompt: true);
    }

    /// <summary>
    /// Abort + send: stops the running turn and sends the current draft as a brand-new turn, instead of
    /// steering it into the running turn. The draft is queued first so <see cref="StopGeneration"/>'s
    /// drain (which runs after the abort settles and pending-turn tracking is cleared) dispatches it as a
    /// fresh, non-steered turn. When no live turn is active this just behaves like a normal send.
    /// </summary>
    [RelayCommand]
    private async Task StopAndSendMessage()
    {
        if (!await FinishVoiceBeforeSendAsync() || !TryTakeStrategyCommand())
            return;
        var prompt = PromptText?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(prompt) && !(CurrentChat is { } draftChat && HasPendingCommentsFor(draftChat.Id)))
            return;

        if (IsPaused)
        {
            await SendMessageCore(prompt, consumeComposerPrompt: true);
            return;
        }
        // No live turn to abort — nothing to stop, so send normally as a fresh turn.
        if (CurrentChat is not { } chat || !IsChatRuntimeActive(chat.Id))
        {
            await SendMessageCore(prompt, consumeComposerPrompt: true);
            return;
        }

        if (BlockComposerSend(chat, prompt, DraftRunOptions, consumeComposerPrompt: true))
            return;
        await StopAndSendDraftAsync(chat.Id, prompt);
    }

    private async Task StopAndSendDraftAsync(Guid chatId, string prompt)
    {
        var message = QueueBusySendPrompt(chatId, prompt, runOptions: TakeDraftRunOptions());
        if (message is null)
            return;
        if (HasPendingQuestion(chatId))
            MoveQueuedBusySendToFront(chatId, message);
        PromptText = "";
        _chatDrafts.Remove(chatId);

        if (!CanInterruptQueuedSendNowImmediately(chatId))
        {
            GetOrCreateRuntimeState(chatId).SendQueuedNowWhenTurnStarts = true;
            return;
        }

        await StopGeneration();
    }

    private async Task SendMessageCore(
        string? promptText,
        bool consumeComposerPrompt,
        ChatMessage? queuedMessage = null,
        bool isSilentRetry = false,
        Action? onAccepted = null)
    {
        // Comments can be sent on their own, with nothing typed.
        if (string.IsNullOrWhiteSpace(promptText)
            && !(queuedMessage?.Comments is { Count: > 0 })
            && !(consumeComposerPrompt && queuedMessage is null && CurrentChat is { } draftChat && HasPendingCommentsFor(draftChat.Id)))
            return;

        if (CurrentChat is { } queuedChat)
            RestoreQueuedExternalModelSelection(queuedChat, queuedMessage);

        var prompt = promptText?.Trim() ?? "";
        var guardChat = CurrentChat;
        var acceptedModel = AcceptedTurnModel(guardChat, queuedMessage);
        var requestedModel = acceptedModel ?? (guardChat is null ? SelectedModel : ResolveSelectedModelForChat(guardChat));
        var runOptions = queuedMessage?.RunOptions
            ?? (consumeComposerPrompt ? DraftRunOptions : ChatRunOptions.None);
        if (BlockComposerSend(guardChat, prompt, runOptions, consumeComposerPrompt, requestedModel))
        {
            if (guardChat is not null && queuedMessage is not null && !RestoreUnsubmittedInput(guardChat, queuedMessage))
            {
                MarkQueuedBusySendFailed(queuedMessage);
                ScheduleQueuedBusySendDrain(guardChat.Id);
            }
            return;
        }

        if (CurrentChat is { IsPaused: true } pausedChat)
        {
            if (isSilentRetry)
                return;
            if (queuedMessage is null)
                QueueBusySendPrompt(pausedChat.Id, prompt, runOptions: consumeComposerPrompt ? TakeDraftRunOptions() : runOptions);
            if (consumeComposerPrompt)
            {
                PromptText = "";
                _chatDrafts.Remove(pausedChat.Id);
            }
            return;
        }

        if (CurrentChat is { } activeChat
            && HasWorkSendsWaitFor(activeChat.Id)
            && (!CanStartTurnOnReadySession(activeChat, acceptedModel)
                || (queuedMessage is null && _queuedBusySendPrompts.ContainsKey(activeChat.Id))))
        {
            if (isSilentRetry)
                return;
            // A blocking card can't consume a steer. Send the draft as a new turn, not a card submission.
            if (consumeComposerPrompt && queuedMessage is null && GetInterruptibleQuestionId(activeChat) is not null)
            {
                await StopAndSendDraftAsync(activeChat.Id, prompt);
                return;
            }
            if (queuedMessage?.RequiresFreshTurn == true || runOptions != ChatRunOptions.None || !SelectedCapabilities.CanSteer)
            {
                if (queuedMessage is not null)
                    QueueBusySendPrompt(activeChat.Id, prompt, queuedMessage);
                else
                    QueueComposerDraftAfterReply(activeChat, prompt);
                return;
            }
            await SteerActiveTurnAsync(activeChat, prompt, consumeComposerPrompt, queuedMessage);
            return;
        }

        if (CurrentChat is { } reservedChat && IsExternalSendReserved(reservedChat.Id))
        {
            StatusText = Loc.Status_Thinking;
            return;
        }

        var owner = AgentRuntimeRegistry.CanChoose(guardChat)
            ? _agentRuntimes.ForModel(requestedModel)
            : _agentRuntimes.ForChat(guardChat);
        var service = owner.RequireService();
        if (!service.IsConnected)
        {
            StatusText = Loc.Status_NotConnected;
            try { await service.ConnectAsync(); }
            catch
            {
                StatusText = Loc.Status_CheckAccess;
                if (queuedMessage is not null)
                {
                    // Nothing was sent and no session event will follow, so resolve the whole queue —
                    // otherwise later entries sit on "Queued…" with nothing to release them.
                    MarkQueuedBusySendFailed(queuedMessage);
                    if (CurrentChat is not null)
                    {
                        RestoreUnsubmittedInput(CurrentChat, queuedMessage);
                        FailQueuedBusySends(CurrentChat.Id);
                    }
                }
                else if (!consumeComposerPrompt && CurrentChat is not null)
                {
                    _chatDrafts[CurrentChat.Id] = prompt;
                    if (string.IsNullOrWhiteSpace(PromptText))
                        PromptText = prompt;
                }

                return;
            }

            // Resume may have taken ownership while this send waited for the connection.
            if (CurrentChat is { UnfinishedTurn: not UnfinishedChatTurn.None } reconnectingChat
                && (IsExternalSendReserved(reconnectingChat.Id) || IsAssistantBusy(reconnectingChat.Id)))
                return;
        }

        var turnModel = acceptedModel ?? SelectedModel;
        if (owner.Id != AgentRuntimeRegistry.RuntimeId(turnModel)
            || !AgentRuntimeRegistry.CanSelect(CurrentChat, turnModel) || CurrentChat?.Id != guardChat?.Id)
        {
            // The composer still has its draft, but a queued message has nobody left to send it.
            if (queuedMessage is not null)
                MarkQueuedBusySendFailed(queuedMessage);
            return;
        }

        if (consumeComposerPrompt)
        {
            PromptText = "";
            _chatDrafts.Remove(CurrentChat?.Id ?? Guid.Empty);
        }

        ClearSuggestions();
        var selectedReasoningEffort = GetPersistedReasoningEffortPreference();
        var selectedContextTier = GetSelectedContextWindowTier();

        // Expire any pending question cards — the user chose to type instead
        if (CurrentChat is not null)
            CancelPendingQuestions(CurrentChat);

        var attachments = isSilentRetry ? null : ResolveSendAttachments(queuedMessage);
        // Taken before a new chat is created: becoming that chat would otherwise stash them as the
        // draft's. A queued message already carries its own, and a silent retry adds no message to carry them.
        var referencedChats = consumeComposerPrompt && queuedMessage is null && !isSilentRetry
            ? TakeReferencedChats(prompt)
            : null;
        var createdChat = false;

        // Create chat if needed
        var needsWorktreeCreation = false;
        if (CurrentChat is null)
        {
            var selectedWorktreePath = IsWorktreeMode ? WorktreePath : null;
            if (selectedWorktreePath is not null
                && (!Directory.Exists(selectedWorktreePath)
                    || _dataStore.IsWorktreeCleanupReserved(selectedWorktreePath)))
            {
                if (consumeComposerPrompt)
                {
                    PromptText = prompt;
                    ReplaceReferencedChats(referencedChats);
                }
                StatusText = Loc.Git_WorktreeUnavailable;
                return;
            }

            var chat = new Chat
            {
                Title = BuildProvisionalChatTitle(prompt),
                AgentRuntimeId = owner.Id,
                AgentId = ActiveAgent?.Id,
                ProjectId = GetCurrentProject()?.Id,
                ActiveSkillIds = new List<Guid>(ActiveSkillIds),
                ActiveExternalSkillNames = new List<string>(_activeExternalSkillNames),
                ActiveMcpServerNames = new List<string>(ActiveMcpServerNames),
                // Carry the draft's curation state rather than asserting it: a draft whose MCP list
                // was only auto-populated must keep receiving newly discovered servers, while one
                // the user actually edited must not have their removals added back.
                HasExplicitMcpServerSelection = _draftMcpSelectionCurated,
                // Only a mode picked on this draft becomes the chat's own; otherwise it follows its project.
                ApprovalMode = _draftApprovalMode,
                SandboxDisabled = _draftSandboxDisabled,
                SdkAgentName = SelectedSdkAgentName,
                LastModelUsed = SelectedModel,
                LastReasoningEffortUsed = selectedReasoningEffort,
                LastContextWindowTierUsed = selectedContextTier
            };
            if (!_dataStore.TrySetChatWorktreePath(chat, selectedWorktreePath))
            {
                if (consumeComposerPrompt)
                {
                    PromptText = prompt;
                    ReplaceReferencedChats(referencedChats);
                }
                StatusText = Loc.Git_WorktreeCleaningUp;
                return;
            }
            if (consumeComposerPrompt)
                SetDraftRunOptions(ChatRunOptions.None);
            _pendingProjectId = null;
            _dataStore.Data.Chats.Add(chat);
            CurrentChat = chat;
            // The draft's curation state now lives on the chat.
            _draftMcpSelectionCurated = false;
            createdChat = true;
            needsWorktreeCreation = IsWorktreeMode && WorktreePath is null;
        }

        // Capture before any async operations — CurrentChat may change if the user switches chats
        var targetChat = CurrentChat!;
        if (!targetChat.IsCompanion)
            targetChat.AgentRuntimeId ??= owner.Id;
        targetChat.RuntimeCanPause = service.Capabilities.CanPause;
        if (consumeComposerPrompt && !createdChat)
            SetDraftRunOptions(ChatRunOptions.None);
        if (ChatStrategies.FromOption(runOptions) is { } strategy)
        {
            Strategies!.Activate(strategy, targetChat, prompt, queuedMessage?.Author);
            runOptions = ChatRunOptions.None;
            if (queuedMessage is not null)
                queuedMessage.RunOptions = ChatRunOptions.None;
        }
        // As in SendExternalMessageAsync: what another chat sent, even if it waited here, isn't the user.
        if (queuedMessage?.SenderChatId is not null || Remote.Protocol.RemoteChatSender.TitleOf(queuedMessage?.Author) is not null)
            MarkTurnUnattended(targetChat.Id);
        else
            MarkTurnAttended(targetChat.Id);
        ClearPersistedSuggestions(targetChat);
        if (acceptedModel is null)
        {
            targetChat.LastModelUsed = SelectedModel;
            ApplyResolvedModelSelectionToChat(targetChat, selectedReasoningEffort, selectedContextTier);
        }

        // Add user message immediately so it appears before async worktree creation.
        ChatMessage? userMsg = null;
        if (queuedMessage is not null)
        {
            // The connect await above can land after the user switched chats; delivering here would put
            // the message in the wrong conversation.
            if (!targetChat.Messages.Contains(queuedMessage))
            {
                MarkQueuedBusySendFailed(queuedMessage);
                return;
            }

            // Reuse the bubble the user already saw and clear its pill, so delivery never duplicates it.
            userMsg = queuedMessage;
            if (acceptedModel is null)
            {
                userMsg.Model = SelectedModel;
                userMsg.ReasoningEffort = selectedReasoningEffort;
                userMsg.ContextWindowTier = selectedContextTier;
            }
            if (attachments is { Count: > 0 })
                userMsg.Attachments = attachments.OfType<AttachmentFile>().Select(a => a.Path).ToList();

            if (ResolveQueuedViewModel(queuedMessage) is { } queuedViewModel)
                queuedViewModel.SteerState = MessageSteerState.None;
            else
                userMsg.SteerDelivery = MessageSteerState.None;

            // A held send restored from Pause was already in the transcript, not in WaitingSends.
            if (userMsg.ReplyToSender)
                ChatQueue.BeginSubmission(targetChat, userMsg);
            QueueSaveChat(targetChat, saveIndex: true, touchIndex: userMsg.Activity is null);
            ChatUpdated?.Invoke();
        }
        else if (!isSilentRetry)
        {
            userMsg = new ChatMessage
            {
                Role = "user",
                Content = prompt,
                Author = _dataStore.Data.Settings.UserName ?? Loc.Author_You,
                Model = SelectedModel,
                ReasoningEffort = selectedReasoningEffort,
                ContextWindowTier = selectedContextTier,
                AgentId = ActiveAgent?.Id,
                SdkAgentName = SelectedSdkAgentName,
                HasAgentSelection = true,
                ActiveMcpServerNames = new List<string>(ActiveMcpServerNames),
                HasMcpSelection = true,
                Attachments = attachments?.OfType<AttachmentFile>().Select(a => a.Path).ToList() ?? [],
                ActiveSkills = BuildSkillReferences(ActiveSkillIds, _activeExternalSkillNames),
                ReplyTo = consumeComposerPrompt ? TakePendingReply(targetChat.Id) : null,
                Comments = consumeComposerPrompt ? TakePendingComments(targetChat.Id) : null,
                ReferencedChats = referencedChats,
                RunOptions = runOptions
            };
            targetChat.Messages.Add(userMsg);
            _dataStore.NoteUnsavedPromptChange();
            Messages.Add(new ChatMessageViewModel(userMsg));
            QueueSaveChat(targetChat, saveIndex: true, touchIndex: true);
            ChatUpdated?.Invoke();
            UserMessageSent?.Invoke();
        }

        BeginChatLifecycleTurn(targetChat, userMsg);
        if (isSilentRetry && targetChat.Messages is [.., { Role: "error" } retried])
        {
            targetChat.LastRetriedErrorId = retried.Id;
            QueueSaveChat(targetChat, saveIndex: false);
        }
        onAccepted?.Invoke();
        if (_agentRuntimes.Available.Count > 0 && userMsg is not null && targetChat.Messages.Count == 1)
            RebuildModelOptions();
        BeginInteractionReceiptTurn(GetOrCreateRuntimeState(targetChat.Id), userMsg);
        TrackSentTurn(targetChat, userMsg);

        CancellationTokenSource? cts = null;
        MessageOptions? sendOptions = null;
        // Everything before the message being sent, which is supplied separately as the live prompt.
        // Derived from its position rather than "all but the last", because a reused queued bubble was
        // added earlier and other messages can sit after it.
        var retainedContext = targetChat.Messages
            .TakeWhile(message => !ReferenceEquals(message, userMsg))
            .ToList();
        // What the model receives for this message: the typed text, framed with its quote when it is a reply.
        var modelPrompt = ComposeChatPrompt(targetChat, prompt, userMsg);
        var promptAdditions = BuildSendPromptAdditions(
            consumePendingSkillInjections: true, targetChat: targetChat);
        // Hoisted so the stale-session recovery path below re-applies the same skill directives:
        // the directive text is session-independent, but the recreated session still needs it.
        var skillDirectives = string.Empty;
        string? basePrompt = null;
        var localUserMessageCount = 0;
        var localAssistantMessageCount = 0;
        try
        {
            var chatId = targetChat.Id;
            var abortedPreviousTurn = ReleasePreviousTurnCancellation(chatId);
            if (abortedPreviousTurn)
            {
                // Abort the session so the SDK fully stops the old turn before
                // we send a new one. Without this, two concurrent SendAsync calls
                // end up on the same session, corrupting SDK state.
                try
                {
                    await AbortCachedTurnAsync(targetChat);
                }
                catch (Exception ex)
                {
                    HandleSendError(ex, wasCancelledByUser: false, chat: targetChat);
                    return;
                }
            }
            var runtime = GetOrCreateRuntimeState(targetChat.Id);
            // The per-chat cache owns session identity. _activeSession is only the displayed-session
            // pointer and can be temporarily null or point elsewhere while the cached session is still
            // valid. Using it here unnecessarily resumed healthy sessions and reconnected their MCPs.
            var needsSessionSetup = NeedsSessionSetup(targetChat, acceptedModel);
            ScheduleStoredSessionRecovery(targetChat, retainedContext);
            if (ConsumePendingSessionInvalidation(targetChat, acceptedModel))
                needsSessionSetup = true;

            MarkRuntimeActive(
                runtime,
                needsWorktreeCreation ? Loc.Status_CreatingWorktree : Loc.Status_Thinking);
            if (CurrentChat?.Id == targetChat.Id)
                ApplyDisplayedRuntimeState(runtime);

            cts = new CancellationTokenSource();
            var turnToken = cts.Token;
            _ctsSources[chatId] = cts;
            // Every turn carries the reader's widget states from the whole chat.
            promptAdditions += await BuildInteractionContextAsync(targetChat, turnToken);

            // Lazily create the worktree after the user message is visible. Registering the turn
            // cancellation first lets Stop prevent the prompt from being sent once creation returns.
            if (needsWorktreeCreation)
            {
                _pendingWorktreeCreations.Add(chatId);
                ExternalWorktreeCreationResult worktreeResult;
                try
                {
                    worktreeResult = await CreateWorktreeForChatAsync(
                        targetChat,
                        attachments,
                        userMsg,
                        announceProgress: true);
                }
                finally
                {
                    _pendingWorktreeCreations.Remove(chatId);
                }

                if (turnToken.IsCancellationRequested)
                {
                    if (userMsg is not null)
                        RemoveCanceledPreSendMessage(targetChat, userMsg);
                    ScheduleQueuedBusySendDrain(chatId);
                    return;
                }

                var worktreeError = worktreeResult.Error;
                if (worktreeError is not null)
                    IsWorktreeMode = false;
            }

            // Rebase attachment paths for existing worktrees (e.g. files dragged from the
            // project directory while an existing worktree is already selected).
            if (!needsWorktreeCreation
                && WorktreePath is { Length: > 0 } wtPath
                && attachments is { Count: > 0 }
                && userMsg is not null)
            {
                var projDir = GetProjectWorkingDirectory();
                var effectiveWorktreeDir = GitService.ResolveWorktreeWorkingDirectory(wtPath, projDir);
                RebaseAttachmentPaths(attachments, userMsg, projDir, effectiveWorktreeDir);
            }

            if (createdChat)
            {
                QueueRefreshCodingProjectState();
                QueueGeneratedChatTitle(targetChat, prompt);
            }
            else
            {
                TryPrepareFirstExternalMessageTitle(targetChat, prompt);
            }

            var needsReplayPrompt = false;
            var sessionLostSkillLoads = false;
            if (needsSessionSetup)
            {
                var previousSessionId = targetChat.RuntimeSessionId;
                var ok = await EnsureSessionAsync(
                    targetChat, turnToken, holdForConnectorSignIn: true, startingMessage: userMsg);
                // Stop while the message waited for a connector sign-in ends that wait quietly and disposes
                // this turn's cancellation, so report the stop before anything reads cts.Token.
                turnToken.ThrowIfCancellationRequested();
                if (!ok)
                {
                    HandleSendError(
                        new InvalidOperationException(Loc.Status_OriginalSessionUnavailable),
                        wasCancelledByUser: false,
                        overrideMessage: Loc.Status_OriginalSessionUnavailable,
                        chat: targetChat);
                    return;
                }

                // Retained history can outlive the session after a fork or a failed edit replacement.
                needsReplayPrompt = ShouldReplayTranscriptAfterSessionReset(
                    createdChat, previousSessionId, targetChat.RuntimeSessionId, CountRetainedMessages(targetChat, retainedContext));

                // Skills are one-shot per session: a replacement session carries none of the loads
                // from earlier turns, so every still-selected skill has to be activated again rather
                // than only the ones queued since the last send.
                sessionLostSkillLoads = SessionChanged(previousSessionId, targetChat.RuntimeSessionId);

                _ = RefreshQuotaAsync(service);
            }

            // The user can switch chats during setup. Only the target's session owns this turn.
            var agent = SessionForTurn(targetChat);
            RestoreDisplayedSessionFromCache();

            skillDirectives = await ActivateTurnExternalSkillsAsync(agent, targetChat, sessionLostSkillLoads, turnToken);
            // The chats this message brings in travel with it, so a recovery replay keeps them too.
            modelPrompt += await BuildReferencedChatsContextAsync(userMsg, turnToken);
            var replaysHistory = needsReplayPrompt || targetChat.NeedsCompanionHandover;
            basePrompt = replaysHistory
                ? await BuildSessionReplayAsync(targetChat, retainedContext, modelPrompt, turnToken)
                : modelPrompt;
            sendOptions = new MessageOptions
            {
                Prompt = skillDirectives + basePrompt + promptAdditions,
                // A replayed transcript isn't the message alone, so its turn isn't found by the message's ID.
                ClientTurnId = replaysHistory || userMsg is null ? null : SentTurn.IdOf(userMsg.Id)
            };
            ApplyMessageAttachments(sendOptions, attachments, userMsg?.Comments);

            localUserMessageCount = _dataStore.CountUserMessages(targetChat);
            localAssistantMessageCount = CountCompletedAssistantMessages(targetChat);
            await PrepareTurnTrackingAsync(targetChat, agent, localUserMessageCount, localAssistantMessageCount,
                abortedPreviousTurn, turnToken, startingMessage: userMsg);
            // Don't mistake the SDK's turn-start echo for a steer being consumed.
            runtime.ExpectTurnStartUserEcho = true;
            await SendPauseAwareAsync(targetChat, agent, sendOptions, turnToken, runOptions: runOptions, startingMessage: userMsg);
            ClearPendingExternalSkillInjections();
        }
        catch (Exception ex) when (cts is not null && sendOptions is not null && service.GetSendRecovery(ex) == SendRecovery.Resume)
        {
            // Stale session cache — evict and resume
            try
            {
                StatusText = Loc.Status_Reconnecting;
                var previousSessionId = targetChat.RuntimeSessionId;
                EvictSessionHandleForSameIdResume(targetChat, ex);
                var ok = await EnsureSessionAsync(
                    targetChat, cts.Token, holdForConnectorSignIn: true, startingMessage: userMsg);
                if (cts.IsCancellationRequested)
                    throw new OperationCanceledException();
                if (!ok)
                {
                    ClearPendingTurnTracking(targetChat.Id);
                    HandleSendError(
                        new InvalidOperationException(Loc.Status_OriginalSessionUnavailable),
                        wasCancelledByUser: false,
                        overrideMessage: Loc.Status_OriginalSessionUnavailable,
                        chat: targetChat);
                    return;
                }
                var recovered = SessionForTurn(targetChat);
                RestoreDisplayedSessionFromCache();
                var sessionLostHistory = SessionChanged(previousSessionId, targetChat.RuntimeSessionId);
                // Pending activation may have failed on the stale handle even when its history survives.
                skillDirectives = await ActivateTurnExternalSkillsAsync(recovered, targetChat, sessionLostHistory, cts.Token);
                if (sessionLostHistory)
                {
                    basePrompt = await BuildSessionReplayAsync(targetChat, retainedContext, modelPrompt, cts.Token);
                    sendOptions.ClientTurnId = null;
                }
                sendOptions.Prompt = skillDirectives + basePrompt + promptAdditions;
                await PrepareTurnTrackingAsync(targetChat, recovered, localUserMessageCount, localAssistantMessageCount,
                    verifyWithLiveEvents: true, cts.Token, retry: true);
                // Recovery replay is also a turn-start send: expect (and skip) its one turn-start echo.
                // `runtime` is scoped to the try above, so re-fetch the same cached per-chat state here.
                GetOrCreateRuntimeState(targetChat.Id).ExpectTurnStartUserEcho = true;
                await SendPauseAwareAsync(targetChat, recovered, sendOptions, cts.Token, runOptions: runOptions, startingMessage: userMsg);
                ClearPendingExternalSkillInjections();
            }
            catch (Exception retryEx)
            {
                if (service.GetSendRecovery(retryEx) == SendRecovery.Reconnect)
                {
                    var recovery = await TryRecoverTransportSendAsync(targetChat, sendOptions, userMsg, runOptions: runOptions);
                    RestoreDisplayedSessionFromCache();
                    if (recovery.Recovered)
                        return;

                    ClearPendingTurnTracking(targetChat.Id);
                    HandleSendError(retryEx, cts.IsCancellationRequested, recovery.FailureMessage, chat: targetChat);
                    return;
                }

                ClearPendingTurnTracking(targetChat.Id);
                HandleSendError(retryEx, cts.IsCancellationRequested, chat: targetChat);
            }
        }
        catch (Exception ex) when (sendOptions is not null && service.GetSendRecovery(ex) == SendRecovery.Reconnect)
        {
            var recovery = await TryRecoverTransportSendAsync(targetChat, sendOptions, userMsg, runOptions: runOptions);
            RestoreDisplayedSessionFromCache();
            if (recovery.Recovered)
                    return;

            ClearPendingTurnTracking(targetChat.Id);
            HandleSendError(ex, cts?.IsCancellationRequested == true, recovery.FailureMessage, chat: targetChat);
        }
        catch (OperationCanceledException) when (cts is not null && !cts.IsCancellationRequested)
        {
            // SDK cancelled internally (e.g. MCP server failure) — surface as error
            var errorText = string.Format(Loc.Status_Error, Loc.Status_SessionCanceled);
            var runtime = GetOrCreateRuntimeState(targetChat.Id);
            ReconcileInProgressSubagentTools(targetChat, "Failed");
            MarkRuntimeTerminal(runtime, errorText);
            PublishTerminalChatLifecycleEventOnce(
                targetChat,
                ChatLifecycleEventTypes.Error,
                Loc.Status_SessionCanceled);
            // Terminal failure with no further session events to release the queue.
            RestoreUnsubmittedInput(targetChat, userMsg);
            FailQueuedBusySends(targetChat.Id);
            ClearPendingTurnTracking(targetChat.Id);

            if (CurrentChat?.Id == targetChat.Id)
            {
                StatusText = errorText;
                IsBusy = false;
                IsStreaming = false;
                _transcriptBuilder.HideTypingIndicator();
                _transcriptBuilder.CloseCurrentToolGroup();
                _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by StopGeneration — expected, no error to surface
            ClearPendingTurnTracking(targetChat.Id);
        }
        catch (Exception ex) when (cts is not null)
        {
            ClearPendingTurnTracking(targetChat.Id);
            HandleSendError(ex, cts.IsCancellationRequested, chat: targetChat);
        }
    }

    private void RemoveCanceledPreSendMessage(Chat chat, ChatMessage message)
    {
        if (!chat.Messages.Remove(message))
            return;

        if (CurrentChat?.Id == chat.Id)
        {
            var visibleMessage = Messages.FirstOrDefault(item => ReferenceEquals(item.Message, message));
            if (visibleMessage is not null)
                Messages.Remove(visibleMessage);
        }

        QueueSaveChat(chat, saveIndex: true, touchIndex: true);
        ChatUpdated?.Invoke();
    }

    private static async Task<bool> TryReconnectAsync(IAgentService service, CancellationToken ct)
    {
        try
        {
            await service.ForceReconnectAsync(ct);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Retries after a connection loss by sending "Try again" silently
    /// (no visible user message bubble) so the conversation continues seamlessly.</summary>
    private async Task RetryAfterConnectionLossAsync()
    {
        if (CurrentChat is not { } chat || IsEditingMessage || IsPreparingEditedResend)
            return;

        var service = _agentRuntimes.ForChat(chat).RequireService();
        if (!service.IsConnected)
        {
            try { await service.ConnectAsync(); }
            catch { StatusText = Loc.Status_CheckAccess; return; }
        }

        if (CurrentChat?.Id == chat.Id && !IsEditingMessage && !IsPreparingEditedResend)
        {
            try
            {
                await SendSilentRetryAsync();
            }
            catch (Exception ex)
            {
                HandleSendError(ex, wasCancelledByUser: false, chat: chat);
            }
        }
    }

    private Task SendSilentRetryAsync(Action? onAccepted = null) =>
        SendMessageCore("Try again", consumeComposerPrompt: false, isSilentRetry: true, onAccepted: onAccepted);

    private async Task<(CancellationTokenSource? TurnCts, string? FailureMessage)> TryRecoverTransportConnectionAsync(
        Chat chat, ChatMessage? startingMessage, Func<bool>? ownsRequest = null,
        Func<CancellationTokenSource>? replaceRequest = null)
    {
        // Copilot's reconnect cancels and clears every request's token, which doesn't end the send it recovers. One
        // its owner ended meanwhile (Stop, its caller, or a newer request in the chat) takes no further step, and no
        // replacement takes another request's place.
        bool Owned() => ownsRequest?.Invoke() != false;
        try
        {
            if (!Owned())
                return (null, null);
            using var reconnectCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var runtime = GetOrCreateRuntimeState(chat.Id);
            MarkRuntimeActive(runtime, Loc.Status_Reconnecting, isStreaming: false);
            if (CurrentChat?.Id == chat.Id)
                ApplyDisplayedRuntimeState(runtime);

            if (!await TryReconnectAsync(_agentRuntimes.ForChat(chat).RequireService(), reconnectCts.Token))
                return (null, Loc.Status_ConnectionRecoveryFailed);
            if (!Owned())
                return (null, null);

            if (!await EnsureSessionAsync(chat, reconnectCts.Token, allowCreateFallback: false, startingMessage: startingMessage))
                return (null, Loc.Status_OriginalSessionUnavailable);
            if (!Owned())
                return (null, null);

            var recoveredTurnCts = replaceRequest?.Invoke() ?? new CancellationTokenSource();
            _ctsSources[chat.Id] = recoveredTurnCts;
            return (recoveredTurnCts, null);
        }
        catch
        {
            return (null, Loc.Status_ConnectionRecoveryFailed);
        }
    }

    private async Task<(bool Recovered, string? FailureMessage)> TryRecoverTransportSendAsync(
        Chat chat,
        MessageOptions sendOptions,
        ChatMessage? startingMessage,
        bool useStoredModelOptions = false,
        Action? validateBeforeSubmit = null,
        ChatRunOptions runOptions = ChatRunOptions.None,
        Func<bool>? ownsRequest = null,
        Func<CancellationTokenSource>? replaceRequest = null)
    {
        var pendingRuntime = GetOrCreateRuntimeState(chat.Id);
        int pendingSessionUserMessageCount;
        int pendingAssistantCount;
        lock (pendingRuntime)
        {
            pendingSessionUserMessageCount = pendingRuntime.PendingSessionUserMessageCount;
            pendingAssistantCount = pendingRuntime.PendingAssistantMessageCount;
        }

        var (recoveredTurnCts, failureMessage) = await TryRecoverTransportConnectionAsync(
            chat, startingMessage, ownsRequest, replaceRequest);
        // Use the session from cache — _activeSession may have been restored to the displayed chat
        if (recoveredTurnCts is null || CachedSession(chat.Id) is not { } recoveredSession)
            return (false, failureMessage ?? Loc.Status_ConnectionRecoveryFailed);
        RestoreDisplayedSessionFromCache();

        var recoveredAnalysis = await AnalyzePendingTurnRecoveryAsync(
            recoveredSession,
            pendingSessionUserMessageCount,
            recoveredTurnCts.Token);
        // Recovery acts only while the request's owner still has it, checked now that the session is read and again
        // after each later step that yields before the turn is settled. Ended by then, it neither sends the message
        // again nor settles the chat's turn, which is Stop's or a newer request's.
        if (EndedWhileRecovering())
            return (false, null);
        if (!recoveredAnalysis.UserMessageObserved)
        {
            MarkRuntimeActive(pendingRuntime, Loc.Status_ConnectionRecoveredRetry);
            if (CurrentChat?.Id == chat.Id)
                ApplyDisplayedRuntimeState(pendingRuntime);

            var expected = await recoveredSession.GetExpectedUserMessageCountAsync(
                pendingSessionUserMessageCount, verifyWithLiveEvents: true, recoveredTurnCts.Token);
            if (EndedWhileRecovering())
                return (false, null);
            if (expected is null)
                return (false, Loc.Status_ConnectionRecoveryFailed);
            SetPendingSessionUserMessageCount(chat.Id, expected.Value);
            await SendPauseAwareAsync(chat, recoveredSession, sendOptions.Clone(), recoveredTurnCts.Token,
                useStoredModelOptions: useStoredModelOptions, validateBeforeSubmit: validateBeforeSubmit,
                runOptions: runOptions, startingMessage: startingMessage);
            return (true, null);
        }

        ClearPendingInput(chat, startingMessage);
        if (await ApplyRecoveredTurnStateAsync(chat, recoveredAnalysis, pendingAssistantCount, ownsRequest: ownsRequest))
        {
            return (true, null);
        }
        if (EndedWhileRecovering())
            return (false, null);

        if (recoveredAnalysis.ActiveToolCount > 0)
        {
            SchedulePostToolReconciliation(chat.Id, treatCompletedTurnAsIdle: true);
            return (true, null);
        }

        if (recoveredAnalysis.ActiveToolCount == 0
            && CountCompletedAssistantMessages(chat) > pendingAssistantCount)
        {
            if (!await FinalizeRecoveredAssistantMessagesAsync(chat, ownsRequest) && EndedWhileRecovering())
                return (false, null);
            return (true, null);
        }

        var recoveredByWaiting = await WaitForRecoveredTurnAsync(
            recoveredSession,
            chat,
            pendingSessionUserMessageCount,
            pendingAssistantCount,
            recoveredTurnCts.Token,
            ownsRequest);
        if (!recoveredByWaiting && EndedWhileRecovering())
            return (false, null);
        return (recoveredByWaiting, recoveredByWaiting ? null : Loc.Status_ConnectionRecoveryFailed);

        // The request's owner ended it while recovery read the session. The replacement it took goes too.
        bool EndedWhileRecovering()
        {
            if (ownsRequest?.Invoke() != false)
                return false;
            if (ReferenceEquals(_ctsSources.GetValueOrDefault(chat.Id), recoveredTurnCts))
                ReleaseChatCancellation(chat.Id, cancel: true);
            return true;
        }
    }

    /// <summary>Restores <see cref="_activeSession"/> from the displayed chat's authoritative cache
    /// entry. This also repairs a temporarily cleared display pointer without resuming the session.</summary>
    private void RestoreDisplayedSessionFromCache()
    {
        _activeSession = CurrentChat is { } chat ? CachedSession(chat.Id) : null;
    }

    private int CountCompletedAssistantMessages(Chat chat)
        => _dataStore.CountAnsweredAssistantMessages(chat);

    private async Task<string> BuildSessionReplayAsync(
        Chat chat, List<ChatMessage> tailContext, string latestPrompt, CancellationToken ct, bool wasEdited = false)
    {
        if (chat.NeedsCompanionHandover)
            return BuildReplayPrompt(
                await ReadCompanionHandoverAsync(chat, tailContext, ct),
                latestPrompt,
                "This chat goes on from an earlier session. Its latest messages are below. Older ones aren't included.",
                "Pick up where it left off.",
                "Latest message:");

        // A replacement on the same runtime gets the stored conversation and the tail before this message.
        var history = await _dataStore.ReadHistoryConversationAsync(chat, ct);
        if (history.Count == 0)
            history = tailContext;
        else
            history.AddRange(tailContext);
        return wasEdited
            ? BuildEditedReplayPrompt(history, latestPrompt)
            : BuildSessionRecoveryReplayPrompt(history, latestPrompt);
    }

    /// <summary>Messages before the one being sent, counting the chat's stored history.</summary>
    private int CountRetainedMessages(Chat chat, List<ChatMessage> tailContext)
        => tailContext.Count + _dataStore.GetTranscriptWindow(chat).HistoryCount;

    private bool WasCancelledByUser(Guid? chatId)
        => chatId.HasValue && _ctsSources.GetValueOrDefault(chatId.Value)?.IsCancellationRequested == true;

    /// <returns>The pending turn it started, so a send clears only its own.</returns>
    private async Task<PendingTurn> PrepareTurnTrackingAsync(Chat chat, IAgentSession session, int userCount,
        int assistantCount, bool verifyWithLiveEvents, CancellationToken ct, bool retry = false, ChatMessage? startingMessage = null)
    {
        var expected = await session.GetExpectedUserMessageCountAsync(userCount, verifyWithLiveEvents, ct);
        // Take a BYOK rate slot only on the initial send. Transport retries reuse it.
        if (!retry && session.Capabilities.AcceptsAccountModels)
            await AcquireByokRateSlotAsync(chat, ct, startingMessage);
        return PreparePendingTurnTracking(chat, expected ?? 0, assistantCount);
    }

    internal bool CanStartTurnOnReadySession(Chat chat, string? requestedModel = null)
        => !chat.IsPaused
           && !IsAssistantBusy(chat.Id)
           && (!_runtimeStates.TryGetValue(chat.Id, out var runtime) || !runtime.IsStopping)
           && !HasPendingQuestion(chat.Id)
           && !HasPendingPermissionRequest(chat.Id)
           && CachedSession(chat.Id) is not null
           && IsCachedSessionReadyForUse(chat.Id, requestedModel);

    /// <summary>
    /// The per-chat cache, not <see cref="_activeSession"/>, determines whether a session must be
    /// created or resumed. The active pointer is presentation state and may be temporarily cleared
    /// even while the chat still owns a valid cached session.
    /// </summary>
    internal bool NeedsSessionSetup(Chat chat, string? requestedModel = null)
    {
        if (string.IsNullOrWhiteSpace(chat.RuntimeSessionId)
            || CachedSession(chat.Id) is not { } cachedSession)
        {
            return true;
        }

        try
        {
            return !ReferenceEquals(cachedSession.Service, _agentRuntimes.ForChat(chat).Service)
                || !cachedSession.IsConnected || cachedSession.SessionId != chat.RuntimeSessionId
                || !IsCachedSessionReadyForUse(chat.Id, requestedModel);
        }
        catch (ObjectDisposedException)
        {
            InvalidateLocalSessionCache(chat);
            return true;
        }
    }

    /// <summary>
    /// The single turn-abort primitive. The RPC result acknowledges interruption; session.idle is an
    /// activity notification, not an abort acknowledgement, and may never follow a background-only abort.
    /// </summary>
    private Task<bool> AbortCachedTurnAsync(
        Chat chat,
        CancellationToken cancellationToken = default)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        if (runtime.AbortOperation is { IsCompleted: false } pending)
            return pending.WaitAsync(cancellationToken);

        return runtime.AbortOperation = AbortCachedTurnCoreAsync(chat, cancellationToken);
    }

    private async Task<bool> AbortCachedTurnCoreAsync(
        Chat chat,
        CancellationToken cancellationToken = default)
    {
        var chatId = chat.Id;
        var session = CachedSession(chatId);
        if (session is null)
        {
            if (!CapabilitiesFor(chat).HasBackgroundTasks || string.IsNullOrWhiteSpace(chat.RuntimeSessionId))
                return false;

            var resumed = await EnsureSessionAsync(
                chat,
                cancellationToken,
                allowCreateFallback: false);
            if (!resumed || (session = CachedSession(chatId)) is null)
            {
                throw new InvalidOperationException(
                    Loc.Status_OriginalSessionUnavailable);
            }
        }

        SetManualStopRequested(chatId, true);
        await session.AbortAsync(cancellationToken);

        return true;
    }

    /// <summary>Returns a cached session only when it is still usable on the current CLI connection.</summary>
    private async Task<IAgentSession?> TryGetReusableCachedSessionAsync(Chat chat, CancellationToken ct)
    {
        if (CachedSession(chat.Id) is not { } cachedSession)
            return null;

        try
        {
            await cachedSession.ValidateAsync(ct);
            if (!ReferenceEquals(CachedSession(chat.Id), cachedSession))
                return null;
            GetOrCreateRuntimeState(chat.Id).LastSessionActivityUtc = DateTimeOffset.UtcNow;
            return cachedSession;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Chat] Cannot reuse the session for {0}: {1}", chat.Id, ex.Message);
            if (ReferenceEquals(CachedSession(chat.Id), cachedSession))
                InvalidateLocalSessionCache(chat);
            return null;
        }
    }

    /// <summary>Evicts a stale session from the local cache so EnsureSessionAsync will
    /// re-establish it via ResumeSessionAsync, preserving server-side context.</summary>
    private void InvalidateLocalSessionCache(Chat chat)
    {
        // A transport without the SDK's same-ID adoption protocol releases its own connection.
        var invalidatedSession = CachedSession(chat.Id);
        switch (invalidatedSession?.TryDetachForResume())
        {
            case null or SessionDetach.Release:
                ReleaseAttachedSession(chat.Id);
                return;
            case SessionDetach.Failed:
                // The original attachment still owns the ID. A second handle would conflict.
                return;
        }

        _sessionMcpPlans.Remove(chat.Id);
        DisposeSessionSubscription(chat.Id);

        if (CurrentChat?.Id == chat.Id
            || ReferenceEquals(_activeSession, invalidatedSession))
        {
            ClearActiveSessionState();
        }

        // Do not send session.detach on invalidation: every caller intends an immediate same-ID
        // resume, and destroy can hang on the unhealthy CLI that triggered recovery. Instead remove
        // the old handle from the SDK registry synchronously and retain it under Lumi ownership. A
        // successful same-ID resume adopts the server session; every abandonment path below releases
        // this retained handle and reaps its MCP subprocesses.
        _sessionCache.Remove(chat.Id);
        if (_sessionsPendingResume.Remove(chat.Id, out var previousCandidate)
            && !ReferenceEquals(previousCandidate, invalidatedSession)
            && !string.Equals(
                previousCandidate.SessionId,
                invalidatedSession.SessionId,
                StringComparison.Ordinal))
        {
            TrackSessionRelease(chat.Id, previousCandidate);
        }

        _sessionsPendingResume[chat.Id] = invalidatedSession;
    }

    private void EvictSessionHandleForSameIdResume(Chat chat, Exception cause)
    {
        if (cause is CopilotAccountReloadRequiredException)
        {
            // The account check ran before submission. Pause must hold the original prompt,
            // not abort it and send an empty continuation. The retry records its own ordinal.
            ClearPendingTurnTracking(chat.Id);
            ReleaseCachedSessionForSameIdResume(chat);
        }
        else
            InvalidateLocalSessionCache(chat);
    }

    /// <summary>
    /// Releases the cached session handle via <c>session.detach</c> while keeping
    /// <see cref="Chat.RuntimeSessionId"/> and in-flight turn tracking intact, so the next
    /// <see cref="EnsureSessionAsync"/> performs a cold same-ID resume on the requested account.
    /// </summary>
    private void ReleaseCachedSessionForSameIdResume(Chat chat)
    {
        _sessionMcpPlans.Remove(chat.Id);
        ReleaseAttachedSession(chat.Id);
        if (CurrentChat?.Id == chat.Id)
            ClearActiveSessionState();
    }

    /// <summary>Clears the in-memory active session pointer.</summary>
    private void ClearActiveSessionState()
    {
        _activeSession = null;
    }

    private void DetachPersistedSession(Chat chat, string? sessionId = null)
    {
        var detachedSessionId = sessionId ?? chat.RuntimeSessionId;
        if (detachedSessionId is not null && CapabilitiesFor(chat).AcceptsAccountModels
            && !_dataStore.Data.Settings.UseBYOKOnly
            && !ByokConfigHelper.IsByokModel(chat.LastModelUsed)
            && chat.CopilotCreditUsage is null)
            chat.CopilotCreditUsage = new(detachedSessionId, SessionPartial: true);
        DisposeSessionSubscription(chat.Id);

        // Best-effort release every matching handle so its MCP subprocesses are reaped rather than
        // orphaned. This includes an invalidated handle retained while same-ID resume was attempted.
        IAgentSession? releasedSession = null;
        if (CachedSession(chat.Id) is { } cachedSession
            && (string.IsNullOrWhiteSpace(detachedSessionId)
                || string.Equals(cachedSession.SessionId, detachedSessionId, StringComparison.Ordinal)))
        {
            _sessionCache.Remove(chat.Id);
            TrackSessionRelease(chat.Id, cachedSession);
            releasedSession = cachedSession;
        }

        if (_sessionsPendingResume.TryGetValue(chat.Id, out var pendingSession)
            && (string.IsNullOrWhiteSpace(detachedSessionId)
                || string.Equals(pendingSession.SessionId, detachedSessionId, StringComparison.Ordinal)))
        {
            _sessionsPendingResume.Remove(chat.Id);
            if (releasedSession is null
                || (!ReferenceEquals(releasedSession, pendingSession)
                    && !string.Equals(
                        releasedSession.SessionId,
                        pendingSession.SessionId,
                        StringComparison.Ordinal)))
            {
                TrackSessionRelease(chat.Id, pendingSession);
            }
        }
        _sessionMcpPlans.Remove(chat.Id);
        if (CurrentChat?.Id == chat.Id && _activeSession?.SessionId == detachedSessionId)
        {
            ClearActiveSessionState();
        }

        chat.RuntimeSessionId = null;
        ResetContextForSessionInvalidation(chat);
        if (CurrentChat?.Id == chat.Id)
            NotifyCopilotCreditUsageChanged();
        _dataStore.MarkChatChanged(chat);
    }

    private string BuildSendPromptAdditions(
        bool consumePendingSkillInjections = true,
        Chat? targetChat = null)
    {
        var builder = new StringBuilder();
        var hasActivatedSkillsSection = false;

        void AppendActivatedSkillsHeader()
        {
            if (hasActivatedSkillsSection)
                return;

            builder.Append("\n\n--- Activated Skills (apply these to help with the request) ---\n");
            hasActivatedSkillsSection = true;
        }

        if (consumePendingSkillInjections && _pendingSkillInjections.Count > 0)
        {
            var injectedSkills = ResolveSkillsByIds(_pendingSkillInjections);
            _pendingSkillInjections.Clear();

            if (injectedSkills.Count > 0)
            {
                AppendActivatedSkillsHeader();
                foreach (var skill in injectedSkills)
                {
                    builder.Append("\n### ")
                        .Append(skill.Name)
                        .Append('\n')
                        .Append(skill.Content)
                        .Append('\n');
                }
            }
        }

        var contextChat = targetChat ?? CurrentChat;
        // A chat's apps, older ones included, are in memory while it is loaded (see GetAppMessages).
        if (contextChat is not null)
        {
            builder.Append(EmbeddedAppData.BuildModelContext(_dataStore.GetAppMessages(contextChat)));
            builder.Append(ConfigurationFor(contextChat)?.TurnContext?.Invoke());
        }
        if (contextChat is { IsCompanion: true } && TakeCompanionNotes(contextChat) is { Length: > 0 } reactions)
            builder.Append("\n\n").Append(reactions);
        if (contextChat is { IsCompanion: true } && TakeCompanionProfileNote(contextChat) is { Length: > 0 } profileNote)
            builder.Append("\n\n").Append(profileNote);
        if (contextChat is { IsCompanion: true } && TakeCompanionDigest(contextChat) is { Length: > 0 } digest)
            builder.Append("\n\n").Append(digest);
        if (contextChat is { LocalApiKeyId: null } && _staleBackgroundJobPromptChats.Remove(contextChat.Id))
        {
            builder.Append(SystemPromptBuilder.BuildBackgroundJobsContext(
                _dataStore.SnapshotBackgroundJobs(),
                authoritative: true));
        }
        if (contextChat is { LocalApiKeyId: null })
            builder.Append(DescribeSources(contextChat));

        return builder.ToString();
    }

    /// <summary>
    /// The reader's current widget states anywhere in the chat, for the prompt: every turn tells the
    /// model what the reader filled in or checked, stored answers included.
    /// </summary>
    private async Task<string> BuildInteractionContextAsync(Chat chat, CancellationToken cancellationToken)
    {
        try
        {
            return InteractiveResponseState.BuildPromptContext(
                await _dataStore.ReadInteractionMessagesAsync(chat, cancellationToken).ConfigureAwait(true));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning($"[Chat] Could not read the chat's widget states: {ex.Message}");
            return InteractiveResponseState.BuildPromptContext(_dataStore.GetLoadedMessages(chat));
        }
    }

    /// <summary>
    /// Activates the file-based Copilot skills the user selected for this turn and returns the
    /// directives to prepend to the outgoing prompt.
    /// </summary>
    /// <remarks>
    /// Uses the SDK's own slash-command path (<c>session.commands.invoke</c>) rather than pasting
    /// skill markdown into the prompt, so Lumi behaves exactly like the Copilot CLI: the returned
    /// directive tells the agent to call the native <c>skill</c> tool, and the CLI streams the real
    /// skill content back as a skill-invoked event. That keeps skills one-shot per turn and lets the
    /// transcript render the load the same way an agent-initiated skill load is rendered.
    /// </remarks>
    private async Task<string> ActivateExternalSkillsAsync(
        IAgentSession? session,
        Chat chat,
        IReadOnlyList<string> skillNames,
        CancellationToken ct)
    {
        if (session is null || skillNames.Count == 0)
            return string.Empty;

        var builder = new StringBuilder();
        var commandIds = await ResolveSkillCommandIdsAsync(session, ct).ConfigureAwait(true);
        foreach (var skillName in skillNames)
        {
            try
            {
                var commandId = ResolveSkillCommandId(commandIds, skillName);
                var result = await session.InvokeCommandAsync(commandId, string.Empty, ct);
                if (result is Microsoft.Copilot.Rpc.SlashCommandInvocationResultAgentPrompt { Prompt: { Length: > 0 } directive })
                    builder.Append(directive).Append('\n');
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (session.Service.GetSendRecovery(ex) != SendRecovery.None)
            {
                // The skill is fine — the session is stale or unreachable. Abandon activation
                // silently and let the caller's own send recovery recreate the session; that path
                // re-activates every still-selected skill against the replacement session.
                Debug.WriteLine($"[Skills] Session unavailable while activating '{skillName}': {ex.Message}");
                return string.Empty;
            }
            catch (Exception ex)
            {
                // A skill can be offered but unknown to this session (renamed, deleted, or an
                // unreadable definition). Report it instead of sending a turn that silently lacks
                // the skill the user asked for.
                Debug.WriteLine($"[Skills] Failed to activate '{skillName}': {ex.Message}");
                AppendSkillActivationError(chat, skillName);
            }
        }

        return builder.Length == 0 ? string.Empty : builder.ToString() + "\n";
    }

    /// <summary>
    /// Lists the slash commands this session registered for skills.
    /// </summary>
    /// <remarks>
    /// A skill's invocable command id is not always its name: plugin-supplied skills are namespaced
    /// as <c>&lt;plugin&gt;:&lt;skill&gt;</c>. Asking the session rather than assuming keeps
    /// activation working for every source without Lumi encoding the CLI's naming rule.
    /// </remarks>
    private static async Task<IReadOnlyList<string>> ResolveSkillCommandIdsAsync(
        IAgentSession session,
        CancellationToken ct)
    {
        try
        {
            var commands = await session.ListCommandsAsync(ct).ConfigureAwait(true);
            return commands?.Commands is { Count: > 0 } list
                ? list.Where(static command => !string.IsNullOrWhiteSpace(command.Name))
                    .Select(static command => command.Name)
                    .ToArray()
                : [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"[Skills] Could not list session commands: {ex.Message}");
            return [];
        }
    }

    /// <summary>Maps a skill name onto the command id this session accepts for it.</summary>
    internal static string ResolveSkillCommandId(IReadOnlyList<string> commandIds, string skillName)
    {
        foreach (var id in commandIds)
        {
            if (string.Equals(id, skillName, StringComparison.OrdinalIgnoreCase))
                return id;
        }

        // Plugin skills are registered as "<plugin>:<skill>" while the catalog reports the bare
        // name, and a skill whose front-matter name contains spaces is registered by its slug. Try
        // both shapes before giving up.
        return MatchCommandId(commandIds, skillName)
            ?? MatchCommandId(commandIds, CapabilitySnapshot.Slugify(skillName))
            ?? skillName;
    }

    /// <summary>
    /// Finds the single command id equal to <paramref name="name"/> or ending in
    /// <c>:&lt;name&gt;</c>. Returns null when nothing matches, or when two plugins both provide it
    /// — picking arbitrarily could run the wrong skill, so the runtime decides instead.
    /// </summary>
    private static string? MatchCommandId(IReadOnlyList<string> commandIds, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        string? match = null;
        foreach (var id in commandIds)
        {
            var separator = id.LastIndexOf(':');
            var candidate = separator < 0 ? id : id[(separator + 1)..];
            if (!string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (match is not null)
                return null;

            match = id;
        }

        return match;
    }

    /// <summary>
    /// Resolves the external-skill directives for an outgoing turn.
    /// </summary>
    /// <param name="sessionLostHistory">
    /// True when the turn runs on a session that does not contain the earlier skill loads (freshly
    /// created, recreated, or rewound past them). Skills are one-shot per session, so such a session
    /// needs every still-selected skill re-activated, not just the ones selected since the last send.
    /// </param>
    /// <remarks>
    /// The pending queue is intentionally left intact; callers drain it with
    /// <see cref="ClearPendingExternalSkillInjections"/> only once the send is accepted, so a failed
    /// or cancelled turn does not silently lose the activation the composer still advertises.
    /// </remarks>
    private Task<string> ActivateTurnExternalSkillsAsync(
        IAgentSession? session,
        Chat chat,
        bool sessionLostHistory,
        CancellationToken ct,
        ChatMessage? resend = null)
    {
        // A resent message's repo skills are its own chat's, also while another chat is shown.
        if (sessionLostHistory && resend is not null)
            return ActivateExternalSkillsAsync(session, chat,
                ResolveSkillSelectionsFromReferences(resend.ActiveSkills, chat).ExternalSkillNames, ct);
        var names = sessionLostHistory ? _activeExternalSkillNames : _pendingExternalSkillInjections;
        if (names.Count == 0)
            return Task.FromResult(string.Empty);

        return ActivateExternalSkillsAsync(
            session,
            chat,
            names.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            ct);
    }

    /// <summary>Drains the pending queue once a turn carrying its activations has been accepted.</summary>
    private void ClearPendingExternalSkillInjections() => _pendingExternalSkillInjections.Clear();

    private void AppendSkillActivationError(Chat chat, string skillName)
    {
        var errorMsg = new ChatMessage
        {
            Role = "error",
            Author = Loc.Author_Lumi,
            Content = string.Format(Loc.Status_SkillActivationFailed, skillName)
        };
        chat.Messages.Add(errorMsg);

        if (CurrentChat?.Id == chat.Id)
            Messages.Add(new ChatMessageViewModel(errorMsg));
    }

    // An agent can reuse the same id in every process. Compare the chat's saved ids: for a
    // replacement that doesn't persist on create, the saved id stays null until the first send.
    private static bool SessionChanged(string? previousSessionId, string? currentSessionId) =>
        string.IsNullOrWhiteSpace(previousSessionId) || previousSessionId != currentSessionId;

    private static bool ShouldReplayTranscriptAfterSessionReset(
        bool chatWasCreatedThisTurn,
        string? previousSessionId,
        string? currentSessionId,
        int retainedContextCount)
    {
        if (chatWasCreatedThisTurn || retainedContextCount == 0)
            return false;

        return SessionChanged(previousSessionId, currentSessionId);
    }

    /// <summary>Handles a send error by surfacing it as a status + error message in the transcript.</summary>
    private void HandleSendError(Exception ex, bool wasCancelledByUser, string? overrideMessage = null, Chat? chat = null)
    {
        var receiptChat = chat ?? CurrentChat;
        if (receiptChat is not null && _runtimeStates.TryGetValue(receiptChat.Id, out var receiptRuntime))
            SetInteractionReceiptStatus(receiptRuntime, wasCancelledByUser ? "Stopped" : "Failed", wasCancelledByUser ? null : overrideMessage ?? ex.Message);
        if (ex is OperationCanceledException && wasCancelledByUser)
            return; // Cancelled by StopGeneration — expected

        chat ??= CurrentChat;

        if (chat is not null)
            ClearPendingTurnTracking(chat.Id);

        // Classify from the raw backend failure. Retryable errors preserve the current session unless
        // history is known to be poisoned or the session is confirmed missing.
        var flattened = AgentSessionErrors.Message(ex);
        var service = chat is null ? _agentRuntimes.ForModel(SelectedModel).Service : _agentRuntimes.ForChat(chat).Service;
        var classification = service?.ClassifySendFailure(null, null, flattened, overrideMessage is not null)
            ?? new SendFailureClassification(SessionFailureDisposition.Fatal, IsImageError: false);
        var isTransientServerError = classification.IsTransientServerError;
        if (isTransientServerError && chat is not null)
            InvalidateLocalSessionCache(chat);

        var isImageError = classification.IsImageError;
        var message = overrideMessage ?? flattened;
        var display = isTransientServerError
            ? Loc.Status_TransientAuthRetry
            : isImageError
                ? Loc.Status_ImageRejectedReset
                : string.Format(Loc.Status_Error, message);

        if (chat is not null)
        {
            var runtime = GetOrCreateRuntimeState(chat.Id);
            ReconcileInProgressSubagentTools(chat, "Failed");
            MarkRuntimeTerminal(runtime, display);
            PublishTerminalChatLifecycleEventOnce(
                chat,
                ChatLifecycleEventTypes.Error,
                isTransientServerError ? Loc.Status_TransientAuthRetry : message);
            // Rebuild only when reusing the session cannot recover. Ordinary persistence, transport,
            // and lifecycle errors keep their native history and retry the same session.
            if (classification.RequiresSessionRebuild)
            {
                _pendingSessionInvalidations.Add(chat.Id);
                SetUnfinishedTurn(chat, UnfinishedChatTurn.None);
            }
            // Only the failed turn's own input can go back to the queue for Resume.
            var restored = RestoreUnsubmittedInput(chat, ChatQueue.PendingInput(chat));
            FailQueuedBusySends(chat.Id);
            // A failed follow-up can displace the original prompt; its failed badge won't survive a reload.
            // An update still waiting outside the transcript hasn't displaced anything.
            if (restored || classification.RetryOriginalMessage && chat.Messages.LastOrDefault()?.SteerDelivery == MessageSteerState.Failed)
                classification = classification with { Disposition = SessionFailureDisposition.Fatal };

            var errorMsg = new ChatMessage
            {
                Role = "error",
                Author = Loc.Author_Lumi,
                Content = display,
                FailureDisposition = classification.Disposition
            };
            chat.Messages.Add(errorMsg);

            // Only update view-level state if this chat is still displayed
            if (CurrentChat?.Id == chat.Id)
            {
                StatusText = display;
                IsBusy = false;
                IsStreaming = false;
                _transcriptBuilder.HideTypingIndicator();
                _transcriptBuilder.CloseCurrentToolGroup();
                _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
                var msgVm = new ChatMessageViewModel(errorMsg);
                Messages.Add(msgVm);
                UpdateStuckChatRetryAffordance(classification);
                ScrollToEndRequested?.Invoke();
            }

            // Persist the error card and disposition so retry behavior survives a restart. Fatal and
            // terminal-override errors simply remain visible. Mirrors the
            // SessionErrorEvent path (which already saves here) — without it the exception path silently
            // dropped the card (and its recovery affordance) on the next launch.
            QueueSaveChat(chat, saveIndex: false, releaseIfInactive: CurrentChat?.Id != chat.Id);
        }
        else
        {
            StatusText = display;
            IsBusy = false;
            IsStreaming = false;
            _transcriptBuilder.HideTypingIndicator();
            _transcriptBuilder.CloseCurrentToolGroup();
            _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
        }
    }

    [RelayCommand]
    private async Task StopGeneration()
    {
        var stoppedChatId = CurrentChat?.Id;
        var error = await TryStopGenerationAsync(resolvePendingSteersAsFailed: true);
        ApplyStopError(stoppedChatId, error);
    }

    internal void ApplyStopError(Guid? stoppedChatId, string? error)
    {
        if (error is not null && stoppedChatId is { } chatId && CurrentChat?.Id == chatId)
            StatusText = error;
    }

    public Task<string?> TryStopGenerationAsync(bool resolvePendingSteersAsFailed = true) =>
        CurrentChat is { } chat
            ? StopGenerationInternal(chat, resolvePendingSteersAsFailed)
            : Task.FromResult<string?>(Loc.Status_NoChatToStop);

    internal Task<string?> StopExternalChatAsync(Chat chat) =>
        StopGenerationInternal(chat, resolvePendingSteersAsFailed: true);

    /// <summary>Core stop/abort path shared by the Stop button and the inline "Send now" steer action.</summary>
    /// <param name="resolvePendingSteersAsFailed">
    /// When true, any still-pending SDK steers are marked "Not delivered" before the abort. "Send now"
    /// first reclaims its selected steer into Lumi's local queue, so it also uses this safe cleanup mode.
    /// </param>
    private Task<string?> StopGenerationInternal(
        Chat chat,
        bool resolvePendingSteersAsFailed,
        Guid? reservationToken = null)
    {
        if (CurrentChat?.Id == chat.Id && IsPreparingEditedResend
            && IsExternalSendReservedByAnother(chat.Id, reservationToken))
            return Task.FromResult<string?>(Loc.Get("Chat_PreparingEditedResend"));

        var runtime = GetOrCreateRuntimeState(chat.Id);
        if (runtime.PauseResumeOperation is { IsCompleted: false } pending)
            return StopAfterPauseTransitionAsync(chat, resolvePendingSteersAsFailed, pending);

        var preparingSend = runtime.IsBusy && _ctsSources.ContainsKey(chat.Id) && !HasSubmittedCopilotTurn(runtime);
        return StopGenerationWithIntentAsync(chat, resolvePendingSteersAsFailed, preservePause: false,
            resumeForAbort: !preparingSend);
    }

    private async Task<string?> StopAfterPauseTransitionAsync(
        Chat chat, bool resolvePendingSteersAsFailed, Task<string?> pending)
    {
        // Between detach and reattachment the original turn has already stopped and the continuation
        // hasn't been submitted. Don't reopen the session just to abort it, undoing the cancellation.
        var reattaching = GetOrCreateRuntimeState(chat.Id).IsContinuationTurn && !_sessionCache.ContainsKey(chat.Id);
        ReleaseChatCancellation(chat.Id, cancel: true);
        await pending;
        return await StopGenerationWithIntentAsync(chat, resolvePendingSteersAsFailed, preservePause: false,
            resumeForAbort: !reattaching);
    }

    private Task<string?> StopGenerationWithIntentAsync(
        Chat chat,
        bool resolvePendingSteersAsFailed,
        bool preservePause,
        bool resumeForAbort = true,
        bool mainTurnOnly = false)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        if (runtime.StopOperation is { IsCompleted: false } pending)
            return pending;

        runtime.StopMainTurnOnly = mainTurnOnly;
        var operation = runtime.StopOperation = StopGenerationCoreAsync(chat, resolvePendingSteersAsFailed, preservePause, resumeForAbort);
        _ = operation.ContinueWith(
            _ =>
            {
                if (_isDisposed)
                    return;

                Dispatcher.UIThread.Post(() =>
                {
                    // The store must reevaluate ownership after the stop guard, not only after SDK idle.
                    if (!_isDisposed)
                    {
                        OnPropertyChanged(nameof(IsSessionActive));
                        OnPropertyChanged(nameof(ShowContinuationStatus));
                        NotifyPermissionPropertiesChanged();
                    }
                });
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return operation;
    }

    private async Task<string?> StopGenerationCoreAsync(
        Chat chat,
        bool resolvePendingSteersAsFailed,
        bool preservePause,
        bool resumeForAbort)
    {
        var chatId = chat.Id;
        if (!preservePause && chat.IsPaused)
        {
            // A receipt that was still saving when Pause took effect must not start the cancelled task.
            CancelExternalSendReservation(chatId);
            if (ConfigurationFor(chat)?.PauseTarget is { } target && await target.CancelPausedAsync() is { } cancelError)
                return PauseError = cancelError;
        }

        if (await TryStopManualContextCompactionAsync(chat))
        {
            // Compaction's earlier drain may have been blocked by this stop operation.
            ScheduleQueuedBusySendDrain(chatId);
            return null;
        }
        var wasActiveTurn = IsChatRuntimeActive(chatId) || _ctsSources.ContainsKey(chatId);
        var runtime = GetOrCreateRuntimeState(chatId);
        // Idle events may clear the live shell map before the cancellation RPC acknowledges.
        var runningBackgroundShells = new Dictionary<string, DateTimeOffset>(
            runtime.RunningBackgroundShells, StringComparer.Ordinal);

        // Record intent before cancellation or AbortAsync can synchronously emit Abort/Idle events.
        // Those handlers read this flag to distinguish a user stop from a broken session.
        SetManualStopRequested(chatId, true);
        runtime.StoppedTurnIdle = false;
        runtime.PauseGate.CancelWaiters();

        // ask_question waits on a Lumi-owned TaskCompletionSource rather than the SDK turn token.
        // Cancel it synchronously before the queued-send drain is scheduled; otherwise the stopped
        // question remains in _pendingQuestions, HasPendingQuestion keeps the chat "active" forever,
        // and "Send now" plus every later message stays queued until the app restarts.
        var canceledQuestions = CancelPendingQuestions(chat);
        CancelPermissionRequests(chatId);

        // A plain Stop fails pending steers before any abort event can resolve them as delivered.
        // Send now reclaims its selected message into Lumi's queue before entering this path.
        if (resolvePendingSteersAsFailed)
            ResolvePendingSteersAsFailed(chatId);

        ReleaseChatCancellation(chatId, cancel: true);

        IReadOnlyList<Microsoft.Copilot.Rpc.TaskInfoShell> keptShells = [];
        try
        {
            if (runtime.StopMainTurnOnly)
            {
                // The main loop can be interrupted without aborting agents, stopping shells or
                // retiring their cards. As with assistant.idle, session.idle owns their lifetime.
                var interrupted = CachedSession(chatId) is { Capabilities.HasBackgroundTasks: true } active
                    && await active.InterruptMainTurnAsync();
                ClearPendingTurnTracking(chatId);
                if (interrupted || runtime.HasPendingBackgroundWork || runtime.ActiveSubagentExecutionDepth > 0
                    || runtime.RunningBackgroundShells.Count > 0)
                    MarkAssistantIdle(runtime);
                else
                    MarkRuntimeTerminal(runtime);
                if (CurrentChat?.Id == chatId)
                    ApplyDisplayedRuntimeState(runtime);
                PublishTerminalChatLifecycleEventOnce(chat, ChatLifecycleEventTypes.Aborted, Loc.Status_RunStopped);
                ScheduleQueuedBusySendDrain(chatId, afterExplicitStop: true);
                return null;
            }
            if (resumeForAbort || CachedSession(chatId) is not null)
                await AbortCachedTurnAsync(chat);
            MarkAssistantIdle(runtime);
            if (CachedSession(chatId) is { Capabilities.HasBackgroundTasks: true } session)
            {
                keptShells = await StopRemainingSessionTasksAsync(session, runtime, confirmStopped: preservePause);
                if (!preservePause && chat.IsPaused)
                {
                    await session.SetDrainPausedAsync(false);
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Chat] Abort failed for {chatId}: {ex}");
            var error = Loc.Get(nameof(Loc.Status_StopFailed), ex.Message);
            SetManualStopRequested(chatId, false);
            if (_agentRuntimes.ForChat(chat).Service?.GetSendRecovery(ex) == SendRecovery.Reconnect)
            {
                HandleSendError(ex, wasCancelledByUser: false, chat: chat);
                return error;
            }

            FailQueuedBusySends(chatId);
            runtime.StatusText = error;
            if (CurrentChat?.Id == chatId)
            {
                ApplyDisplayedRuntimeState(runtime);
                if (HasBackgroundActivity)
                    BackgroundActivityText = error;
            }
            return error;
        }

        // A command Copilot kept running isn't stopped: its card stays live and the session stays active.
        ExcludeKeptShellLaunches(chat, keptShells, runningBackgroundShells);
        var stoppedTools = MarkToolsStopped(chat, runningBackgroundShells);
        foreach (var stoppedShell in runningBackgroundShells.Keys)
            runtime.RunningBackgroundShells.Remove(stoppedShell);
        var settledStatus = preservePause ? Loc.Get("Chat_Paused") : Loc.Status_Stopped;
        MarkRuntimeSettled(runtime, settledStatus, keptShells.Select(shell => shell.Id).ToList());
        runtime.LocalTurn?.Finish(cancelled: true);
        var discardedInputs = !preservePause && chat.PendingInputId is not null;
        if (!preservePause)
        {
            chat.PendingInputId = null;
            // Cancel task explicitly discards a paused continuation; Stop on a running reply does not.
            if (chat.IsPaused)
            {
                SetUnfinishedTurn(chat, UnfinishedChatTurn.None);
                discardedInputs |= DiscardPausedInputs(chat);
            }
            runtime.IsComposerAutopilot = false;
            chat.PauseNeedsContinuation = false;
            chat.PauseContinuesAutopilot = false;
            SetChatPaused(chat, paused: false);
        }
        if (wasActiveTurn && !preservePause)
        {
            // An edit of the interrupted message finds its turn by the message's own ID (SettleStoppedTurnEditAsync).
            if (_sentTurns.TryGetValue(chatId, out var stoppedTurn))
                stoppedTurn.IsStopped = true;
            PublishTerminalChatLifecycleEventOnce(
                chat,
                ChatLifecycleEventTypes.Aborted,
                Loc.Status_RunStopped);
        }
        ClearPendingTurnTracking(chatId);

        // Both the assistant abort and explicit background cancellation have now completed.
        if (CurrentChat?.Id == chatId)
        {
            if (keptShells.Count == 0)
                CompleteAllBackgroundShellsAndStop();
            else
                // Lists the kept commands, with why they still run, and keeps their cards running.
                _ = RefreshBackgroundActivityAsync();
        }

        // Only update UI properties if this is still the displayed chat
        if (CurrentChat?.Id == chatId)
        {
            IsBusy = false;
            IsStreaming = false;
            StatusText = settledStatus;
            _transcriptBuilder.HideTypingIndicator();
            _transcriptBuilder.CloseCurrentToolGroup();
            _transcriptBuilder.CollapseCompletedBlocksInCurrentTurn();
        }

        // An index write deliberately preserves the old queue. Commit cancellations with the final pause state.
        if (discardedInputs)
            await SaveChatAsync(chat, saveIndex: false);
        else if (stoppedTools || canceledQuestions)
            QueueSaveChat(chat, saveIndex: false);

        // Post after cleanup. IsStopping also blocks an earlier idle-event drain until this operation
        // completes, so an idle arriving before the RPC response cannot race the replacement send.
        ScheduleQueuedBusySendDrain(chatId, afterExplicitStop: !preservePause);
        return null;
    }

    private async Task SaveCurrentChatAsync(bool saveIndex = true, bool touchIndex = false)
    {
        if (CurrentChat is null) return;
        if (touchIndex)
            CurrentChat.UpdatedAt = DateTimeOffset.Now;
        _dataStore.MarkChatChanged(CurrentChat);
        await SaveChatAsync(CurrentChat, saveIndex);
    }

    private void QueueSaveChat(Chat chat, bool saveIndex, bool releaseIfInactive = false, bool touchIndex = false)
    {
        // A change-only job's run moves the chat up the list only once it turns out to have news.
        if (touchIndex && !IsHoldingJobRunNews(chat))
            chat.UpdatedAt = DateTimeOffset.Now;
        _dataStore.MarkChatChanged(chat);
        _ = SaveChatAsync(chat, saveIndex, releaseIfInactive);
    }

    private void QueueSaveChatIndex(Chat chat)
    {
        if (!_dataStore.Data.Settings.AutoSaveChats)
            return;

        _dataStore.MarkChatChanged(chat);
        _ = SaveIndexAsync();
    }

    private static readonly string ModelDefaultChatTitle = new Chat().Title;

    internal bool TryPrepareFirstExternalMessageTitle(Chat chat, string firstUserMessage)
    {
        if (string.IsNullOrWhiteSpace(firstUserMessage)
            || _dataStore.CountUserMessages(chat) != 1
            || !IsDefaultChatTitle(chat.Title))
        {
            return false;
        }

        // Match the desktop's own first-send convention: give the chat a useful provisional title
        // immediately, then replace it with the generated title if title generation is enabled.
        var defaultTitle = chat.Title;
        ApplyChatTitle(chat, BuildProvisionalChatTitle(firstUserMessage), defaultTitle);
        QueueGeneratedChatTitle(chat, firstUserMessage);
        return true;
    }

    private static bool IsDefaultChatTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return true;

        var normalizedTitle = title.Trim();
        return string.Equals(normalizedTitle, ModelDefaultChatTitle, StringComparison.Ordinal)
               || string.Equals(normalizedTitle, Loc.Sidebar_NewChat, StringComparison.Ordinal)
               || string.Equals(normalizedTitle, Loc.Sidebar_NewSubChat, StringComparison.Ordinal);
    }

    private void QueueGeneratedChatTitle(Chat chat, string firstUserMessage)
    {
        if (!_dataStore.Data.Settings.AutoGenerateTitles || string.IsNullOrWhiteSpace(firstUserMessage)
            || _aiFeatures.IsBlocked(AiFeatureIds.ChatTitles))
            return;

        var provisionalTitle = chat.Title;
        _ = GenerateTitleForChatAsync(chat, firstUserMessage, provisionalTitle);
    }

    private async Task GenerateTitleForChatAsync(Chat chat, string firstUserMessage, string? expectedCurrentTitle)
    {
        // A Copilot reconnect during the first send can invalidate the title's session too.
        // An agent's helper has its own process and shouldn't charge the plan again on failure.
        var maxAttempts = AgentRuntimeRegistry.IsAgentModel(_aiFeatures.ModelFor(AiFeatureIds.ChatTitles)) ? 1 : 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var generatedTitle = await _aiFeatures.GenerateTitleAsync(firstUserMessage).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(generatedTitle))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_dataStore.Data.Settings.AutoGenerateTitles)
                            return;

                        if (!_dataStore.Data.Chats.Any(c => c.Id == chat.Id))
                            return;

                        ApplyChatTitle(chat, generatedTitle, expectedCurrentTitle);
                    });
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Lumi] Title generation attempt {attempt}/{maxAttempts} failed: {ex.Message}");
            }

            if (attempt < maxAttempts)
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt)).ConfigureAwait(false);
        }
    }

    private void ApplyChatTitle(Chat chat, string? title, string? expectedCurrentTitle = null)
    {
        var normalizedTitle = NormalizeChatTitle(title);
        if (normalizedTitle is null)
            return;

        if (expectedCurrentTitle is not null
            && !string.Equals(chat.Title, expectedCurrentTitle, StringComparison.Ordinal))
            return;

        if (string.Equals(chat.Title, normalizedTitle, StringComparison.Ordinal))
            return;

        chat.Title = normalizedTitle;
        _dataStore.MarkChatChanged(chat);
        if (_dataStore.HasStoredMessages(chat.Id) && _dataStore.Data.Settings.AutoSaveChats)
            _ = SaveIndexAsync();
        ChatTitleChanged?.Invoke(chat.Id, chat.Title);
    }

    private static string BuildProvisionalChatTitle(string prompt)
    {
        if (prompt.Length <= 40)
            return prompt;

        var end = 40;
        // Avoid splitting a surrogate pair when truncating (would leave a lone surrogate).
        if (char.IsHighSurrogate(prompt[end - 1]))
            end--;
        return prompt[..end].Trim() + "…";
    }

    private static string? NormalizeChatTitle(string? title)
    {
        var normalized = title?.Trim().Trim('"', '\'', '.', '!');
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    /// <summary>
    /// What a session starts with from the daily context curator: its scope's brief (the project's, or the one across
    /// projects) and, in a project, the other chats active since that brief was written (at most a day back).
    /// </summary>
    private (ContextBrief? Brief, List<Chat> ActiveChats) ResolveChatStartContext(Chat chat, Project? project)
    {
        if (!_dataStore.Data.Settings.EnableDailyBriefs)
            return (null, []);

        var brief = _dataStore.Data.Briefs.ToArray().FirstOrDefault(item => item.ProjectId == project?.Id);
        if (project is null)
            return (brief, []);

        var dayAgo = DateTimeOffset.Now.AddDays(-1);
        var since = brief?.CuratedThrough is { } curated && curated > dayAgo ? curated : dayAgo;
        var activeChats = _dataStore.Data.Chats.ToArray()
            .Where(other => other.ProjectId == project.Id
                            && other.Id != chat.Id
                            && ChatStrategies.IsPersonal(_dataStore, other)
                            && other.UpdatedAt > since
                            && (other.MessageCount > 0 || other.Messages.Count > 0))
            .ToList();
        return (brief, activeChats);
    }

    private void QueueAutonomousMemoryCheckpoint(Chat chat)
    {
        if (chat.LocalApiKeyId is not null || !_dataStore.Data.Settings.EnableMemoryAutoSave
            || chat.Messages.FindLast(static message => message.Role == "user") is { ReplyToSender: true } or { Activity: not null })
            return;

        var checkpoint = CreateMemoryCheckpoint(chat);
        if (checkpoint is null)
            return;

        _ = ProcessMemoryCheckpointAsync(chat, checkpoint);
    }

    // The checkpoint's recent conversation reaches back past the newest exchange, into history that
    // is only in storage.
    private async Task ProcessMemoryCheckpointAsync(Chat chat, MemoryAgentCheckpoint checkpoint)
    {
        if (_aiFeatures.IsBlocked(AiFeatureIds.Memories))
            return;
        const int recentMessages = 8;
        if (checkpoint.RecentConversation.Count < recentMessages && _dataStore.GetTranscriptWindow(chat).HasHistory)
        {
            try
            {
                var recent = await _dataStore.ReadRecentChatMessagesAsync(chat, recentMessages * 3, conversationOnly: true);
                var conversation = recent
                    .Where(m => IsMemoryConversation(chat, m))
                    .TakeLast(recentMessages)
                    .Select(static m => new MemoryAgentConversationItem { Role = m.Role, Content = m.Content })
                    .ToList();
                if (conversation.Count > checkpoint.RecentConversation.Count)
                {
                    checkpoint.RecentConversation.Clear();
                    checkpoint.RecentConversation.AddRange(conversation);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.TraceWarning("[Memory] Could not read the chat's earlier messages: {0}", ex.Message);
            }
        }

        await _memoryAgentService.ProcessCheckpointAsync(checkpoint);
    }

    internal void QueueChatCompletionFollowUps(Chat chat)
    {
        QueueAutonomousMemoryCheckpoint(chat);
        // Phones hold a finished reply for its suggestions; tell them when none are coming.
        if (!QueueSuggestionGenerationForLatestAssistant(chat))
            _chatEvents.PublishSuggestions(chat.Id, []);
    }

    private void PublishReplySuggestionsStatus(Chat chat)
    {
        var latestAssistant = GetLatestSuggestionEligibleAssistantMessage(chat);
        if (latestAssistant is not null && chat.FollowUpSuggestionAssistantMessageId == latestAssistant.Id)
        {
            _chatEvents.PublishSuggestions(chat.Id, chat.FollowUpSuggestions);
            return;
        }

        if (_suggestionGenerationInFlightChats.Contains(chat.Id))
            return;

        if (!QueueSuggestionGenerationForLatestAssistant(chat))
            _chatEvents.PublishSuggestions(chat.Id, []);
    }

    private MemoryAgentCheckpoint? CreateMemoryCheckpoint(Chat chat)
    {
        var assistantIndex = -1;
        for (var i = chat.Messages.Count - 1; i >= 0; i--)
        {
            var message = chat.Messages[i];
            if (message.Role == "assistant" && !string.IsNullOrWhiteSpace(message.Content))
            {
                assistantIndex = i;
                break;
            }
        }

        if (assistantIndex <= 0)
            return null;

        var userIndex = -1;
        for (var i = assistantIndex - 1; i >= 0; i--)
        {
            var message = chat.Messages[i];
            if (message.Role == "user" && MessageCommentFormatter.HasWords(message))
            {
                // My Lumi's turns also hear what the user never wrote (its cues, a job's wake, another chat's message,
                // a note that they edited an earlier one): the turn's input is the last thing they wrote in it.
                if (chat.IsCompanion && Services.MyLumi.CompanionText.ShownText(message) is null)
                    continue;
                userIndex = i;
                break;
            }

            // Lumi's reply to an earlier turn: this one had no words of the user's.
            if (chat.IsCompanion && message.Role == "assistant" && message.IsProgress != true
                && !string.IsNullOrWhiteSpace(message.Content))
                break;
        }

        if (userIndex < 0 || Remote.Protocol.RemoteChatSender.IsFromComputer(chat.Messages[userIndex].Author))
            return null;

        var userMessage = chat.Messages[userIndex];
        var assistantMessage = chat.Messages[assistantIndex];
        var recentConversation = chat.Messages
            .Where(m => IsMemoryConversation(chat, m))
            .TakeLast(8)
            .Select(m => new MemoryAgentConversationItem
            {
                Role = m.Role,
                Content = MessageCommentFormatter.TextWithComments(m)
            })
            .ToList();

        var project = chat.ProjectId.HasValue
            ? _dataStore.Data.Projects.FirstOrDefault(p => p.Id == chat.ProjectId.Value)
            : null;

        var memories = _dataStore.Data.Memories
            .Where(m => string.Equals(m.Status, MemoryStatuses.Active, StringComparison.OrdinalIgnoreCase))
            .Where(m =>
            {
                var scope = MemoryAgentService.NormalizeScope(m.Scope, m.ProjectId);
                return scope == MemoryScopes.Global || (chat.ProjectId.HasValue && m.ProjectId == chat.ProjectId.Value);
            })
            .Where(m => MemoryAgentService.EvaluateMemoryCandidate(
                m.Key,
                m.Content,
                m.Category,
                m.Scope).ShouldSave)
            .Select(m => new MemoryAgentSnapshot
            {
                Key = m.Key,
                Content = m.Content,
                Category = m.Category,
                Scope = m.Scope,
                ProjectId = m.ProjectId
            })
            .ToList();

        return new MemoryAgentCheckpoint
        {
            ChatId = chat.Id,
            InteractionSignature = $"{userMessage.Id:N}:{assistantMessage.Id:N}",
            UserMessage = MessageCommentFormatter.TextWithComments(userMessage),
            // My Lumi's turn can end in a reaction alone, its silence only marking the turn's end.
            AssistantMessage = chat.IsCompanion ? LatestAnswerText(chat) ?? "(no reply)" : assistantMessage.Content,
            UserName = _dataStore.Data.Settings.UserName,
            ProjectId = project?.Id,
            ProjectName = project?.Name,
            ExistingMemories = memories,
            RecentConversation = recentConversation
        };
    }

    // A chat with automated turns can also contain cues, another chat's words and silent results.
    private bool IsMemoryConversation(Chat chat, ChatMessage message)
        => message.Role is "user" or "assistant"
           && !Remote.Protocol.RemoteChatSender.IsFromComputer(message.Author)
           && MessageCommentFormatter.HasWords(message)
           && (!chat.IsCompanion && ChatStrategies.Usage(_dataStore, chat)?.VisibleHistoryOnly != true
               || Services.MyLumi.CompanionText.ShownText(message) is not null);

    internal bool IsWritingSuggestions(Guid chatId) => _suggestionGenerationInFlightChats.Contains(chatId);

    /// <summary>Starts writing suggestions for the chat's latest reply. True while they are being written.</summary>
    private bool QueueSuggestionGenerationForLatestAssistant(Chat chat)
    {
        // My Lumi is talked to like a person: no reply chips under its messages.
        if (!_dataStore.Data.Settings.SuggestFollowUps || chat.IsCompanion)
            return false;
        if (_suggestionGenerationInFlightChats.Contains(chat.Id))
            return true;

        var lastAssistant = GetLatestSuggestionEligibleAssistantMessage(chat);
        if (lastAssistant is null)
            return false;

        var lastSuggestedId = chat.FollowUpSuggestionAssistantMessageId;
        if ((!lastSuggestedId.HasValue
                && _lastSuggestedAssistantMessageByChat.TryGetValue(chat.Id, out var trackedSuggestedId)
                && trackedSuggestedId == lastAssistant.Id)
            || lastSuggestedId == lastAssistant.Id)
        {
            return false;
        }

        var context = CreateSuggestionGenerationContext(chat, lastAssistant.Id);
        if (context is null)
            return false;

        _suggestionGenerationInFlightChats.Add(chat.Id);
        _ = GenerateSuggestionsAsync(chat, lastAssistant.Id, context);
        return true;
    }

    private async Task GenerateSuggestionsAsync(
        Chat chat,
        Guid assistantMessageId,
        SuggestionGenerationContext context)
    {
        var suggestionsApplied = false;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (CanUpdateDisplayedSuggestions(chat))
                    IsSuggestionsGenerating = true;
            });

            var request = new FollowUpSuggestionContext
            {
                AssistantMessage = context.AssistantMessage,
                UserMessage = context.LatestUserMessage,
                ProjectName = context.ProjectName,
                EarlierTurns = await ReadEarlierSuggestionTurnsAsync(chat, context.LatestUserMessageId),
                UsualReplies = await RankUsualRepliesAsync(chat, context)
            };
            var suggestions = await (FollowUpSuggestionGenerator?.Invoke(request)
                ?? _aiFeatures.GenerateSuggestionsAsync(request));

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // If another assistant message arrived, don't overwrite with stale suggestions.
                var latestAssistantId = GetLatestSuggestionEligibleAssistantMessageId(chat);
                if (chat.Messages.Count > 0 && latestAssistantId != assistantMessageId)
                    return;

                var normalizedSuggestions = NormalizeFollowUpSuggestions(suggestions);
                StoreGeneratedSuggestions(chat, assistantMessageId, normalizedSuggestions);
                TryApplyDisplayedSuggestions(chat, normalizedSuggestions);
                _chatEvents.PublishSuggestions(chat.Id, normalizedSuggestions);

                suggestionsApplied = true;
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Lumi] Suggestion generation failed: {ex.Message}");
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (CanUpdateDisplayedSuggestions(chat))
                    IsSuggestionsGenerating = false;

                _suggestionGenerationInFlightChats.Remove(chat.Id);
                if (suggestionsApplied)
                    _lastSuggestedAssistantMessageByChat[chat.Id] = assistantMessageId;
                else
                    _chatEvents.PublishSuggestions(chat.Id, []);
            });
        }
    }

    private SuggestionGenerationContext? CreateSuggestionGenerationContext(
        Chat chat,
        Guid assistantMessageId)
    {
        // Resolve the specific assistant message that completed on idle.
        var assistantIndex = chat.Messages.FindIndex(m => m.Id == assistantMessageId);
        if (assistantIndex < 0)
            return null;

        var assistantMessage = chat.Messages[assistantIndex];
        if (assistantMessage.Role != "assistant" || string.IsNullOrWhiteSpace(assistantMessage.Content))
            return null;

        // Use the user message that led to this assistant reply for tighter context.
        var lastUser = chat.Messages
            .Take(assistantIndex)
            .LastOrDefault(m => m.Role == "user" && MessageCommentFormatter.HasWords(m));

        var loadedMessageSnapshots = _dataStore.Data.Chats
            .Where(static item => item.Messages.Count > 0)
            .ToDictionary(
                static item => item.Id,
                static item => (IReadOnlyList<ChatMessage>)item.Messages.ToList());
        var chatProjects = new Dictionary<Guid, Guid?>();
        foreach (var item in _dataStore.Data.Chats)
            chatProjects.TryAdd(item.Id, item.ProjectId);
        var projectName = chat.ProjectId is { } projectId
            ? _dataStore.Data.Projects.FirstOrDefault(project => project.Id == projectId)?.Name
            : null;

        return new SuggestionGenerationContext(
            assistantMessage.Content,
            lastUser is null ? null : MessageCommentFormatter.TextWithComments(lastUser),
            lastUser?.Id,
            chat.ProjectId,
            projectName,
            chatProjects,
            loadedMessageSnapshots);
    }

    /// <summary>The exchanges before the one the suggestions follow, oldest first: each request and its last reply.</summary>
    private async Task<IReadOnlyList<FollowUpTurn>> ReadEarlierSuggestionTurnsAsync(Chat chat, Guid? latestUserMessageId)
    {
        try
        {
            var recent = await _dataStore.ReadRecentChatMessagesAsync(chat, SuggestionEarlierMessagesScanned, conversationOnly: true);
            var turns = new List<FollowUpTurn>();
            string? user = null;
            string? reply = null;
            foreach (var message in recent)
            {
                if (message.Role == "user" && MessageCommentFormatter.HasWords(message))
                {
                    if (message.Id == latestUserMessageId)
                        break;
                    if (user is not null)
                        turns.Add(new FollowUpTurn(user, reply ?? ""));
                    user = MessageCommentFormatter.TextWithComments(message);
                    reply = null;
                }
                else if (user is not null && message.Role == "assistant" && !string.IsNullOrWhiteSpace(message.Content))
                {
                    reply = message.Content;
                }
            }

            if (user is not null)
                turns.Add(new FollowUpTurn(user, reply ?? ""));
            return turns.TakeLast(FollowUpSuggestions.EarlierTurnsShown).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning("[Chat] Could not read earlier messages for suggestions: {0}", ex.Message);
            return [];
        }
    }

    /// <summary>What the user usually sends at moments like this, ranked for this chat and its project (none
    /// outside projects, see <see cref="SuggestionHistoryRanker"/>).</summary>
    private async Task<IReadOnlyList<SuggestionHistoryRanker.UsualReply>> RankUsualRepliesAsync(
        Chat chat,
        SuggestionGenerationContext context)
    {
        if (context.ProjectId is null)
            return [];

        var history = await _dataStore.GetSuggestionHistoryAsync(context.LoadedMessageSnapshots);
        return SuggestionHistoryRanker.RankUsualReplies(
            history.Where(item => item.MessageId != context.LatestUserMessageId),
            new SuggestionHistoryRanker.Scope(
                chat.Id,
                context.ProjectId,
                chatId => context.ChatProjects.GetValueOrDefault(chatId),
                DateTimeOffset.Now),
            FollowUpSuggestions.UsualRepliesShown);
    }

    private sealed record SuggestionGenerationContext(
        string AssistantMessage,
        string? LatestUserMessage,
        Guid? LatestUserMessageId,
        Guid? ProjectId,
        string? ProjectName,
        IReadOnlyDictionary<Guid, Guid?> ChatProjects,
        IReadOnlyDictionary<Guid, IReadOnlyList<ChatMessage>> LoadedMessageSnapshots);

    private static ChatMessage? GetLatestSuggestionEligibleAssistantMessage(Chat chat)
    {
        var assistantIndex = chat.Messages.FindLastIndex(static m =>
            m.Role == "assistant" && !string.IsNullOrWhiteSpace(m.Content));
        if (assistantIndex < 0)
            return null;

        var userIndex = chat.Messages.FindLastIndex(static m =>
            m.Role == "user" && MessageCommentFormatter.HasWords(m));
        return userIndex > assistantIndex ? null : chat.Messages[assistantIndex];
    }

    internal static Guid? GetLatestSuggestionEligibleAssistantMessageId(Chat chat)
        => GetLatestSuggestionEligibleAssistantMessage(chat)?.Id;

    private static List<string> NormalizeFollowUpSuggestions(IEnumerable<string>? suggestions)
        => suggestions?
            .Where(static suggestion => !string.IsNullOrWhiteSpace(suggestion))
            .Select(static suggestion => suggestion.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToList() ?? [];

    private void ApplyDisplayedSuggestions(IReadOnlyList<string> suggestions)
    {
        SuggestionA = suggestions.ElementAtOrDefault(0) ?? "";
        SuggestionB = suggestions.ElementAtOrDefault(1) ?? "";
        SuggestionC = suggestions.ElementAtOrDefault(2) ?? "";
    }

    private bool CanUpdateDisplayedSuggestions(Chat chat)
        => CurrentChat?.Id == chat.Id && _suggestionDisplayChatId == chat.Id;

    private void TryApplyDisplayedSuggestions(Chat chat, IReadOnlyList<string> suggestions)
    {
        if (CanUpdateDisplayedSuggestions(chat) && _dataStore.Data.Settings.SuggestFollowUps)
            ApplyDisplayedSuggestions(suggestions);
    }

    /// <summary>Shows or hides follow-up suggestions after Settings → Chat → Suggest follow-ups changes.</summary>
    internal void ApplySuggestFollowUpsSetting()
    {
        if (CurrentChat is { } chat)
            RestoreSuggestionsForChat(chat);
        else
            ClearSuggestions();
    }

    private void RestoreSuggestionsForChat(Chat chat)
    {
        _suggestionDisplayChatId = chat.Id;
        ApplyDisplayedSuggestions([]);

        if (!_dataStore.Data.Settings.SuggestFollowUps || chat.IsCompanion)
        {
            IsSuggestionsGenerating = false;
            return;
        }

        if (_suggestionGenerationInFlightChats.Contains(chat.Id))
        {
            IsSuggestionsGenerating = true;
            return;
        }

        IsSuggestionsGenerating = false;
        if (chat.FollowUpSuggestionAssistantMessageId is null
            || chat.FollowUpSuggestionAssistantMessageId != GetLatestSuggestionEligibleAssistantMessageId(chat))
        {
            return;
        }

        ApplyDisplayedSuggestions(chat.FollowUpSuggestions);
    }

    private void StoreGeneratedSuggestions(Chat chat, Guid assistantMessageId, IReadOnlyList<string> suggestions)
    {
        chat.FollowUpSuggestions = [..suggestions];
        chat.FollowUpSuggestionAssistantMessageId = assistantMessageId;
        _lastSuggestedAssistantMessageByChat[chat.Id] = assistantMessageId;
        QueueSaveChatIndex(chat);
    }

    private void ClearPersistedSuggestions(Chat chat)
    {
        if (chat.FollowUpSuggestions.Count == 0 && chat.FollowUpSuggestionAssistantMessageId is null)
            return;

        chat.FollowUpSuggestions = [];
        chat.FollowUpSuggestionAssistantMessageId = null;
        _lastSuggestedAssistantMessageByChat.Remove(chat.Id);
    }

    private void ClearSuggestions()
    {
        ApplyDisplayedSuggestions([]);
        IsSuggestionsGenerating = false;
    }

    private async Task SaveChatAsync(
        Chat chat, bool saveIndex, bool releaseIfInactive = false, CancellationToken cancellationToken = default,
        Task? beforeRelease = null)
    {
        var persisted = false;
        var persistedMessageCount = -1;
        try
        {
            if (_dataStore.Data.Settings.AutoSaveChats)
            {
                persistedMessageCount = chat.Messages.Count;
                await _dataStore.SaveChatAsync(chat, cancellationToken);
                if (saveIndex)
                    await _dataStore.SaveAsync(cancellationToken);
                // The per-chat messages file now reflects chat.Messages, so it is safe to unload
                // them for an inactive chat and lazily reload on next open.
                persisted = true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Avoid surfacing persistence races/IO failures as hard UI errors.
        }

        if (releaseIfInactive)
        {
            if (beforeRelease is not null)
                await beforeRelease;

            if (_isDisposed)
                return;

            if (Dispatcher.UIThread.CheckAccess())
                ReleaseInactiveChatState(chat, unloadMessages: persisted, expectedMessageCount: persistedMessageCount);
            else
                Dispatcher.UIThread.Post(() => ReleaseInactiveChatState(chat, unloadMessages: persisted, expectedMessageCount: persistedMessageCount));
        }
    }

    private async Task SaveIndexAsync()
    {
        try
        {
            await _dataStore.SaveAsync();
        }
        catch
        {
            // Best-effort persistence for UX responsiveness.
        }
    }

    /// <summary>
    /// Picks the best model from a list of model IDs using name/version heuristics.
    /// Debug builds prefer the newest available GPT Luna.
    /// </summary>
    public static string? PickBestModel(IReadOnlyList<string> models)
    {
        if (models.Count == 0) return null;

        return models
#if DEBUG
            .OrderByDescending(CopilotService.GetLunaVersion)
            .ThenByDescending(ScoreModel)
#else
            .OrderByDescending(ScoreModel)
#endif
            .ThenByDescending(m => m) // alphabetical tiebreaker (higher version strings win)
            .First();
    }

    private static int ScoreModel(string id)
    {
        var m = id.ToLowerInvariant();
        int score = 0;

        // ── Tier scoring (primary) ──
        if (m.Contains("opus"))        score += 5000;
        else if (m.Contains("sonnet")) score += 4000;
        else if (m.Contains("pro"))    score += 3000;
        else if (m.Contains("haiku"))  score += 1000;
        else                           score += 2000; // gpt-N, etc.

        // ── Version extraction: find the first N.N or N pattern ──
        var versionMatch = VersionRegex().Match(m);
        if (versionMatch.Success)
        {
            var major = int.Parse(versionMatch.Groups[1].Value);
            var minor = versionMatch.Groups[2].Success ? int.Parse(versionMatch.Groups[2].Value) : 0;
            score += major * 100 + minor * 10;
        }

        // ── Penalties for specialized/diminished variants ──
        if (m.Contains("mini"))    score -= 800;
        if (m.Contains("fast"))    score -= 400;
        if (m.Contains("codex"))   score -= 300;
        if (m.Contains("preview")) score -= 200;

        return score;
    }

    [GeneratedRegex(@"(\d+)(?:\.(\d+))?")]
    private static partial Regex VersionRegex();

    /// <summary>
    /// Formats a model ID into a display name (<see cref="ModelNames.FromId"/>).
    /// For BYOK tokens (e.g. "byok:abc123") the display is resolved from the
    /// display-name cache maintained by <see cref="MainViewModel"/>.
    /// </summary>
    internal static string? FormatModelDisplay(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        if (AgentRuntimeRegistry.IsAgentModel(modelId))
            return AgentRuntimeRegistry.NameOf(modelId) ?? ModelNames.FromId(AgentRuntimeRegistry.ModelId(modelId) ?? AgentRuntimeRegistry.RuntimeId(modelId)!);

        if (CopilotModelCatalog.FormatAutoTierName(modelId) is { } autoTierName)
            return autoTierName;

        // Provider labels live in the picker groups, not in the model name.
        // Missing entries retain the explicit stale-BYOK fallback.
        if (ByokConfigHelper.IsByokModel(modelId))
        {
            if (MainViewModel.ByokDisplayCache.TryGetValue(modelId, out var cached))
                return cached;
            if (ByokConfigHelper.TryParseModelToken(modelId, out var id))
                return string.Format(Loc.Byok_ModelDisplay_Fallback, id);
            return modelId;
        }

        return ModelNames.FromId(CopilotAccountSelection.ModelOf(modelId)!);
    }

    /// <summary>
    /// Removes the user message and its response, then resends.
    /// The message content may have been edited before calling this.
    /// </summary>
    public async Task ResendFromMessageAsync(ChatMessage userMessage, bool wasEdited)
        => await ResendFromMessageAsync(userMessage, wasEdited, attachmentsOverride: null);

    private async Task ResendFromMessageAsync(
        ChatMessage userMessage,
        bool wasEdited,
        List<Attachment>? attachmentsOverride,
        bool requiresSessionReconfiguration = false,
        string? remoteDeviceId = null,
        string? remoteRequestId = null,
        Action? onAccepted = null,
        CancellationToken cancellationToken = default,
        RewindFilesPreview? restoreFiles = null)
    {
        if (CurrentChat is null) return;
        var targetChat = CurrentChat;
        cancellationToken.ThrowIfCancellationRequested();
        if (IsPaused)
        {
            StatusText = Loc.Get("Chat_Paused");
            return;
        }

        // ── Non-BYOK block ──
        // Enforce before doing any transcript/session work, independent of session caching.
        var resendModel = ResolveSelectedModelForChat(CurrentChat);
        if (RuntimeBlockReason(targetChat, userMessage.Model ?? resendModel, userMessage.RunOptions) is { } block)
        {
            StatusText = block;
            OnPropertyChanged(nameof(AgentNotice));
            if (wasEdited && onAccepted is null)
                ReturnEditToComposer(userMessage);
            return;
        }
        if (IsModelBlockedByByokOnlyFlag(resendModel))
        {
            StatusText = Loc.Byok_Error_ByokOnly;
            AppendSendBlockedMessage(CurrentChat, Loc.Byok_Error_ByokOnly);
            if (wasEdited && onAccepted is null)
                ReturnEditToComposer(userMessage);
            return;
        }
        if (BlockComposerResearchForModel(CurrentChat, userMessage.RunOptions, resendModel))
        {
            if (wasEdited && onAccepted is null)
                ReturnEditToComposer(userMessage);
            return;
        }

        // An edit owns preparation from before the interruption until the replacement turn takes over.
        using var editReservation = wasEdited ? TryReserveExternalSend(targetChat.Id, isEditedResend: true) : null;
        if (wasEdited)
        {
            if (editReservation is null)
            {
                RejectCompetingSend();
                return;
            }
            OnPropertyChanged(nameof(IsPreparingEditedResend));
        }

        // Regenerate/edit shares the same completed interruption as Stop and Send now. An edit can replace the session, but
        // regenerating leaves commands that run on their own alone, as any send does.
        if (wasEdited ? IsChatRuntimeActive(targetChat.Id) : HasWorkSendsWaitFor(targetChat.Id))
        {
            var stopError = await StopGenerationInternal(
                targetChat,
                resolvePendingSteersAsFailed: true,
                reservationToken: editReservation?.Token);
            if (stopError is not null)
            {
                ApplyStopError(targetChat.Id, stopError);
                return;
            }
        }

        if (CurrentChat?.Id != targetChat.Id)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        var idx = CurrentChat.Messages.FindIndex(message => message.Id == userMessage.Id);
        // A message older than the live tail can be edited or sent again too; its stored history is cut.
        var editsStoredHistory = idx < 0 && IsStoredHistoryMessage(CurrentChat, userMessage);
        if (idx < 0 && !editsStoredHistory)
        {
            if (onAccepted is not null)
                StatusText = Loc.Get("Remote_MessageNotFound");
            return;
        }

        // A regeneration holds its chat too until its turn starts, so other sends wait and leaving the chat doesn't
        // release it meanwhile. One that cuts stored history, or that came from elsewhere, must hold it; one from the
        // live tail still goes ahead without it when the chat has queued work, as it always has.
        var needsHistoryReservation = !wasEdited && (editsStoredHistory || onAccepted is not null);
        using var regenerationReservation = !wasEdited ? TryReserveExternalSend(targetChat.Id) : null;
        var resendReservation = editReservation ?? regenerationReservation;
        var competingSend = wasEdited
            ? HasPendingAssistantWork(targetChat.Id)
            : regenerationReservation is null && (needsHistoryReservation || IsExternalSendReserved(targetChat.Id));
        if (competingSend)
        {
            editReservation?.Dispose();
            if (wasEdited)
                ScheduleQueuedBusySendDrain(targetChat.Id);
            RejectCompetingSend();
            return;
        }
        // Regenerate and Edit come from the person in the chat, even after a job's turn.
        MarkTurnAttended(CurrentChat.Id);

        // An edit of the message Stop interrupted settles that turn in the session before the chat changes:
        // rewound by the message's own ID, or confirmed never recorded. When the session can confirm neither,
        // or another chat is shown by the time it settles, nothing is sent and the edit stays the person's.
        var stoppedTurn = wasEdited
            ? await SettleStoppedTurnEditAsync(targetChat, userMessage, resendModel, restoreFiles, cancellationToken)
            : null;
        if (stoppedTurn is { } unsent
            && (unsent.Outcome == StoppedTurnRewind.Unconfirmed || CurrentChat?.Id != targetChat.Id))
        {
            // Another chat came on screen while the session went back past the stopped message: the chat goes back
            // with it, so it still shows what its session holds.
            if (unsent.Outcome == StoppedTurnRewind.Rewound)
                await CutChatFromAsync(targetChat, userMessage);
            editReservation?.Dispose();
            ScheduleQueuedBusySendDrain(targetChat.Id);
            if (unsent.Outcome == StoppedTurnRewind.Unconfirmed && CurrentChat?.Id == targetChat.Id)
                StatusText = Loc.Get("Chat_EditHistoryUnconfirmed");
            if (onAccepted is null)
                KeepUnsentEdit(targetChat, userMessage);
            return;
        }
        if (stoppedTurn is not null)
        {
            // While the session settled, the live tail may have rolled into storage.
            idx = CurrentChat.Messages.FindIndex(message => message.Id == userMessage.Id);
            editsStoredHistory = idx < 0 && IsStoredHistoryMessage(CurrentChat, userMessage);
            if (idx < 0 && !editsStoredHistory)
                return;
        }

        var prompt = userMessage.Content;
        var attachments = attachmentsOverride ?? BuildUserMessageAttachments(userMessage.Attachments);
        var selectedReasoningEffort = userMessage.ReasoningEffort ?? GetPersistedReasoningEffortPreference();
        var selectedContextWindowTier =
            userMessage.ContextWindowTier ?? GetSelectedContextWindowTier();

        // Whether the edited turn's agent/MCP/skills diverge from what the live session was built with.
        // The caller (SendEditedMessage) computes this against the pre-edit composer snapshot, because
        // by now the edited selection has already been copied onto both the chat and the message, so a
        // local chat-vs-message comparison would always match. When they diverge, the rewound session
        // must be resumed with updated configuration before the replacement turn is sent.
        var editRequiresSessionReconfiguration = wasEdited && requiresSessionReconfiguration;

        ApplyMessageSelectionsToChat(CurrentChat, userMessage, selectedReasoningEffort);

        // Remove the user message and everything after it
        ChatMessage? lastStoredBeforeCut = null;
        if (editsStoredHistory)
        {
            var editedChat = CurrentChat;
            var cutSeq = userMessage.StorageSeq;
            try
            {
                // The cut first: it takes effect before anything yields (see TruncateChatHistoryAsync).
                await _dataStore.TruncateChatHistoryAsync(editedChat, userMessage);
                lastStoredBeforeCut = await _dataStore.ReadLastStoredMessageBeforeAsync(editedChat, cutSeq);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.TraceWarning("[Chat] Could not cut the chat's history to send a message again: {0}", ex.Message);
                resendReservation?.Dispose();
                if (CurrentChat?.Id == editedChat.Id)
                {
                    if (onAccepted is null)
                        RestoreUnsentHistoryEdit(userMessage, wasEdited);
                    else
                        StatusText = Loc.Get("Chat_ResendSaveFailed");
                }
                return;
            }

            if (CurrentChat?.Id != editedChat.Id)
                return;
            _history.TruncateFrom(cutSeq);
            // A run's page may have read steps the cut removed.
            _storedRunMessages = null;
            StartWorkspaceHistoryLoad(editedChat);
        }
        else
        {
            while (CurrentChat.Messages.Count > idx)
                CurrentChat.Messages.RemoveAt(CurrentChat.Messages.Count - 1);
        }

        // Preserve the retained transcript (before the edited user turn) so we can
        // rebuild context safely if we need to recreate the backend session. Stored history
        // before the live tail is read only if a replacement session needs it replayed.
        var retainedContext = CurrentChat.Messages.ToList();
        // The user turns kept before the edited one, stored or in the tail: the rewind truncates the
        // session at the next one. Counted now, before the edit is added back as a new message.
        var retainedUserCount = _dataStore.CountUserMessages(CurrentChat);
        // When the cut emptied the tail, the stored message right before it decides whether a
        // failed session must be rebuilt, as the tail's last message does otherwise.
        var recoveryContext = retainedContext.Count == 0 && lastStoredBeforeCut is not null
            ? [lastStoredBeforeCut]
            : retainedContext;

        // Rebuild the UI without the removed messages
        _transcriptBuilder.IsRebuildingTranscript = true;
        Messages.Clear();
        foreach (var msg in CurrentChat.Messages.Where(m =>
            m.Role != "reasoning"
            && !(m.Role == "assistant" && string.IsNullOrWhiteSpace(m.Content))))
            Messages.Add(new ChatMessageViewModel(msg));
        _transcriptBuilder.IsRebuildingTranscript = false;

        RebuildTranscript();

        _transcriptBuilder.ShownFileChips.Clear();

        // For edits: rewind the live session's server-side history to just before the
        // edited turn via the SDK History.Truncate API (see TryRewindEditedHistoryAsync),
        // then resend the edit as a normal turn. Only when that rewind is unavailable do
        // we fall back to recreating the backend session and replaying the retained
        // transcript as text to avoid leaking the pre-edit prompt.
        // For regenerates (same content): reuse the existing session as-is.

        // Re-add the user message as a fresh entry
        ClearPersistedSuggestions(CurrentChat);
        // A remote edit already carries its author. A local edit replaces the handoff with the reader's words.
        var editedHandoff = wasEdited && onAccepted is null && Remote.Protocol.RemoteChatSender.TitleOf(userMessage.Author) is not null;
        var newUserMsg = new ChatMessage
        {
            Role = "user",
            Content = prompt,
            Author = editedHandoff ? _dataStore.Data.Settings.UserName ?? Loc.Author_You : userMessage.Author,
            SenderChatId = editedHandoff ? null : userMessage.SenderChatId,
            ReplyToSender = !editedHandoff && userMessage.SenderChatId is not null && userMessage.ReplyToSender,
            Activity = !wasEdited && userMessage.Activity is { } activity
                ? activity with { Outcome = JobRunOutcomes.Pending, CheckedAt = null } : null,
            RemoteRequestId = remoteRequestId,
            Model = userMessage.Model,
            ReasoningEffort = userMessage.ReasoningEffort,
            ContextWindowTier = userMessage.ContextWindowTier,
            AgentId = userMessage.AgentId,
            SdkAgentName = userMessage.SdkAgentName,
            HasAgentSelection = userMessage.HasAgentSelection,
            ActiveMcpServerNames = new List<string>(userMessage.ActiveMcpServerNames),
            HasMcpSelection = userMessage.HasMcpSelection,
            Attachments = userMessage.Attachments.ToList(),
            ActiveSkills = userMessage.ActiveSkills
                .Select(static skill => new SkillReference
                {
                    Name = skill.Name,
                    Glyph = skill.Glyph,
                    Description = skill.Description
                })
                .ToList(),
            ReplyTo = userMessage.ReplyTo?.Clone(),
            Comments = userMessage.Comments?.Select(static comment => comment.Clone()).ToList(),
            ReferencedChats = userMessage.ReferencedChats?.Select(static reference => reference.Clone()).ToList(),
            RunOptions = userMessage.RunOptions
        };
        // Format the replacement, not the old handoff: editing can change who is speaking.
        var modelPrompt = ComposeChatPrompt(targetChat, prompt, newUserMsg);
        // From here the turn is this chat's: it is prepared and sent in this chat and its own session, also once
        // another chat is shown.
        var resendChat = targetChat;
        var resendRuntime = GetOrCreateRuntimeState(resendChat.Id);
        if (!wasEdited && !Remote.Protocol.RemoteJobWake.IsJobWake(newUserMsg.Author, newUserMsg.Content))
            ChatQueue.BeginSubmission(resendChat, newUserMsg);
        resendChat.Messages.Add(newUserMsg);
        BeginChatLifecycleTurn(resendChat, newUserMsg);
        long resendTurn;
        lock (resendRuntime)
            resendTurn = resendRuntime.LifecycleTurnSequence;
        // An edit is a turn of its own, found by its ID; a regeneration keeps the original turn in the session.
        TrackSentTurn(resendChat, wasEdited ? newUserMsg : null);
        Messages.Add(new ChatMessageViewModel(newUserMsg));
        // The phone's receipt is saved with the edit itself; a replay is recognised from memory at once,
        // and nothing yields here, so the turn still starts in the chat that was cut.
        if (remoteDeviceId is { Length: > 0 } && remoteRequestId is { Length: > 0 })
        {
            resendChat.LastRemoteDeviceId = remoteDeviceId;
            resendChat.LastRemoteRequestId = remoteRequestId;
        }
        QueueSaveChat(resendChat, saveIndex: true, touchIndex: true);
        ChatUpdated?.Invoke();
        if (onAccepted is null)
            UserMessageSent?.Invoke();
        else
        {
            // An edit from the phone must not pull a desktop reader back to the end.
            ScrollToEndRequested?.Invoke();
            onAccepted();
        }

        // Resend
        var owner = _agentRuntimes.ForChat(targetChat);
        var service = owner.RequireService();
        if (!service.IsConnected)
        {
            StatusText = Loc.Status_NotConnected;
            try { await service.ConnectAsync(); }
            catch
            {
                var connErrorMsg = new ChatMessage
                {
                    Role = "error",
                    Author = Loc.Author_Lumi,
                    Content = Loc.Status_ConnectionFailedShort
                };
                resendChat.Messages.Add(connErrorMsg);
                PublishTerminalChatLifecycleEventOnce(
                    resendChat,
                    ChatLifecycleEventTypes.Error,
                    Loc.Status_ConnectionFailedShort);
                if (CurrentChat?.Id == resendChat.Id)
                {
                    StatusText = Loc.Status_ConnectionFailedShort;
                    Messages.Add(new ChatMessageViewModel(connErrorMsg));
                    ScrollToEndRequested?.Invoke();
                }
                return;
            }
        }

        MessageOptions? resendOptions = null;
        string? resendPrompt = null;
        var promptAdditions = BuildSendPromptAdditions(
            consumePendingSkillInjections: false,
            targetChat: resendChat);
        // Editing/regenerating rewinds (or recreates) the session past the original turn, which drops
        // that turn's skill load. Re-activate the selected file-based skills so the replacement turn
        // runs with the same skill context. Hoisted so the recovery path below reuses the directives.
        var skillDirectives = string.Empty;
        // The composer's queued skills belong to the chat on screen: the turn takes and clears them only there.
        var composerSkillsTaken = false;
        var localUserMessageCount = 0;
        var localAssistantMessageCount = 0;
        CancellationTokenSource? cts = null;
        // The request's replacement once a reconnect recovers it.
        CancellationTokenSource? recoveredRequest = null;
        // The pending turn the resend started: its cleanup clears that alone, never a newer request's.
        PendingTurn? resendPendingTurn = null;
        Task<string?>? stopBeforeResend = null;
        try
        {
            // Cancel any previous in-flight request for this chat
            var chatId = resendChat.Id;
            var abortedPreviousTurn = ReleasePreviousTurnCancellation(chatId);
            if (abortedPreviousTurn)
                await AbortCachedTurnAsync(resendChat);

            var needsSessionSetup = NeedsSessionSetup(resendChat);
            ScheduleStoredSessionRecovery(resendChat, recoveryContext);
            if (ConsumePendingSessionInvalidation(resendChat))
                needsSessionSetup = true;

            // For an edited turn, prefer rewinding the live session's server-side history to
            // just before that turn (SDK History.Truncate) and resending the edit as a normal
            // turn — this preserves the real multi-turn history, tools, and workspace state
            // instead of recreating the session and replaying the transcript as one big text
            // prompt. Only fall back to the recreate + replay path when the rewind fails.
            //
            // The rewind attempt runs BEFORE the new CTS is registered in _ctsSources, so the
            // fallback InvalidateChatSession() (which disposes any CTS still tracked in
            // _ctsSources) can never dispose this turn's CTS.
            var shouldReplayPrompt = wasEdited;
            var previousSessionId = resendChat.RuntimeSessionId;

            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var historyRewound = false;
            if (wasEdited)
            {
                // The edit of the stopped message was settled before the cut; any other edit goes back by its position.
                var rewind = stoppedTurn is { } settled
                    ? new SessionRewindResult(true, settled.Files)
                    : await TryRewindEditedHistoryAsync(resendChat, retainedUserCount, restoreFiles, cts.Token);
                historyRewound = rewind.HistoryRewound;
                if (rewind.Files is { } files)
                    ShowFileRewind(newUserMsg, files);
                if (historyRewound)
                {
                    shouldReplayPrompt = false;
                    if (editRequiresSessionReconfiguration || !IsCachedSessionReadyForUse(chatId))
                    {
                        ReconfigureSession(resendChat);
                        if (CurrentChat?.Id == chatId)
                            _pendingSkillInjections.Clear();
                        needsSessionSetup = true;
                    }
                    else
                    {
                        // A session released above to apply its new configuration reopens with this history.
                        needsSessionSetup = CachedSession(chatId) is null;
                    }
                }
                else
                {
                    // Rewind unavailable — recreate the session and replay the retained
                    // transcript as text so no pre-edit server context leaks into the reply.
                    InvalidateChatSession(resendChat);
                    if (editRequiresSessionReconfiguration && CurrentChat?.Id == chatId)
                        _pendingSkillInjections.Clear();
                    needsSessionSetup = true;
                }
            }

            _ctsSources[chatId] = cts;
            stopBeforeResend = resendRuntime.StopOperation;
            // Every turn carries the reader's widget states from the whole chat.
            promptAdditions += await BuildInteractionContextAsync(resendChat, cts.Token);

            if (needsSessionSetup)
            {
                var ok = await EnsureSessionAsync(
                    resendChat, cts.Token, preserveMcpSelection: userMessage.HasMcpSelection);

                if (!ok)
                {
                    AppendResendSessionUnavailable(resendChat);
                    return;
                }

                if (SessionChanged(previousSessionId, resendChat.RuntimeSessionId))
                {
                    shouldReplayPrompt = ShouldReplayTranscriptAfterSessionReset(
                        chatWasCreatedThisTurn: false,
                        previousSessionId,
                        resendChat.RuntimeSessionId,
                        CountRetainedMessages(resendChat, retainedContext));
                    if (wasEdited)
                        historyRewound = false;
                }
            }

            if (historyRewound)
            {
                // The picker's pending sync is the chat on screen's.
                if (CurrentChat?.Id == chatId)
                    CancelPendingMidSessionModelSync();
                var reconciled = await SwitchChatModelMidSessionAsync(
                    resendChat,
                    userMessage.Model,
                    selectedReasoningEffort,
                    selectedContextWindowTier);
                if (!reconciled)
                {
                    ClearPendingSessionInvalidation(chatId);
                    _ctsSources.Remove(chatId);
                    InvalidateChatSession(resendChat);
                    _ctsSources[chatId] = cts;
                    historyRewound = false;
                    shouldReplayPrompt = true;
                }

                // An account switch can release only the handle, not the rewound history.
                if (NeedsSessionSetup(resendChat))
                {
                    var ok = await EnsureSessionAsync(
                        resendChat, cts.Token, allowCreateFallback: !historyRewound,
                        preserveMcpSelection: userMessage.HasMcpSelection);
                    if (!ok)
                    {
                        AppendResendSessionUnavailable(resendChat);
                        return;
                    }
                }
            }

            // A Stop from a phone or another chat cancels a regeneration's hold on the chat while it is prepared: its
            // turn doesn't start, as a message start's doesn't, and ends as a stopped one.
            if (resendReservation?.IsCancellationRequested == true)
            {
                if (ReferenceEquals(_ctsSources.GetValueOrDefault(chatId), cts))
                    ReleaseChatCancellation(chatId, cancel: true);
                EndResendAsStopped();
                return;
            }

            RestoreDisplayedSessionFromCache();
            // The chat's own session, never the one on screen.
            var agent = SessionForTurn(resendChat);
            MarkRuntimeActive(resendRuntime, Loc.Status_Thinking);
            if (CurrentChat?.Id == chatId)
                ApplyDisplayedRuntimeState(resendRuntime);
            // The existing reply lifecycle owns the chat from here.
            resendReservation?.Dispose();
            // Files picked from the project folder are sent from the chat's own worktree, whichever chat is on screen.
            if (resendChat.WorktreePath is { Length: > 0 } wtPath && Directory.Exists(wtPath) && attachments.Count > 0)
            {
                var projDir = GetProjectWorkingDirectory(resendChat);
                // Mirror the normal send path: rebase against the effective worktree working
                // directory (not the raw worktree root) so subdirectory-rooted projects resolve
                // attachment paths correctly. Re-save afterwards so the persisted message carries
                // the corrected paths (the earlier save ran before this rebase).
                var effectiveWorktreeDir = GitService.ResolveWorktreeWorkingDirectory(wtPath, projDir);
                RebaseAttachmentPaths(attachments, newUserMsg, projDir, effectiveWorktreeDir);
                QueueSaveChat(resendChat, saveIndex: false);
            }

            // After a successful rewind the edit is a normal fresh turn; only the fallback
            // path replays the retained transcript as text.
            // Skills are one-shot per session. A rewind truncates the resent turn (and with it its
            // skill load), and the fallback recreates the session outright — both need the turn's own
            // skills activated again, resolved from the message being resent rather than from the live
            // composer selection, which may have moved on. A plain regenerate keeps the session and its
            // history intact, so the original load still applies and only newly queued skills are sent,
            // which are the composer's and so only the chat on screen's.
            var sessionLostSkillLoads = historyRewound || SessionChanged(previousSessionId, resendChat.RuntimeSessionId);
            composerSkillsTaken = CurrentChat?.Id == chatId;
            skillDirectives = sessionLostSkillLoads || composerSkillsTaken
                ? await ActivateTurnExternalSkillsAsync(agent, resendChat, sessionLostSkillLoads, cts.Token, newUserMsg)
                : string.Empty;

            // The resent turn reads the chats it brings in again, as they are now.
            modelPrompt += await BuildReferencedChatsContextAsync(newUserMsg, cts.Token);
            // A replayed transcript isn't the edit alone, so its turn isn't found by the edit's ID.
            var replaysHistory = (wasEdited && !historyRewound) || shouldReplayPrompt || resendChat.NeedsCompanionHandover;
            resendPrompt = await BuildResendPromptAsync(resendChat, retainedContext, modelPrompt,
                wasEdited && !historyRewound, shouldReplayPrompt, promptAdditions, cts.Token);

            resendOptions = new MessageOptions
            {
                Prompt = skillDirectives + resendPrompt,
                ClientTurnId = wasEdited && !replaysHistory ? SentTurn.IdOf(newUserMsg.Id) : null
            };
            ApplyMessageAttachments(resendOptions, attachments, newUserMsg.Comments);

            localUserMessageCount = _dataStore.CountUserMessages(resendChat);
            localAssistantMessageCount = CountCompletedAssistantMessages(resendChat);
            resendPendingTurn = await PrepareTurnTrackingAsync(resendChat, agent, localUserMessageCount,
                localAssistantMessageCount, abortedPreviousTurn, cts.Token, startingMessage: newUserMsg);
            await SendPauseAwareAsync(resendChat, agent, resendOptions, cts.Token,
                runOptions: newUserMsg.RunOptions, startingMessage: newUserMsg);
            if (composerSkillsTaken && CurrentChat?.Id == chatId)
                ClearPendingExternalSkillInjections();
        }
        catch (Exception ex) when (cts is not null && service.GetSendRecovery(ex) == SendRecovery.Resume)
        {
            // Stale session cache: evict and resume, for this resend's own request in its own chat only. A Stop
            // since ends it quietly, and a newer request's turn keeps its tracking.
            if (cts.IsCancellationRequested || !ReferenceEquals(_ctsSources.GetValueOrDefault(resendChat.Id), cts))
            {
                ClearResendTracking();
                return;
            }

            try
            {
                if (CurrentChat?.Id == resendChat.Id)
                    StatusText = Loc.Status_Reconnecting;
                var previousSessionId = resendChat.RuntimeSessionId;
                EvictSessionHandleForSameIdResume(resendChat, ex);
                var ok = await EnsureSessionAsync(
                    resendChat, cts.Token, preserveMcpSelection: userMessage.HasMcpSelection);
                if (!ok)
                {
                    ClearResendTracking();
                    if (!Superseded())
                    {
                        HandleSendError(
                            new InvalidOperationException(Loc.Status_OriginalSessionUnavailable),
                            wasCancelledByUser: false,
                            overrideMessage: Loc.Status_OriginalSessionUnavailable,
                            chat: resendChat);
                    }
                    return;
                }
                var recovered = SessionForTurn(resendChat);
                RestoreDisplayedSessionFromCache();
                var sessionWasReplaced = SessionChanged(previousSessionId, resendChat.RuntimeSessionId);
                if (sessionWasReplaced || resendOptions is null)
                {
                    skillDirectives = await ActivateTurnExternalSkillsAsync(recovered, resendChat,
                        sessionLostHistory: true, cts.Token, userMessage);
                    var replaysHistory = sessionWasReplaced || resendChat.NeedsCompanionHandover;
                    resendPrompt = await BuildResendPromptAsync(resendChat, retainedContext, modelPrompt,
                        wasEdited: sessionWasReplaced && wasEdited,
                        shouldReplayPrompt: sessionWasReplaced && !wasEdited,
                        promptAdditions, cts.Token);
                    resendOptions = new MessageOptions
                    {
                        Prompt = skillDirectives + resendPrompt,
                        ClientTurnId = wasEdited && !replaysHistory ? SentTurn.IdOf(newUserMsg.Id) : null
                    };
                    ApplyMessageAttachments(resendOptions, attachments, newUserMsg.Comments);
                }
                else if (composerSkillsTaken && CurrentChat?.Id == resendChat.Id)
                {
                    // Pending activation may have failed on the stale handle even when its history survives.
                    skillDirectives = await ActivateTurnExternalSkillsAsync(
                        recovered, resendChat, sessionLostHistory: false, cts.Token);
                    resendOptions.Prompt = skillDirectives + resendPrompt;
                }

                resendPendingTurn = await PrepareTurnTrackingAsync(resendChat, recovered, localUserMessageCount,
                    localAssistantMessageCount, verifyWithLiveEvents: true, cts.Token, retry: true);
                await SendPauseAwareAsync(resendChat, recovered, resendOptions, cts.Token,
                    runOptions: newUserMsg.RunOptions, startingMessage: newUserMsg);
                if (composerSkillsTaken && CurrentChat?.Id == resendChat.Id)
                    ClearPendingExternalSkillInjections();
            }
            catch (Exception retryEx)
            {
                if (resendOptions is not null && service.GetSendRecovery(retryEx) == SendRecovery.Reconnect)
                {
                    await RecoverResendTransportAsync(retryEx);
                    return;
                }

                ClearResendTracking();
                if (!Superseded())
                    HandleSendError(retryEx, cts.IsCancellationRequested, chat: resendChat);
            }
        }
        catch (Exception ex) when (cts is not null && resendOptions is not null
            && service.GetSendRecovery(ex) == SendRecovery.Reconnect)
        {
            await RecoverResendTransportAsync(ex);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by StopGeneration — expected
            ClearResendTracking();
        }
        catch (Exception ex)
        {
            ClearResendTracking();
            if (!Superseded())
                HandleSendError(ex, WasCancelledByUser(resendChat.Id), chat: resendChat);
        }

        void RejectCompetingSend()
        {
            StatusText = Loc.Get("Chat_ResendChatBusy");
            if (wasEdited && onAccepted is null)
                ReturnEditToComposer(userMessage);
        }

        // Reconnects and sends the edit again as other sends recover, but only while the resend still owns its
        // request. Copilot's reconnect cancels and clears every request's token, which doesn't end the send.
        async Task RecoverResendTransportAsync(Exception failure)
        {
            (bool Recovered, string? FailureMessage) recovery;
            try
            {
                recovery = await TryRecoverTransportSendAsync(resendChat, resendOptions!, newUserMsg,
                    runOptions: newUserMsg.RunOptions, ownsRequest: OwnsResend, replaceRequest: ReplaceResendRequest);
            }
            catch (OperationCanceledException)
            {
                // The replacement's token: ended with the send, or cancelled by another reconnect.
                recovery = (false, Loc.Status_ConnectionRecoveryFailed);
            }

            if (recovery.Recovered)
                return;

            ClearResendTracking();
            if (OwnsResend())
            {
                HandleSendError(failure, wasCancelledByUser: false, recovery.FailureMessage, chat: resendChat);
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                // Its caller ended it (Lumi's phone server stopped, say). Unless Stop or a newer request has the chat
                // by now, the turn ends as a stopped one.
                if (IsResendTurn() && HoldsResendRequest())
                {
                    if (_ctsSources.ContainsKey(resendChat.Id))
                        ReleaseChatCancellation(resendChat.Id, cancel: true);
                    EndResendAsStopped();
                }
                return;
            }

            // Leaving the chat released it while Copilot reconnected, and nothing else has started there.
            if (!_runtimeStates.ContainsKey(resendChat.Id))
            {
                HandleSendError(failure, wasCancelledByUser: false,
                    recovery.FailureMessage ?? Loc.Status_ConnectionRecoveryFailed, chat: resendChat);
            }
            // Otherwise Stop or a newer request in the chat settled it.
        }

        // The resend's replacement after a reconnect, which its caller can still end.
        CancellationTokenSource ReplaceResendRequest()
            => recoveredRequest = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // The resend's turn ends as a stopped one, wherever its chat is shown.
        void EndResendAsStopped()
        {
            ClearPendingInput(resendChat, newUserMsg);
            MarkRuntimeTerminal(resendRuntime, Loc.Status_Stopped);
            SetInteractionReceiptStatus(resendRuntime, "Stopped");
            PublishTerminalChatLifecycleEventOnce(resendChat, ChatLifecycleEventTypes.Aborted, Loc.Status_RunStopped);
            if (CurrentChat?.Id == resendChat.Id)
                ApplyDisplayedRuntimeState(resendRuntime);
            ScheduleQueuedBusySendDrain(resendChat.Id);
        }

        // The resend owns its request until Stop, its caller or a newer request in the chat ends it.
        bool OwnsResend() => !cancellationToken.IsCancellationRequested && IsResendTurn() && HoldsResendRequest();

        // The chat's runtime is still the one the resend runs in, with no Stop and no newer turn since.
        bool IsResendTurn()
        {
            if (!_runtimeStates.TryGetValue(resendChat.Id, out var runtime) || !ReferenceEquals(runtime, resendRuntime)
                || !ReferenceEquals(runtime.StopOperation, stopBeforeResend))
            {
                return false;
            }
            lock (runtime)
                return runtime.LifecycleTurnSequence == resendTurn;
        }

        // The chat's request slot holds the resend's own token, or none once a reconnect cleared it.
        bool HoldsResendRequest()
            => _ctsSources.GetValueOrDefault(resendChat.Id) is not { } held
               || ReferenceEquals(held, cts)
               || ReferenceEquals(held, recoveredRequest);

        // A newer request has taken the chat over: its turn started there, or its token holds the chat's request slot.
        // The resend's failures are then not the chat's to report. Stop on its own isn't a newer request, so a stopped
        // resend reports as it always has.
        bool Superseded()
        {
            if (!_runtimeStates.TryGetValue(resendChat.Id, out var runtime))
                return false;
            if (!ReferenceEquals(runtime, resendRuntime))
                return true;
            lock (runtime)
            {
                if (runtime.LifecycleTurnSequence != resendTurn)
                    return true;
            }
            return !HoldsResendRequest();
        }

        // Clears the pending-turn tracking the resend started, never a newer request's. Before it started any, the
        // chat's tracking is cleared as it always was unless a newer request has the chat.
        void ClearResendTracking()
        {
            if (resendPendingTurn is { } pendingTurn)
                ClearPendingTurnTrackingOf(resendChat.Id, pendingTurn);
            else if (!Superseded())
                ClearPendingTurnTracking(resendChat.Id);
        }
    }

    private void AppendResendSessionUnavailable(Chat chat)
    {
        var errorMsg = new ChatMessage
        {
            Role = "error",
            Author = Loc.Author_Lumi,
            Content = Loc.Status_SessionExpiredContinue
        };
        chat.Messages.Add(errorMsg);
        PublishTerminalChatLifecycleEventOnce(
            chat,
            ChatLifecycleEventTypes.Error,
            errorMsg.Content);
        if (CurrentChat?.Id != chat.Id)
            return;
        StatusText = Loc.Status_SessionExpiredStartNew;
        Messages.Add(new ChatMessageViewModel(errorMsg));
        ScrollToEndRequested?.Invoke();
    }

    /// <summary>
    /// Rewinds the live Copilot session's server-side history to just before an edited user turn
    /// (<see cref="SessionRewind"/>), so the edit can be resent as a normal turn without recreating the
    /// session or replaying the transcript as text. The rewind drops the turn's user event and
    /// everything after it, from both the live session and the persisted session log; with
    /// <paramref name="restoreFiles"/> it first puts back the files the agent changed in those turns.
    /// </summary>
    /// <param name="chat">The chat whose backend session should be rewound.</param>
    /// <param name="retainedUserCount">User messages that remain before the edited turn (stored history
    /// included): the edited turn is the Nth user turn (0-based) where N is this count.</param>
    /// <param name="restoreFiles">The files the edit bar offered to put back, or null to leave files as they are.</param>
    /// <param name="ct">Cancellation token for the rewind operation.</param>
    /// <returns>Whether the history was rewound, so the caller may resend the edit as a normal turn
    /// (otherwise it falls back to recreating the session and replaying the transcript), and, when
    /// files were asked for, what happened to them.</returns>
    private async Task<SessionRewindResult> TryRewindEditedHistoryAsync(
        Chat chat,
        int retainedUserCount,
        RewindFilesPreview? restoreFiles,
        CancellationToken ct)
    {
        // A session that can't be found or lined up leaves every file as it is.
        var notRewound = new SessionRewindResult(false,
            restoreFiles is null ? null : RewindFilesOutcome.NotRestored(RewindFilesStatus.Unavailable));

        // Without a persisted session, or a runtime that rewinds one, there is nothing server-side to rewind.
        if (string.IsNullOrWhiteSpace(chat.RuntimeSessionId) || !CapabilitiesFor(chat).CanRewind)
            return notRewound;

        try
        {
            var session = await GetOrResumeSessionAsync(chat, ct);
            if (session is null)
                return notRewound;

            // The edited turn is the (retainedUserCount)-th genuine user turn (0-based).
            // SelectEditTruncationTarget skips SDK/CLI-injected user messages (e.g. a
            // system-sourced priming message) that have no local counterpart, so we rewind
            // exactly the edited turn instead of an earlier one. A null result means the local
            // and server user turns don't line up — fall back to the safe replay path.
            var target = await FindSessionTurnAsync(session, retainedUserCount, ct);
            if (target is null)
                return notRewound;

            // Rewinding to the target user event drops it and everything after, leaving exactly
            // the retained history; the edit is then resent as a normal turn. The files go back only
            // as the edit bar previewed them: for this same turn of this same session.
            return await session.RewindAsync(target, restoreFiles, ct);
        }
        catch (Exception ex)
        {
            // Older CLI without the API, a transport failure or a session that can't be resumed —
            // let the caller fall back to recreating the session and replaying the transcript.
            return notRewound with
            {
                Files = restoreFiles is null ? null : RewindFilesOutcome.NotRestored(RewindFilesStatus.Failed, ex.Message)
            };
        }
    }

    internal static string BuildSessionRecoveryReplayPrompt(List<ChatMessage> retainedContext, string latestPrompt)
        => BuildReplayPrompt(
            retainedContext,
            latestPrompt,
            "The previous backend chat session is unavailable. Continue using ONLY the conversation context below.",
            "Treat the transcript as the complete conversation history so far.",
            "Latest user message:");

    private async Task<string> BuildResendPromptAsync(
        Chat chat, List<ChatMessage> tailContext, string prompt, bool wasEdited,
        bool shouldReplayPrompt, string promptAdditions, CancellationToken ct)
    {
        var resendPrompt = wasEdited || shouldReplayPrompt || chat.NeedsCompanionHandover
            ? await BuildSessionReplayAsync(chat, tailContext, prompt, ct, wasEdited)
            : prompt;

        return resendPrompt + promptAdditions;
    }

    private static string BuildEditedReplayPrompt(List<ChatMessage> retainedContext, string editedPrompt)
        => BuildReplayPrompt(
            retainedContext,
            editedPrompt,
            "The user edited an earlier message. Use ONLY the corrected conversation context below.",
            "Ignore any previous conversation state not included here.",
            "Latest user message (edited):");

    private static string BuildReplayPrompt(
        List<ChatMessage> retainedContext,
        string latestPrompt,
        string instruction,
        string followUpInstruction,
        string latestLabel)
    {
        if (retainedContext.Count == 0)
            return latestPrompt;

        var lines = new List<string>
        {
            instruction,
            followUpInstruction,
            "",
            "Conversation so far:"
        };

        foreach (var msg in retainedContext)
        {
            if (string.IsNullOrWhiteSpace(msg.Content) && msg.Comments is not { Count: > 0 })
                continue;

            string role = msg.Role switch
            {
                "assistant" => "Assistant",
                "system" => "System",
                _ => Remote.Protocol.RemoteChatSender.TitleOf(msg.Author) is { Length: > 0 } chat ? $"Chat \"{chat}\"" : "User"
            };

            if (msg.Role is "user" or "assistant" or "system")
            {
                var replyMarker = msg.Role == "user"
                    ? MessageReplyFormatter.DescribeForTranscript(msg.ReplyTo)
                        + MessageCommentFormatter.DescribeForTranscript(msg.Comments)
                        + ChatReferenceFormatter.DescribeForTranscript(msg.ReferencedChats)
                    : "";
                lines.Add($"{role}: {replyMarker}{msg.Content.Trim()}".TrimEnd());
                foreach (var input in msg.Activity?.AdditionalInputs ?? [])
                    lines.Add($"Chat \"{Remote.Protocol.RemoteChatSender.TitleOf(input.Author)}\": {input.Content.Trim()}");
            }
        }

        lines.Add("");
        lines.Add(latestLabel);
        lines.Add(latestPrompt);

        return string.Join("\n", lines);
    }

}

public partial class ChatMessageViewModel : ObservableObject, ISentState
{
    public ChatMessage Message { get; }

    [ObservableProperty] private string _content;
    [ObservableProperty] private bool _isStreaming;
    [ObservableProperty] private string? _toolStatus;
    [ObservableProperty] private Guid? _linkedChatId;
    [ObservableProperty] private string? _linkedChatTitle;
    internal long PresentationRevision { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSteerBadge))]
    [NotifyPropertyChangedFor(nameof(IsSteerInProgress))]
    [NotifyPropertyChangedFor(nameof(IsSteerDelivered))]
    [NotifyPropertyChangedFor(nameof(IsSteerFailed))]
    [NotifyPropertyChangedFor(nameof(ShowSteerDot))]
    [NotifyPropertyChangedFor(nameof(SteerBadgeText))]
    [NotifyPropertyChangedFor(nameof(CanSendNow))]
    private MessageSteerState _steerState;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendNow))]
    private bool _canSendNowWhenQueued;

    /// <summary>What going back did to the files the agent changed, under the message an edit sent in place of the edited one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFileRewind))]
    private FileRewindReceipt? _fileRewind;

    public bool HasFileRewind => FileRewind is not null;
    object? ISentState.FileRewind => FileRewind;

    /// <summary>Shows what going back did to the files, kept on the message so it survives transcript rebuilds.</summary>
    public void ShowFileRewind(RewindFilesOutcome outcome)
    {
        Message.FileRewind = outcome;
        FileRewind = FileRewindReceipt.From(outcome);
    }

    /// <summary>True when this message carries a delivery badge (queued / steering / steered / failed).</summary>
    public bool HasSteerBadge => SteerState is not MessageSteerState.None;

    /// <summary>
    /// True while the message still has to reach the running turn — waiting for a steerable turn
    /// (<see cref="MessageSteerState.Queued"/>) or already being injected
    /// (<see cref="MessageSteerState.Steering"/>). Both show the pending pill.
    /// </summary>
    public bool IsSteerInProgress => SteerState is MessageSteerState.Steering or MessageSteerState.Queued;

    /// <summary>
    /// True while "Send now" can be requested. During session/MCP setup the click is latched and this
    /// hides until the first SDK turn starts, when Lumi can interrupt without recreating the session.
    /// </summary>
    public bool CanSendNow => SteerState is MessageSteerState.Steering
                              || (SteerState is MessageSteerState.Queued && CanSendNowWhenQueued);

    /// <summary>True once the agent has actually consumed the steered message into the running turn.</summary>
    public bool IsSteerDelivered => SteerState is MessageSteerState.Steered;

    /// <summary>True when the steer failed to reach the session.</summary>
    public bool IsSteerFailed => SteerState is MessageSteerState.Failed;

    /// <summary>The status dot is shown for in-flight and failed steers; a delivered steer swaps it for a check glyph.</summary>
    public bool ShowSteerDot => HasSteerBadge && !IsSteerDelivered;

    public string SteerBadgeText => SteerState switch
    {
        MessageSteerState.Queued => Loc.Steer_Queued,
        MessageSteerState.Steering => Loc.Steer_Steering,
        MessageSteerState.Steered => Loc.Steer_Delivered,
        MessageSteerState.Failed => Loc.Steer_Failed,
        _ => string.Empty
    };

    // Mirror the transient steer state onto the model so the badge survives transcript/VM rebuilds
    // (reconciliation, stall recovery, remount) within the session — VMs are recreated from the model.
    partial void OnSteerStateChanged(MessageSteerState value) => Message.SteerDelivery = value;
    partial void OnCanSendNowWhenQueuedChanged(bool value) => Message.CanSendNowWhenQueued = value;
    partial void OnContentChanged(string value) => PresentationRevision++;
    partial void OnToolStatusChanged(string? value) => PresentationRevision++;

    public string Role => Message.Role;
    public string? Author => Message.Author;
    public string? ModelName => ChatViewModel.FormatModelDisplay(Message.Model);
    public string TimestampText => Message.Timestamp.ToString("HH:mm");
    public string TimestampToolTip => $"{Message.Timestamp:F} ({Message.Timestamp:zzz})";
    public string? ToolName => Message.ToolName;

    public ChatMessageViewModel(ChatMessage message)
    {
        Message = message;
        _content = message.Role == "assistant" && !message.IsStreaming
            ? ChatViewModel.NormalizeAssistantContent(message.Content) ?? string.Empty
            : message.Content;
        _isStreaming = message.IsStreaming;
        _toolStatus = message.ToolStatus;
        _linkedChatId = message.LinkedChatId;
        _linkedChatTitle = message.LinkedChatTitle;
        _steerState = message.SteerDelivery;
        _canSendNowWhenQueued = message.CanSendNowWhenQueued;
        _fileRewind = FileRewindReceipt.From(message.FileRewind);
    }

    public void NotifyContentChanged()
    {
        Content = Message.Content;
    }

    public void NotifyStreamingEnded()
    {
        Content = Message.Content;
        IsStreaming = false;
    }

    public void NotifyToolStatusChanged()
    {
        ToolStatus = Message.ToolStatus;
    }

    public void NotifyToolDetailsChanged()
    {
        PresentationRevision++;
        OnPropertyChanged(nameof(ChatMessage.ToolOutput));
    }

    public void NotifyGeneratedImagesChanged() => OnPropertyChanged(nameof(ChatMessage.GeneratedImages));

    public void NotifyPlanSnapshotChanged() => OnPropertyChanged(nameof(ChatMessage.PlanSnapshot));

    public void NotifyLinkedChatChanged()
    {
        LinkedChatId = Message.LinkedChatId;
        LinkedChatTitle = Message.LinkedChatTitle;
        PresentationRevision++;
    }
}
