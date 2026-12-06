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
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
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
using StrataTheme.Controls;

using ChatMessage = Lumi.Models.ChatMessage;
using RpcMcpServer = Microsoft.Copilot.Rpc.McpServer;

namespace Lumi.ViewModels;

public partial class ChatViewModel : ObservableObject, IDisposable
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
        CopilotSession session,
        Guid chatId,
        IReadOnlyDictionary<string, McpServerConfig> configuredServers,
        bool usesProxy,
        bool holdForSignIn,
        CancellationToken ct)
    {
        var check = CheckMcpServerStatusAsync(session, chatId, configuredServers, usesProxy, holdForSignIn, ct);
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
    private async Task CheckMcpServerStatusAsync(
        CopilotSession session,
        Guid chatId,
        IReadOnlyDictionary<string, McpServerConfig> configuredServers,
        bool usesProxy,
        bool holdForSignIn,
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
        using var settleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var settleBudget = ResolveMcpSettleBudget(usesProxy);
        settleCts.CancelAfter(settleBudget);
        var settleCt = settleCts.Token;

        try
        {
            while (true)
            {
                var mcpList = await session.Rpc.Mcp.ListAsync(settleCt).ConfigureAwait(false);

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
                    return;
                }

                await Task.Delay(McpSettlePollInterval, settleCt).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var timedOutServers = GetUnsettledMcpServerNames(configuredServers.Keys, observedStatuses);
            Debug.WriteLine(
                $"[MCP] Startup settle timed out for chat {chatId}: {string.Join(", ", timedOutServers)}");
            Dispatcher.UIThread.Post(() =>
            {
                if (!_sessionCache.TryGetValue(chatId, out var currentSession)
                    || !ReferenceEquals(currentSession, session))
                {
                    return;
                }

                foreach (var serverName in timedOutServers)
                {
                    if (observedStatuses.TryGetValue(serverName, out var latestStatus)
                        && !IsMcpStatusSettling(latestStatus))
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
        ApplyMcpSignInWaitAction();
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

            ApplyMcpSignInWaitAction();
        });
    }

    /// <summary>Offers "Send without signing in" beside the typing indicator while the shown chat waits.</summary>
    private void ApplyMcpSignInWaitAction()
    {
        var offer = CurrentChat is { } chat
            && _mcpSignInWaits.TryGetValue(chat.Id, out var wait)
            && wait.StatusText is not null
            && !wait.IsSkipped;
        _transcriptBuilder.SetTypingIndicatorAction(
            offer ? Loc.Chat_SendWithoutSignIn : null,
            offer ? SendWithoutSignInCommand : null);
    }

    /// <summary>Sends the waiting message now, without the connector the user hasn't signed in to.</summary>
    [RelayCommand]
    private void SendWithoutSignIn()
    {
        if (CurrentChat is { } chat && _mcpSignInWaits.TryGetValue(chat.Id, out var wait))
            wait.Skip();
        ApplyMcpSignInWaitAction();
    }

    /// <summary>
    /// Reacts to a single MCP server's status: refreshes its composer chip and, when a remote server
    /// needs OAuth, starts the interactive login once per session+server. Safe to call from both the
    /// startup status poll and live <c>mcp_server_status_changed</c> events.
    /// </summary>
    /// <returns><c>true</c> when the settle loop should stop waiting for this server to connect on its own.</returns>
    private async Task<bool> HandleMcpServerStatusAsync(
        CopilotSession session,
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
        CopilotSession session,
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
        CopilotSession session,
        Guid chatId,
        string serverName,
        string key,
        McpConnectorIssue pending,
        string displayName,
        TaskCompletionSource windowShown)
    {
        try
        {
            var authorizationUrl = await _copilotService
                .StartMcpOAuthLoginAsync(
                    session,
                    serverName,
                    forceReauth: false,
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

    private static string McpOAuthKey(CopilotSession session, string serverName)
        => $"{session.SessionId}|{serverName}";

    /// <summary>How the session's sign-in to a connector went, once an attempt has an outcome.</summary>
    private McpConnectorIssueKind? ResolveMcpOAuthIssueKind(CopilotSession session, string serverName)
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
        if (!_sessionCache.TryGetValue(chatId, out var session))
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
    private readonly CopilotService _copilotService;
    private readonly ChatEventHub _chatEvents;

    /// <summary>
    /// The single pipeline every skill, agent and MCP server flows through — Lumi's own store plus
    /// everything the Copilot runtime discovers. Shared across chat surfaces so discovery runs once.
    /// </summary>
    private readonly CapabilityCatalog _capabilityCatalog;
    private readonly bool _ownsCapabilityCatalog;


    private readonly GlobalSearchService? _globalSearchService;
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
    private readonly TranscriptWindowController _transcriptWindow = new(new TranscriptPagingOptions
    {
        MaintainStableMembership = true,
        EnableDiagnostics = TranscriptDiagnosticsEnabled,
    });

    /// <summary>
    /// Client-side RPM limiter for BYOK models with a configured
    /// <see cref="ByokModel.MaxRequestsPerMinute"/>. Lazily consulted on each send; a pure
    /// passthrough (no allocation, no lock) when the selected model has no limit set.
    /// </summary>
    private readonly ByokRateLimiter _byokRateLimiter;

    /// <summary>The CopilotSession for the currently displayed chat. Events for this session update the UI.</summary>
    private CopilotSession? _activeSession;
    /// <summary>
    /// Routing signature of the <see cref="Microsoft.Copilot.ProviderConfig"/> that <see cref="_activeSession"/>
    /// was created with (see <see cref="ByokConfigHelper.BuildProviderSignature"/>). Compared against the
    /// newly selected model's resolved signature in <see cref="SwitchModelMidSessionAsync"/> so a mid-session
    /// model change to a DIFFERENT endpoint (e.g. switching from OpenAI to Anthropic BYOK, or from a BYOK
    /// endpoint to a non-BYOK Copilot model) forces a session recreation instead of asking the SDK to
    /// keep using the old provider.
    /// </summary>
    private string? _activeSessionProviderSignature;
    /// <summary>
    /// Per-chat provider signature for every cached session in <see cref="_sessionCache"/>. Used to
    /// detect provider mismatches when a chat is reopened or reused (the cached session was created
    /// against one endpoint, but the user's selected model now points at a different one).
    /// </summary>
    private readonly Dictionary<Guid, string?> _sessionProviderSignatures = new();
    /// <summary>Maps chat ID → locally attached CopilotSession objects for active or running chats.</summary>
    private readonly Dictionary<Guid, CopilotSession> _sessionCache = new();
    /// <summary>
    /// Owns invalidated session handles after they are detached from the SDK registry. A same-ID
    /// resume adopts the existing server session and drops the old handle without destroy; every
    /// abandonment path explicitly releases it so its MCP subprocesses are reaped.
    /// </summary>
    private readonly Dictionary<Guid, CopilotSession> _sessionsPendingResume = new();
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
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatSurfaceLoading))]
    private bool _isLoadingChat;

    /// <summary>
    /// True while a freshly opened transcript is still realizing its mounted turns (the deferred,
    /// frame-budgeted layout pass that runs after the placeholders mount). The view drives this so
    /// the loading overlay stays up until the transcript is actually measured and pinned, rather
    /// than flashing blank for a frame.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatSurfaceLoading))]
    private bool _isTranscriptRealizing;

    /// <summary>
    /// Drives the chat loading overlay: visible while either the chat history is loading or the
    /// transcript is still realizing its mounted turns after an open/switch.
    /// </summary>
    public bool IsChatSurfaceLoading => IsLoadingChat || IsTranscriptRealizing;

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
    public string ComposerPlaceholder => IsEditingMessage || IsCompanionEditing
        ? Loc.Get("Chat_EditPlaceholder")
        : IsRecording ? Loc.Voice_Placeholder
        : ShowPauseStatus ? Loc.Get("Chat_PausedPlaceholder")
        : HasPendingReply && !IsCompanionChat ? Loc.Chat_ReplyPlaceholder
        : IsCompanionChat ? CompanionPlaceholder : Loc.Chat_Placeholder;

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
    public int ContextUsagePercent
        => CalculateBoundedContextUsagePercent(ContextCurrentTokens, ContextTokenLimit);
    /// <summary>The context ring's arc: how much of the model's window the chat fills, in degrees.</summary>
    public double ContextUsageSweep => HasContextUsage ? Math.Min(ContextUsagePercent, 99.9) * 3.6 : 0;
    /// <summary>The window is filling up: the ring warms and says how full it is.</summary>
    public bool IsContextUsageHigh => HasContextUsage && ContextUsagePercent >= 75;
    public string ContextRingToolTip => HasContextUsage
        ? string.Format(Loc.Culture, Loc.Chat_ContextWindow_RingToolTip, ContextUsagePercent, ContextUsageDisplay)
        : Loc.Chat_ContextWindow_Title;
    public string ContextUsageDisplay => HasContextUsage
        ? $"{FormatTokenCount(ContextCurrentTokens)} / {FormatTokenCount(ContextTokenLimit)}"
        : "";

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
        OnPropertyChanged(nameof(ContextUsageDisplay));
        OnPropertyChanged(nameof(ContextUsageSweep));
        OnPropertyChanged(nameof(IsContextUsageHigh));
        OnPropertyChanged(nameof(ContextRingToolTip));
        NotifyContextUsageDerivedPropertiesChanged();
    }

    private static string FormatTokenCount(long tokens) => tokens switch
    {
        < 1_000 => $"{tokens}",
        < 1_000_000 => Loc.Get(nameof(Loc.ModelPicker_CompactThousands), (tokens / 1_000.0).ToString("0.#", Loc.Culture)),
        _ => Loc.Get(nameof(Loc.ModelPicker_CompactMillions), (tokens / 1_000_000.0).ToString("0.##", Loc.Culture))
    };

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

    private void ApplySessionModelState(
        Chat chat,
        ChatRuntimeState runtime,
        string? modelId,
        string? reasoningEffort,
        object? sessionContextTier,
        bool updateDisplayed)
    {
        var effectiveModel = string.IsNullOrWhiteSpace(modelId)
            ? ResolveSelectedModelForChat(chat)
            : modelId;
        var persistedModel = effectiveModel;
        // Auto commits can arrive after a newer choice was staged for the next message.
        // Keep that preference separate from the tier the session actually committed.
        if (CopilotModelCatalog.IsAutoSelection(effectiveModel)
            && CopilotModelCatalog.IsAutoSelection(chat.LastModelUsed))
        {
            persistedModel = chat.LastModelUsed;
        }
        else if (ByokConfigHelper.IsByokModel(chat.LastModelUsed)
            && ByokConfigHelper.MatchesWireModelId(
                _dataStore.Data.Settings,
                chat.LastModelUsed,
                effectiveModel))
        {
            persistedModel = chat.LastModelUsed;
        }
        else
        {
            var route = ResolveModelRouteForChat(effectiveModel, chat, allowLegacyByWireId: true);
            if (route.IsByok)
                persistedModel = route.SelectionToken;
        }
        // The runtime reports what it is using, not what the user asked to use.
        // A stale event or a fallback must not become the next turn's selection.
        var matchesSelection = string.IsNullOrWhiteSpace(chat.LastModelUsed)
            || string.Equals(chat.LastModelUsed, persistedModel, StringComparison.OrdinalIgnoreCase);
        if (!CopilotModelCatalog.IsAutoSelection(effectiveModel)
            || (effectiveModel == "auto" && CopilotModelCatalog.IsAutoSelection(persistedModel)))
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

    internal static int CalculateBoundedContextUsagePercent(long currentTokens, long tokenLimit)
    {
        if (tokenLimit <= 0)
            return 0;

        var percent = Math.Round(100.0 * Math.Max(currentTokens, 0) / tokenLimit);
        return (int)Math.Clamp(percent, 0, 100);
    }

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = [];
    /// <summary>Full transcript turn store retained in memory for the active chat.</summary>
    [ObservableProperty] private ObservableCollection<TranscriptTurn> _transcriptTurns = [];
    /// <summary>
    /// Identity-stable visual transcript membership. Production keeps every turn here and virtualizes
    /// only heavy per-turn content, so scrolling never inserts or evicts collection ranges.
    /// </summary>
    public ObservableCollection<TranscriptTurn> MountedTranscriptTurns => _transcriptWindow.MountedTurns;
    public double TranscriptTopSpacerHeight => _transcriptWindow.TopSpacerHeight;
    public double TranscriptBottomSpacerHeight => _transcriptWindow.BottomSpacerHeight;
    public string TranscriptDiagnosticsText => ShowTranscriptDiagnostics ? _transcriptWindow.DiagnosticsText : string.Empty;
    public bool IsTranscriptPinnedToBottom => _transcriptWindow.IsPinnedToBottom;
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

    private bool HasPendingQuestion(Guid chatId)
    {
        lock (_pendingQuestionsSync)
        {
            if (_pendingQuestionChatIds.Any(pair => pair.Value == chatId
                && _pendingQuestions.TryGetValue(pair.Key, out var completion) && !completion.Task.IsCompleted))
                return true;

            var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
            return chat?.Messages.Any(message =>
                message.ToolName == "ask_question"
                && message.ToolStatus == "InProgress"
                && message.QuestionId is { Length: > 0 } questionId
                && _pendingQuestions.TryGetValue(questionId, out var tracked) && !tracked.Task.IsCompleted) == true;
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
        CopilotService copilotService,
        GlobalSearchService? globalSearchService = null,
        Lumi.Services.Byok.ISecureKeyStore? secureKeyStore = null,
        ByokRateLimiter? byokRateLimiter = null,
        ChatEventHub? chatEvents = null,
        CapabilityCatalog? capabilityCatalog = null)
    {
        _voiceService = voiceService;
        _dataStore = dataStore;
        _copilotService = copilotService;
        _chatEvents = chatEvents ?? new ChatEventHub();
        _globalSearchService = globalSearchService;
        _secureKeyStore = secureKeyStore;
        _byokRateLimiter = byokRateLimiter ?? copilotService.ByokRateLimiter;
        _ownsCapabilityCatalog = capabilityCatalog is null;
        _capabilityCatalog = capabilityCatalog ?? CapabilityCatalog.CreateDefault(dataStore, copilotService);
        _memoryAgentService = new MemoryAgentService(dataStore, copilotService);
        _selectedModel = dataStore.Data.Settings.PreferredModel;

        _transcriptBuilder = CreateTranscriptBuilder(subagentRunsChanged: RefreshSubagentRunState);
        _transcriptBuilder.FollowsLiveTail = true;
        _transcriptBuilder.LiveActivityChanged += OnTranscriptLiveActivityChanged;
        _transcriptBuilder.CompanionActivityChanged += NotifyCompanionStatusChanged;
        _history = new TranscriptHistory(
            dataStore,
            () => CreateTranscriptBuilder(subagentRunsChanged: null),
            OnHistoryTurnsHydrated);
        _history.Changed += () => TranscriptHistoryChanged?.Invoke();
        _transcriptBuilder.SetLiveTarget(_transcriptTurns);
        _transcriptWindow.BindTranscript(_transcriptTurns, "ctor");
        _transcriptWindow.PropertyChanged += OnTranscriptWindowPropertyChanged;

        // Seed with preferred modelso the ComboBox has an initial selection
        if (!string.IsNullOrWhiteSpace(_selectedModel))
            AvailableModels.Add(_selectedModel);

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

        // When the CopilotService reconnects (new CLI process), all cached sessions
        // are invalid — they reference the old, dead client.
        _copilotService.Reconnected += OnCopilotReconnected;

        // When a session is deleted remotely, detach it so the next send creates a fresh one.
        _copilotService.SessionDeletedRemotely += OnSessionDeletedRemotely;

        InitializeMvvmUiState();
        InitializeWorkspace();
        RunningSessionActivities.CollectionChanged += (_, _) => NotifyHeaderRunningChanged();
    }

    internal ChatEventHub ChatEvents => _chatEvents;
    internal Func<FollowUpSuggestionContext, Task<List<string>?>>? FollowUpSuggestionGenerator { get; init; }

    private void PublishChatLifecycleEvent(Chat chat, string eventType, string? detail = null)
    {
        _chatEvents.Publish(new ChatLifecycleEvent(
            chat.Id,
            chat.Title,
            eventType,
            DateTimeOffset.Now,
            detail));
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

        PublishChatLifecycleEvent(chat, eventType, detail);
    }

    internal void BeginChatLifecycleTurn(Chat chat)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        lock (runtime)
            runtime.LifecycleTurnSequence++;
    }

    private void OnTranscriptWindowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ShowTranscriptDiagnostics && e.PropertyName == nameof(TranscriptWindowController.DiagnosticsText))
            OnPropertyChanged(nameof(TranscriptDiagnosticsText));

        if (e.PropertyName == nameof(TranscriptWindowController.IsPinnedToBottom))
            OnPropertyChanged(nameof(IsTranscriptPinnedToBottom));

        if (e.PropertyName == nameof(TranscriptWindowController.TopSpacerHeight))
            OnPropertyChanged(nameof(TranscriptTopSpacerHeight));

        if (e.PropertyName == nameof(TranscriptWindowController.BottomSpacerHeight))
            OnPropertyChanged(nameof(TranscriptBottomSpacerHeight));
    }

    private void SetSelectedModelValue(string? modelId)
    {
        if (!string.IsNullOrWhiteSpace(modelId) && !AvailableModels.Contains(modelId))
            AvailableModels.Add(modelId);

        SelectedModel = modelId;
    }

    public void RestoreDefaultModelSelection()
    {
        ApplyModelSelection(
            _dataStore.Data.Settings.PreferredModel,
            _dataStore.Data.Settings.ReasoningEffort,
            _dataStore.Data.Settings.ContextWindowTier);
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
        UpdateUserMessageEditState();
        NotifyContextActionAvailabilityChanged();
        RefreshModelSwitchNotice();
        NotifyCompanionStatusChanged();
        if (value && !IsPaused && !IsAwaitingInput)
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
        UpdateUserMessageEditState();
        if (!value)
            ClearEditFileRewind();
    }

    partial void OnStatusTextChanged(string value)
    {
        if (IsBusy && !IsPaused)
            _transcriptBuilder.UpdateTypingIndicatorLabel(value);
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
        // monitor to resolve it. Drop the stale map instead and rebuild the card as completed.
        var runningShells = EmptyRunningBackgroundShells;
        if (CurrentChat is { } current)
        {
            var seedRuntime = GetOrCreateRuntimeState(current.Id);
            if (seedRuntime.HasPendingBackgroundWork)
                runningShells = seedRuntime.RunningBackgroundShells;
            else
                seedRuntime.RunningBackgroundShells.Clear();
        }
        _transcriptBuilder.SetKnownRunningBackgroundShells(runningShells);

        // The stored history leads the transcript: the live builder starts where it ends, seeded with
        // what it showed, and the history's placeholders (or built exchanges) go in front.
        var hasHistory = HasTranscriptHistory;
        TranscriptTurns = _transcriptBuilder.Rebuild(
            Messages,
            hasHistory ? null : GetCurrentForkOrigin(),
            isWorking: IsBusy,
            seed: hasHistory ? _history.SeedForTail() : null,
            hasBackgroundWork: IsSessionActive && !IsBusy);
        if (hasHistory)
            _history.InsertInto(TranscriptTurns);
        UpdateUserMessageEditState();
        UpdateReplySourceHighlight();
        _transcriptWindow.BindTranscript(TranscriptTurns, "rebuild");
        _transcriptWindow.ResetToLatest(TranscriptWindowController.DefaultInitialViewportHeight, "rebuild");

        // Rebuild() calls ResetState() which clears the typing indicator.
        // Re-show it if this chat is still busy (e.g. switching to a streaming chat).
        if (IsBusy && !IsPaused)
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
        if (CurrentChat is not null && GetOrCreateRuntimeState(CurrentChat.Id).HasPendingBackgroundWork)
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
        if (CurrentChat is null || IsBusy || IsStreaming)
            return;

        var tailItem = TranscriptTurns.LastOrDefault(static t => t.Items.Count > 0)?.Items.LastOrDefault();
        if (tailItem is not ErrorMessageItem errorItem || errorItem.RetryCommand is not null)
            return;

        var lastError = CurrentChat.Messages.LastOrDefault(static m => m.Role == "error");
        if (lastError is null)
            return;

        var classification = classificationOverride
            ?? CopilotService.ClassifyPersistedSendFailure(lastError.FailureDisposition, lastError.Content);
        if (!classification.Recoverable)
            return;

        if (classification.RequiresSessionRebuild)
            _pendingSessionInvalidations.Add(CurrentChat.Id);
        errorItem.RetryCommand = new RelayCommand(() =>
        {
            errorItem.ShowRetryButton = false;
            _ = RetryAfterConnectionLossAsync();
        });
        errorItem.ShowRetryButton = true;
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
        string? entriesJson = null)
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

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    internal TranscriptWindowMutation InitializeMountedTranscript(double viewportHeight)
    {
        var mutation = _transcriptWindow.ResetToLatest(viewportHeight, "initial-open");
        if (ShowTranscriptDiagnostics)
            OnPropertyChanged(nameof(TranscriptDiagnosticsText));
        return mutation;
    }

    internal TranscriptWindowMutation EnsureMountedTranscriptCoverage(double viewportHeight, double? actualExtentHeight = null)
    {
        var mutation = _transcriptWindow.EnsureViewportCoverage(viewportHeight, "viewport-fill", actualExtentHeight);
        if (ShowTranscriptDiagnostics)
            OnPropertyChanged(nameof(TranscriptDiagnosticsText));
        return mutation;
    }

    internal TranscriptWindowMutation UpdateTranscriptViewport(
        double offsetY,
        double viewportHeight,
        double extentHeight,
        bool isFollowingTail,
        bool isPinnedToBottom,
        double distanceFromBottom,
        TranscriptPagingDirection pagingDirection = TranscriptPagingDirection.None)
    {
        var mutation = _transcriptWindow.UpdateViewport(
            new TranscriptViewportState(
                offsetY,
                viewportHeight,
                extentHeight,
                isPinnedToBottom,
                distanceFromBottom,
                pagingDirection),
            isFollowingTail,
            "scroll");
        if (ShowTranscriptDiagnostics)
            OnPropertyChanged(nameof(TranscriptDiagnosticsText));
        return mutation;
    }

    internal void UpdateTranscriptScrollState(
        bool isFollowingTail,
        bool isPinnedToBottom,
        double distanceFromBottom)
    {
        _transcriptWindow.UpdateScrollState(
            isFollowingTail,
            isPinnedToBottom,
            distanceFromBottom,
            "scroll-state");
    }

    internal bool HasUnmountedTranscriptTail => _transcriptWindow.HasNewerPages;
    internal bool MaintainsStableTranscriptMembership => _transcriptWindow.MaintainsStableMembership;
    internal bool MaintainsStableTranscriptGeometry => _transcriptWindow.MaintainsStableGeometry;

    internal bool EnsureLatestTranscriptMounted()
    {
        var changed = _transcriptWindow.EnsureLatestMounted("user-sent");
        if (changed && ShowTranscriptDiagnostics)
            OnPropertyChanged(nameof(TranscriptDiagnosticsText));
        return changed;
    }

    internal TranscriptWindowMutation EnsureLatestTranscriptMountedIfAdjacentTailGap()
    {
        var mutation = _transcriptWindow.EnsureLatestMountedIfAdjacentTailGap("assistant-completed");
        if (mutation.HasChanges && ShowTranscriptDiagnostics)
            OnPropertyChanged(nameof(TranscriptDiagnosticsText));
        return mutation;
    }

    internal bool MountTranscriptPageContainingTurn(TranscriptTurn turn)
    {
        var changed = _transcriptWindow.MountPageContainingTurn(turn, "search-navigate");
        if (changed && ShowTranscriptDiagnostics)
            OnPropertyChanged(nameof(TranscriptDiagnosticsText));
        return changed;
    }

    internal void RecordTranscriptScrollCompensation(string reason, double beforeOffset, double afterOffset)
    {
        _transcriptWindow.RecordScrollCompensation(reason, beforeOffset, afterOffset);
        if (ShowTranscriptDiagnostics)
            OnPropertyChanged(nameof(TranscriptDiagnosticsText));
    }

    internal TranscriptWindowDiagnosticsSnapshot CaptureTranscriptDiagnostics() => _transcriptWindow.CaptureSnapshot();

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

    /// <summary>Creates or resumes a Copilot session for the given chat, building
    /// system prompt, tools, agents, skill dirs, and MCP servers as needed.</summary>
    /// <summary>
    /// Checks whether the non-BYOK block is active AND the given model is not a valid BYOK
    /// model (no canonical <c>byok:</c> token AND no matching BYOK model entry by wire id).
    /// Returns true when the model would route to GitHub's endpoints while the BYOK Only block is on.
    /// Call this at every message-send entry point so the block holds regardless of whether
    /// a session is already cached (which would otherwise skip <see cref="EnsureSessionAsync"/>
    /// and its model-resolution guard).
    /// </summary>
    private SessionModelRoute ResolveModelRouteForChat(
        string? model,
        Chat? chat = null,
        bool allowLegacyByWireId = false)
    {
        chat ??= CurrentChat;
        allowLegacyByWireId = allowLegacyByWireId
            && chat is not null
            && !_pendingSessionInvalidations.Contains(chat.Id);
        return ByokConfigHelper.ResolveSessionModelRoute(
            _dataStore.Data.Settings,
            model,
            chat?.CopilotSessionId,
            chat?.SessionProviderSignature,
            _secureKeyStore,
            allowLegacyByWireId);
    }

    private bool IsModelBlockedByByokOnlyFlag(string? model, Chat? chat = null)
    {
        if (!_dataStore.Data.Settings.UseBYOKOnly)
            return false;

        var route = ResolveModelRouteForChat(model, chat, allowLegacyByWireId: true);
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
    private async Task AcquireByokRateSlotAsync(Chat chat, CancellationToken ct)
    {
        // Resolve the selected model token the same way the send path does, then look up the
        // matching ByokModel to read its RPM limit. We don't pass the wire model id to the
        // limiter because two different wire ids could share an endpoint+key — the stable
        // ByokModel.Id is the correct per-model key.
        var modelToken = ResolveSelectedModelForChat(chat);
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
        if (!IsModelBlockedByByokOnlyFlag(model, chat))
            return false;

        RefuseSend(chat, Loc.Byok_Error_ByokOnly, prompt, consumeComposerPrompt);
        return true;
    }

    // My Lumi turned off keeps its conversation, but no window starts a turn in it until it is back. A message queued
    // behind a reply shows as not sent, as one the chat can't take does, and the rest of the queue follows.
    private bool BlockSendWhileMyLumiIsOff(Chat? chat, string prompt, bool consumeComposerPrompt, ChatMessage? queuedMessage)
    {
        if (chat is null || !_dataStore.Data.Settings.MyLumi.IsAsleep(chat))
            return false;

        RefuseSend(chat, Loc.MyLumi_OffSendBlocked, prompt, consumeComposerPrompt);
        if (queuedMessage is not null)
        {
            MarkQueuedBusySendFailed(queuedMessage);
            ScheduleQueuedBusySendDrain(chat.Id);
        }
        return true;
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
        var allSkills = _dataStore.Data.Skills;
        var activeSkills = ResolveSkillsByIds(chat.ActiveSkillIds);
        var memories = _dataStore.Data.Memories;
        var project = chat.ProjectId.HasValue
            ? _dataStore.Data.Projects.FirstOrDefault(p => p.Id == chat.ProjectId)
            : null;
        var workDir = GetEffectiveWorkingDirectory(chat);
        // A session must be built from a resolved snapshot. An unresolved one holds only Lumi's own
        // capabilities, which would silently drop the chat's Copilot agent and — because config
        // discovery starts anything not named in DisabledMcpServers — start MCP servers the user
        // deselected.
        var capabilityQuery = BuildCapabilityQuery(chat, workDir);
        await _capabilityCatalog
            .LoadAsync(capabilityQuery, forceRefresh: true, cancellationToken: ct)
            .ConfigureAwait(true);
        var capabilities = _capabilityCatalog.GetSnapshot(capabilityQuery);
        var activeAgent = chat.AgentId.HasValue
            ? _dataStore.Data.Agents.FirstOrDefault(agent => agent.Id == chat.AgentId.Value)
            : null;
        var (brief, activeChats) = ResolveChatStartContext(chat, project);
        var systemPrompt = SystemPromptBuilder.Build(
            _dataStore.Data.Settings,
            activeAgent,
            project,
            allSkills,
            activeSkills,
            memories,
            _dataStore.SnapshotBackgroundJobs(),
            brief,
            activeChats,
            isCompanion: chat.IsCompanion);

        var sdkAgentName = GetSessionSdkAgentName(chat, CurrentChat, SelectedSdkAgentName);
        using var mcpPlan = BuildMcpPlan(workDir, capabilities, chat, activeAgent, preserveMcpSelection);
        using var pendingMcpProxyPlan = TrackPendingMcpProxyPlan(chat.Id, mcpPlan);
        _sessionMcpPlans[chat.Id] = mcpPlan;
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

        var agentName = ResolveSessionAgentName(
            activeAgent,
            ResolveRoutedAgentName(capabilities, sdkAgentName));

        var customAgents = BuildCustomAgents(capabilities, agentName);
        var skillProvider = BuildLumiSkillProvider(activeAgent, capabilities);
        var customTools = BuildCustomTools(chat.Id, activeAgent, skillProvider);
        if (chat.IsCompanion)
            customTools.AddRange(BuildCompanionTools(chat.Id));

        // One image_generation either way: Copilot's native tool, or Lumi's backed by the user's account.
        var imagePlan = ResolveImageGenerationPlan();
        if (imagePlan is { Route: ImageGenerationRoute.Account, Account: { } imageAccount })
            customTools.Add(BuildAccountImageTool(chat.Id, imageAccount, _dataStore.Data.Settings));
        var imageGeneration = BuildImageGenerationConfig(imagePlan, _dataStore.Data.Settings);

        // The native skill tool reads Lumi skills through the provider and discovers other sources.
        // Explicitly selected Lumi skills remain preloaded in the prompt.
        var skillRoots = capabilities.SessionSkillRoots.ToList();

        var selectedModel = ResolveSelectedModelForChat(chat);
        var persistedEffort = ResolvePersistedReasoningEffortForChat(chat, selectedModel);
        // Record only a real effort: ResolvePersistedReasoningEffortForChat validates against the model
        // and returns null for one with no reasoning efforts, which would erase the chat's preference.
        ApplyResolvedModelSelectionToChat(chat, persistedEffort, contextWindowTier: null);

        var effort = persistedEffort;
        var contextTier = ResolveSelectedContextWindowTierForChat(chat, selectedModel);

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

        // When MCP servers are configured, apply a timeout so a broken server
        // doesn't block the UI indefinitely.
        using var sessionCts = mcpPlan.Servers is { Count: > 0 }
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        sessionCts?.CancelAfter(ResolveMcpSessionSetupTimeout(mcpPlan.UsesProxy));
        var sessionCt = sessionCts?.Token ?? ct;

        // Resolve the BYOK provider for the selected model (if any). When the user has a BYOK
        // token selected, use its endpoint and model registration. A stale token must not
        // silently route through Copilot.
        var modelRoute = ResolveModelRouteForChat(selectedModel, chat, allowLegacyByWireId: true);
        if (modelRoute.IsInvalidByok)
        {
            SetSessionSetupStatus(chat, Loc.Byok_Error_StaleModel);
            return false;
        }

        var byokProvider = modelRoute.Provider;
        selectedModel = modelRoute.WireModelId;
        if (modelRoute.IsByok
            && !string.Equals(chat.LastModelUsed, modelRoute.SelectionToken, StringComparison.Ordinal))
        {
            chat.LastModelUsed = modelRoute.SelectionToken;
            _dataStore.MarkChatChanged(chat);
        }

        if (_dataStore.Data.Settings.UseBYOKOnly && !modelRoute.IsByok)
        {
            // Non-BYOK model (no BYOK endpoint URL resolved) while the BYOK Only block is on. Refuse up
            // front with a clear error instead of letting the request reach GitHub's endpoints
            // (the chokepoint in CopilotService would also throw, but this gives a friendly,
            // localized message).
            SetSessionSetupStatus(chat, Loc.Byok_Error_ByokOnly);
            return false;
        }

        var byokEndpointId = modelRoute.ByokModel?.EndpointId;
        var byokEndpointModels = ByokConfigHelper.GetSessionEndpointModels(_dataStore.Data.Settings, byokEndpointId);
        foreach (var agent in customAgents)
            if (ByokConfigHelper.ResolveSubagentModel(byokEndpointModels, agent.Model) is { } registered)
                agent.Model = registered;
        var hooks = BuildSessionHooks(byokEndpointModels);

        // Provider-routing guard: if this chat has an existing Copilot session but the session
        // was created on a DIFFERENT provider than what the user has selected now (e.g. the chat
        // started on GitHub's default backend with claude-haiku-4.5, then the user switched to a
        // BYOK GLM endpoint), resuming the old session would silently keep routing requests to
        // the original backend — the BYOK provider config passed to ResumeSessionOptions does NOT
        // re-route an already-established server-side session. Only a new send may drop the old
        // session ID and create one against the selected endpoint. This check is critical after an
        // app restart, when in-memory signature caches (_sessionProviderSignatures) are empty and
        // only the persisted SessionProviderSignature on the Chat survives.
        var currentByokSignature = ByokConfigHelper.BuildProviderSignature(byokProvider, modelRoute.ByokModel);
        if (chat.CopilotSessionId is not null
            && !string.Equals(chat.SessionProviderSignature, currentByokSignature, StringComparison.Ordinal))
        {
            if (!allowCreateFallback)
                return false;
            DetachPersistedSession(chat);
        }

        var initialSetupStatus = ResolveInitialSessionSetupStatus(
            hasPersistedSession: chat.CopilotSessionId is not null,
            hasMcpServers: mcpPlan.Servers is { Count: > 0 });
        if (initialSetupStatus is not null)
            SetSessionSetupStatus(chat, initialSetupStatus);

        // Local helpers: capture the shared session-config arguments (system prompt, model,
        // tooling, MCP, reasoning/context settings, and the resolved BYOK provider) so the three
        // create/resume call sites below don't repeat the long argument list — they stay in sync
        // automatically on future signature changes, and the BYOK provider wiring lives in one place.
        //
        // Discovery is enabled only from a resolved snapshot. Config discovery starts every server
        // not named in DisabledMcpServers, and that list is derived from the snapshot — so building
        // from an unresolved one would start the very servers the user deselected. Running without
        // discovery degrades the session; running with it on a partial view is unsafe.
        var capabilitiesResolved = capabilities.IsComplete;
        var byokModelCapabilities = ByokConfigHelper.BuildModelCapabilitiesOverride(
            modelRoute.ByokModel,
            contextTier);
        var permissionHandler = BuildApprovalHandler(chat);
        var askLayer = BuildApprovalAskLayer(chat, mcpPlan);
        // The runtime keeps no sandbox across a resume, so every create and resume sends it.
        var sandbox = await PrepareSessionSandboxAsync(chat, project, workDir, SandboxReadOnlyRoots(capabilities, project), ct);

        CreateSessionOptions buildSessionConfig()
        {
            var config = SessionConfigBuilder.Build(
                systemPrompt, byokProvider is null ? modelRoute.SelectionToken : selectedModel, workDir, mcpPlan, skillRoots, customAgents, customTools,
                effort, userInputHandler, permissionHandler, hooks, agentName, contextTier,
                provider: byokProvider, enableCapabilityDiscovery: capabilitiesResolved, skillProvider: skillProvider,
                modelCapabilities: byokModelCapabilities, pluginDirectories: capabilities.SessionPluginRoots,
                providerModelId: modelRoute.ByokModel?.Id, byokEndpointModels: byokEndpointModels);
            config.Policy.ManagedSettings = askLayer;
#pragma warning disable GHCP001 // Image generation and the sandbox are experimental Copilot SDK options.
            config.Tools.ImageGeneration = imageGeneration;
            config.Permissions.Sandbox = sandbox;
#pragma warning restore GHCP001
            return config;
        }

        ResumeSessionOptions buildResumeConfig()
        {
            // The Ask layer is startup-only: a resume must supply it again or it is dropped.
            var config = SessionConfigBuilder.BuildForResume(
                systemPrompt, byokProvider is null ? modelRoute.SelectionToken : selectedModel, workDir, mcpPlan, skillRoots, customAgents, customTools,
                effort, userInputHandler, permissionHandler, hooks, agentName, contextTier,
                provider: byokProvider, enableCapabilityDiscovery: capabilitiesResolved, skillProvider: skillProvider,
                modelCapabilities: byokModelCapabilities, pluginDirectories: capabilities.SessionPluginRoots,
                providerModelId: modelRoute.ByokModel?.Id, byokEndpointModels: byokEndpointModels);
            config.Policy.ManagedSettings = askLayer;
#pragma warning disable GHCP001 // Image generation and the sandbox are experimental Copilot SDK options.
            config.Tools.ImageGeneration = imageGeneration;
            config.Permissions.Sandbox = sandbox;
#pragma warning restore GHCP001
            config.Canvases.Open = EmbeddedAppData.SavedOpenCanvases(chat, _dataStore.GetAppMessages(chat));
            return config;
        }

        bool PublishConfiguredSession(
            CopilotSession session,
            Action? beforeAttach = null,
            Action? afterSubscribe = null)
        {
            if (!TryPublishSession(session, chat, workDir, mcpPlan, pendingMcpProxyPlan, beforeAttach, afterSubscribe))
                return false;

            var runtime = GetOrCreateRuntimeState(chat.Id);
            runtime.ByokSessionCatalog = byokEndpointId is null ? null : (byokEndpointId, byokEndpointModels);
            // Settings may have changed while Copilot was opening the session.
            if (InvalidateChangedByokSession(chat, runtime))
                return false;

            // A newly shown connector can now be toggled on the live session.
            if (!preserveMcpSelection)
                ApplySessionDiscoveredConnectors(chat, capabilities, mcpPlan, startingMessage);
            return true;
        }

        if (chat.CopilotSessionId is not null)
            await AwaitPendingSessionReleaseAsync(chat.Id, sessionCt);

        if (chat.CopilotSessionId is null)
        {
            if (!allowCreateFallback)
                return false;

            try
            {
                var createConfig = buildSessionConfig();
                var createdSession = await _copilotService.CreateSessionAsync(createConfig, sessionCt);
                await PrepareSessionPermissionsAsync(createdSession, chat, askLayer, sessionCt);
                await PrepareResponseDetailAsync(createdSession, chat, sessionCt);
                if (!PublishConfiguredSession(
                        createdSession,
                        beforeAttach: () =>
                        {
                            chat.CopilotSessionId = createdSession.SessionId;
                            RecordSessionProviderSignature(chat, currentByokSignature);
                            BeginCopilotUsageSession(chat, createdSession.SessionId, isCopilot: currentByokSignature is null);
                            _dataStore.MarkChatChanged(chat);
                        }))
                    return false;

                if (!await CatchUpSessionSandboxAsync(chat))
                    return false;
                await RestorePendingPermissionsAsync(createdSession, chat, sessionCt);
                // Check MCP server status after session creation and surface errors. Sessions with
                // remote servers wait for them so the first prompt carries their tools.
                if (mcpPlan.Servers is { Count: > 0 })
                {
                    await BeginMcpServerStatusCheckAsync(
                        createdSession, chat.Id, mcpPlan.Servers, mcpPlan.UsesProxy, holdForConnectorSignIn, ct);
                }

                _staleBackgroundJobPromptChats.Remove(chat.Id);
                return true;
            }
            catch (OperationCanceledException) when (sessionCts is not null && sessionCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException(CopilotService.McpSetupTimeoutMessage);
            }
        }

        // Try to resume with retry for transient errors
        const int maxRetries = 2;
        Exception? lastError = null;

        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                SetSessionSetupStatus(chat, attempt > 0 ? Loc.Status_Reconnecting : Loc.Status_Resuming);
                var resumeConfig = buildResumeConfig();
                var session = await _copilotService.ResumeSessionAsync(
                    chat.CopilotSessionId, resumeConfig, sessionCt);
                await PrepareSessionPermissionsAsync(session, chat, askLayer, sessionCt);
                await PrepareResponseDetailAsync(session, chat, sessionCt);
                if (!PublishConfiguredSession(
                        session,
                        afterSubscribe: () =>
                        {
                            RecordSessionProviderSignature(chat, currentByokSignature);
                            if (currentByokSignature is null && chat.ForkedFromChatId is not null && chat.CopilotCreditUsage is null)
                                chat.CopilotCreditUsage = new(session.SessionId, EarlierPartial: true, InheritedNanoAiu: null);
                            _dataStore.MarkChatChanged(chat);
                        }))
                    return false;

                if (chat.CopilotCreditUsage is { InheritedNanoAiu: null } forkUsage && forkUsage.SessionId == session.SessionId)
                    await RefreshChatCopilotUsageAsync(chat, session, sessionCt, beforeForkWork: true);

                if (!await CatchUpSessionSandboxAsync(chat))
                    return false;
                await RestorePendingPermissionsAsync(session, chat, sessionCt);
                // The SDK does not automatically change the session model on resume —
                // ResumeSessionOptions.Model only sets a preference for the CLI process,
                // but the session's internal model stays at whatever it was created with.
                // Explicitly call SetModelAsync so context-window limits match the
                // user's current selection (e.g. switching from gpt-5.4 to opus-4.6-1m).
                // It runs before the connector wait: a message held for a connector sign-in can
                // outlast the setup timeout, which would silently drop the user's model choice.
                if (!string.IsNullOrWhiteSpace(selectedModel))
                {
                    try
                    {
                        await session.SetModelAsync(
                            modelRoute.SessionModelId!,
                            SessionConfigBuilder.CreateSetModelOptions(
                                modelRoute.SelectionToken, effort, contextTier, byokModelCapabilities),
                            sessionCt);
                    }
                    catch (Exception ex) when (!CopilotModelCatalog.IsAutoTierSelection(modelRoute.SelectionToken))
                    {
                        // Keep the resumed session and its history; a send verifies the model again.
                        Trace.TraceWarning("[Chat] Could not restore the resumed session's model: {0}", ex.Message);
                    }
                }

                if (mcpPlan.Servers is { Count: > 0 })
                {
                    if (HasRemoteMcpServers(mcpPlan.Servers))
                        SetSessionSetupStatus(chat, Loc.Status_ConnectingMcp);
                    await BeginMcpServerStatusCheckAsync(
                        session, chat.Id, mcpPlan.Servers, mcpPlan.UsesProxy, holdForConnectorSignIn, ct);
                }

                _staleBackgroundJobPromptChats.Remove(chat.Id);
                return true; // Resume succeeded
            }
            catch (OperationCanceledException) when (sessionCts is not null && sessionCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException(CopilotService.McpSetupTimeoutMessage);
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (!await _copilotService.IsHealthyAsync(TimeSpan.FromSeconds(2)))
                    await TryReconnectCopilotAsync(ct);

                if (attempt < maxRetries)
                {
                    await Task.Delay(500 * (attempt + 1), ct);
                    continue;
                }
            }
        }

        // Only a confirmed missing session can be replaced. A transient resume failure must preserve
        // the original ID and native history so a later Retry can resume it.
        if (!allowCreateFallback)
            return false;
        if (lastError is null)
            return false;
        if (!ShouldCreateSessionFallbackAfterResumeFailure(lastError))
        {
            ExceptionDispatchInfo.Capture(lastError).Throw();
            return false;
        }

        SetSessionSetupStatus(chat, Loc.Status_SessionExpired);

        try
        {
            if (mcpPlan.Servers is { Count: > 0 })
                SetSessionSetupStatus(chat, Loc.Status_ConnectingMcp);
            var createConfig = buildSessionConfig();
            var createdSession = await _copilotService.CreateSessionAsync(createConfig, sessionCt);
            await PrepareSessionPermissionsAsync(createdSession, chat, askLayer, sessionCt);
            await PrepareResponseDetailAsync(createdSession, chat, sessionCt);
            if (!PublishConfiguredSession(
                    createdSession,
                    beforeAttach: () =>
                    {
                        chat.CopilotSessionId = createdSession.SessionId;
                        BeginCopilotUsageSession(chat, createdSession.SessionId, isCopilot: currentByokSignature is null, replacedExistingSession: true);
                    }))
                return false;
            await RestorePendingPermissionsAsync(createdSession, chat, sessionCt);
            if (mcpPlan.Servers is { Count: > 0 })
                await BeginMcpServerStatusCheckAsync(
                    createdSession, chat.Id, mcpPlan.Servers, mcpPlan.UsesProxy, holdForConnectorSignIn, ct);
            RecordSessionProviderSignature(chat, currentByokSignature);
            _dataStore.MarkChatChanged(chat);
            await SaveChatAsync(chat, saveIndex: true);
            if (!await CatchUpSessionSandboxAsync(chat))
                return false;
            _staleBackgroundJobPromptChats.Remove(chat.Id);
            return true;
        }
        catch (OperationCanceledException) when (sessionCts is not null && sessionCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException(CopilotService.McpSetupTimeoutMessage);
        }
    }

    private async Task PrepareResponseDetailAsync(CopilotSession session, Chat chat, CancellationToken ct)
    {
        try
        {
            var verbosity = SessionConfigBuilder.CreateResponseVerbosity(_dataStore.Data.Settings.ResponseDetail);
            var result = await session.Rpc.Options.UpdateAsync(
                inference: new Microsoft.Copilot.Rpc.SessionUpdateInferenceOptions { Verbosity = verbosity },
                cancellationToken: ct);
            if (!result.Success)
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
                if (!OwnsLiveChat(chat.Id) && InteractionHistory.SettleInterrupted(chat))
                    await SaveChatAsync(chat, saveIndex: false, cancellationToken: loadToken);

                if (loadToken.IsCancellationRequested || !IsCurrentChatLoad(requestId, loadCts))
                    return;

                _suggestionDisplayChatId = chat.Id;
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
            if (!OwnsLiveChat(chat.Id) && InteractionHistory.SettleInterrupted(chat))
                await SaveChatAsync(chat, saveIndex: false, cancellationToken: loadToken);

            if (loadToken.IsCancellationRequested || !IsCurrentChatLoad(requestId, loadCts))
                return;

            // Lay out the older exchanges as placeholders; each is read and built when scrolled to.
            await _history.LoadAsync(chat, GetForkOrigin(chat), loadToken);
            if (loadToken.IsCancellationRequested || !IsCurrentChatLoad(requestId, loadCts))
                return;

            RestorePausedSendQueue(chat);

            // Yield so the UI thread can render the loading overlay before heavy synchronous work
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);

            // Reuse the cached session only while the current CLI connection can still talk to it.
            // Inactive chats are evicted separately, and AutoRestart can still leave stale session handles.
            _activeSession = await TryGetReusableCachedSessionAsync(chat, loadToken);
            _activeSessionProviderSignature = _activeSession is null
                ? null
                : _sessionProviderSignatures.GetValueOrDefault(chat.Id);

            // If the cached session was created against a different BYOK endpoint than what the
            // user has selected for this chat now (e.g. the chat was previously sent through the
            // z.ai Anthropic endpoint and the user has since switched its model to a Kimi-K2.6
            // OpenAI-completions endpoint), invalidate it. The next SendMessage will recreate the
            // session with the new provider config — resuming a session bound to the old endpoint
            // would route the new model's id to the wrong URL.
            //
            // After an app restart, _activeSession is null and _sessionProviderSignatures is empty,
            // so we fall back to the persisted chat.SessionProviderSignature to detect the mismatch
            // (e.g. a chat that ran on GitHub's backend with claude-haiku-4.5, then the user
            // selected a BYOK model). EnsureSessionAsync has a second authoritative check for the
            // same condition, but clearing here avoids a wasteful resume attempt.
            {
                var currentSignature = _activeSession is not null
                    ? _sessionProviderSignatures.GetValueOrDefault(chat.Id)
                    : chat.SessionProviderSignature;
                var expectedRoute = ResolveModelRouteForChat(
                    ResolveSelectedModelForChat(chat),
                    chat,
                    allowLegacyByWireId: true);
                var expectedSignature = ByokConfigHelper.BuildProviderSignature(
                    expectedRoute.Provider, expectedRoute.ByokModel);
                if (!string.Equals(currentSignature, expectedSignature, StringComparison.Ordinal))
                {
                    InvalidateLocalSessionCache(chat);
                    ClearActiveSessionState();
                }
            }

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
                Messages.Clear();
                foreach (var msg in GetDisplayMessagesForChat(chat))
                    Messages.Add(new ChatMessageViewModel(msg));

                CurrentChat = chat;
                chat.HasUnreadMessages = false; // Clear unread when switching to this chat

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
        if (_activeSession is null) return;
        try
        {
            var (exists, content) = await _copilotService.ReadSessionPlanAsync(_activeSession);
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
    private string ResolveSkillMarkdown(SkillReference skill)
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
        WorkspaceCategory = WorkspaceCategory.All;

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

    internal void OnByokConfigurationChanged()
    {
        foreach (var chatId in _sessionCache.Keys.ToArray())
            if (_runtimeStates.TryGetValue(chatId, out var runtime) && runtime.Chat is { } chat)
                InvalidateChangedByokSession(chat, runtime);
    }

    private bool InvalidateChangedByokSession(Chat chat, ChatRuntimeState runtime)
    {
        if (runtime.ByokSessionCatalog is not { } catalog
            || !ByokConfigHelper.SessionEndpointModelsChanged(_dataStore.Data.Settings, catalog.EndpointId, catalog.Models))
            return false;

        InvalidateSessionConfiguration(chat);
        return true;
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

        if (chat.CopilotSessionId is null)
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
        if (!_sessionCache.ContainsKey(chat.Id))
            return;
        InvalidateSessionConfiguration(chat);
        ApplyPoliciesToLiveSession(chat);
    }

    /// <summary>Discards the current chat's session so a fresh one is created on the next message.</summary>
    private void InvalidateCurrentSession()
    {
        if (CurrentChat is null) return;
        InvalidateChatSession(CurrentChat);
    }

    private void InvalidateChatSession(Chat chat)
    {
        var chatId = chat.Id;

        _pendingSessionReconfigurations.Remove(chatId);
        CancelPendingQuestions(chat);
        ReleaseSessionResources(chatId, cancelActiveRequest: true);
        RemoveSuggestionTracking(chatId);
        chat.CopilotSessionId = null;
        chat.SessionProviderSignature = null;
        ResetContextForSessionInvalidation(chat);
        _dataStore.MarkChatChanged(chat);
        if (CurrentChat?.Id == chatId)
            _activeSession = null;
    }

    private void ScheduleStoredSessionRecovery(Chat chat, IReadOnlyList<ChatMessage> retainedContext)
    {
        // A canceled pre-send recovery can leave user bubbles after the saved error.
        var retainedTail = retainedContext.LastOrDefault(static message => message.Role != "user");
        if (retainedTail is { Role: "error" }
            && CopilotService.ClassifyPersistedSendFailure(
                retainedTail.FailureDisposition, retainedTail.Content).RequiresSessionRebuild)
        {
            _pendingSessionInvalidations.Add(chat.Id);
        }
    }

    private bool ConsumePendingSessionInvalidation(Chat chat)
    {
        if (_pendingSessionInvalidations.Remove(chat.Id))
        {
            _pendingSessionReconfigurations.Remove(chat.Id);
            if (CurrentChat?.Id == chat.Id)
            {
                InvalidateCurrentSession();
            }
            else if (!string.IsNullOrWhiteSpace(chat.CopilotSessionId))
            {
                CancelPendingQuestions(chat);
                ReleaseSessionResources(chat.Id, cancelActiveRequest: true);
                RemoveSuggestionTracking(chat.Id);
                chat.CopilotSessionId = null;
                chat.SessionProviderSignature = null;
                ResetContextForSessionInvalidation(chat);
                _dataStore.MarkChatChanged(chat);
            }

            return true;
        }

        if (!_pendingSessionReconfigurations.Remove(chat.Id))
            return false;

        ReconfigureSession(chat);
        return true;
    }

    private bool HasPendingSessionRefresh(Guid chatId)
        => _pendingSessionInvalidations.Contains(chatId)
           || _pendingSessionReconfigurations.Contains(chatId);

    private bool HasActiveSessionConfigurationConflict(Chat chat, string? requestedProviderSignature)
        => IsChatRuntimeActive(chat.Id)
           && (_pendingSessionInvalidations.Contains(chat.Id)
               || (_pendingSessionReconfigurations.Contains(chat.Id) && IsAssistantBusy(chat.Id))
               || (chat.CopilotSessionId is not null
                   && !string.Equals(chat.SessionProviderSignature, requestedProviderSignature, StringComparison.Ordinal)));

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
           || HasLiveWaitingSends(chatId);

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

    internal ExternalSendReservation? TryReserveExternalSend(Guid chatId, bool isEditedResend = false)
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
                isEditedResend);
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
        bool IsEditedResend);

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
        if (IsModelBlockedByByokOnlyFlag(bgModel, targetChat))
        {
            throw new ByokOnlyRequestBlockedException(
                Loc.Jobs_ByokOnlyBlocked);
        }

            var prompt = BuildBackgroundJobPrompt(job, triggerContext);
            return SendExternalMessageAsync(
                targetChat,
                prompt,
                $"Lumi Job - {job.Name}",
                cancellationToken,
                validateBeforeSend: validateDelivery);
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
                ChatRunOptions runOptions = ChatRunOptions.None)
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
                        runOptions: runOptions).ConfigureAwait(true);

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

            public async Task SendExternalMessageAsync(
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
            Action? onTurnStarted = null)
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
        var modelRoute = ResolveModelRouteForChat(
            requestedModel,
            targetChat,
            allowLegacyByWireId: !hasModelOverride);
        if (modelRoute.IsInvalidByok)
            throw new InvalidOperationException(Loc.Byok_Error_StaleModel);
        if (_dataStore.Data.Settings.UseBYOKOnly && !modelRoute.IsByok)
            throw new ByokOnlyRequestBlockedException(Loc.Byok_Error_ByokOnly);
        if ((runOptions & ChatRunOptions.Research) != 0
            && ResearchUnavailableReason(modelRoute.SelectionToken) is { } researchReason)
            throw new InvalidOperationException(researchReason);

        var requestedProviderSignature = ByokConfigHelper.BuildProviderSignature(modelRoute.Provider, modelRoute.ByokModel);
        var mustDeferSessionRefresh = HasActiveSessionConfigurationConflict(targetChat, requestedProviderSignature);
        if (!mustDeferSessionRefresh && targetChat.CopilotSessionId is not null
            && !string.Equals(
                targetChat.SessionProviderSignature,
                requestedProviderSignature,
                StringComparison.Ordinal))
        {
            DetachPersistedSession(targetChat);
        }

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

        if (!mustDeferSessionRefresh && !_copilotService.IsConnected)
            await _copilotService.ConnectAsync(cancellationToken);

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
        // Jobs and other chats drive this turn; a message from the phone is still the user.
        if (remoteDeviceId is null)
            MarkTurnUnattended(targetChat.Id);
        else
            MarkTurnAttended(targetChat.Id);
        // As in SendMessage: the saved suggestions answered the reply this message moves past.
        ClearPersistedSuggestions(targetChat);
        var userMsg = new ChatMessage
        {
            Role = "user",
            Content = prompt,
            Author = author,
            RemoteRequestId = remoteRequestId,
            InteractionReceipt = interactionReceipt,
            HasExternalModelSelection = hasModelOverride || hasEffortOverride,
            Model = hasModelOverride || hasEffortOverride ? modelRoute.SelectionToken : null,
            ReasoningEffort = hasModelOverride || hasEffortOverride
                ? ResolveReasoningEffortForModel(targetChat.LastReasoningEffortUsed, modelRoute.SelectionToken)
                : null,
            ContextWindowTier = hasModelOverride || hasEffortOverride
                ? ResolveSelectedContextWindowTierForChat(targetChat, modelRoute.SelectionToken)
                : null,
            ActiveSkills = BuildSkillReferences(targetChat.ActiveSkillIds, targetChat.ActiveExternalSkillNames),
            RunOptions = runOptions
        };

        var previousDraftRunOptions = targetChat.DraftRunOptions;
        var clearedDraftRunOptions = remoteDeviceId is not null
            && runOptions != ChatRunOptions.None && previousDraftRunOptions == runOptions;
        if (clearedDraftRunOptions)
            targetChat.DraftRunOptions = ChatRunOptions.None;

        targetChat.Messages.Add(userMsg);
        if (CurrentChat?.Id == targetChat.Id)
        {
            Messages.Add(new ChatMessageViewModel(userMsg));
            if (clearedDraftRunOptions && !IsEditingMessage)
                OnPropertyChanged(nameof(ComposerRunOptions));
            ScrollToEndRequested?.Invoke();
        }

        TryPrepareFirstExternalMessageTitle(targetChat, prompt);

        // A background surface holds the target chat as its CurrentChat without being on screen, so
        // unread state follows what the user can actually see, not what this surface has loaded.
        if (!IsChatOnScreen(targetChat.Id))
            targetChat.HasUnreadMessages = true;

        if (remoteDeviceId is { Length: > 0 } && remoteRequestId is { Length: > 0 })
        {
            var previousDeviceId = targetChat.LastRemoteDeviceId;
            var previousRequestId = targetChat.LastRemoteRequestId;
            var previousUpdatedAt = targetChat.UpdatedAt;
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
                targetChat.LastRemoteDeviceId = previousDeviceId;
                targetChat.LastRemoteRequestId = previousRequestId;
                targetChat.UpdatedAt = previousUpdatedAt;
                if (clearedDraftRunOptions && targetChat.DraftRunOptions == ChatRunOptions.None)
                    targetChat.DraftRunOptions = previousDraftRunOptions;
                targetChat.Messages.Remove(userMsg);
                if (CurrentChat?.Id == targetChat.Id)
                {
                    var visible = Messages.FirstOrDefault(item => ReferenceEquals(item.Message, userMsg));
                    if (visible is not null)
                        Messages.Remove(visible);
                    if (clearedDraftRunOptions && !IsEditingMessage)
                        OnPropertyChanged(nameof(ComposerRunOptions));
                }
                throw;
            }
        }
        else
        {
            QueueSaveChat(targetChat, saveIndex: true, touchIndex: true);
        }
        ChatUpdated?.Invoke();

        // Configuration may have changed while the receipt was persisted. Keep that accepted
        // message in the existing queue instead of replacing a session that still owns work.
        if (HasActiveSessionConfigurationConflict(targetChat, requestedProviderSignature))
        {
            userMsg.SteerDelivery = MessageSteerState.Queued;
            if (ResolveQueuedViewModel(userMsg) is { } queuedViewModel)
                queuedViewModel.SteerState = MessageSteerState.Queued;
            QueueBusySendPrompt(targetChat.Id, prompt, userMsg);
            onAccepted?.Invoke();
            return;
        }

        if (!_copilotService.IsConnected)
            await _copilotService.ConnectAsync(cancellationToken);

        CancellationTokenSource? cts = null;
        MessageOptions? sendOptions = null;
        CopilotSession? sendSession = null;
        var retainedContext = targetChat.Messages.Take(Math.Max(targetChat.Messages.Count - 1, 0)).ToList();
        var promptAdditions = BuildSendPromptAdditions(
            consumePendingSkillInjections: false,
            targetChat);
        var skillDirectives = string.Empty;
        var localUserMessageCount = 0;
        var localAssistantMessageCount = 0;

        try
        {
            var chatId = targetChat.Id;
            // Admission reserved a ready assistant. A background continuation may start during the
            // preparation awaits; enqueue the new prompt without cancelling that session's work.
            _ctsSources.Remove(chatId);

            var runtime = GetOrCreateRuntimeState(chatId);
            var needsSessionSetup = NeedsSessionSetup(targetChat);
            ScheduleStoredSessionRecovery(targetChat, retainedContext);
            if (ConsumePendingSessionInvalidation(targetChat))
                needsSessionSetup = true;

            BeginChatLifecycleTurn(targetChat);
            BeginInteractionReceiptTurn(runtime, userMsg);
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
                var previousSessionId = targetChat.CopilotSessionId;
                var ok = await EnsureSessionAsync(
                    targetChat,
                    cts.Token,
                    allowCreateFallback: true);
                if (!ok)
                    throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);

                needsReplayPrompt = ShouldReplayTranscriptAfterSessionReset(
                    chatWasCreatedThisTurn: false,
                    previousSessionId,
                    targetChat.CopilotSessionId,
                    CountRetainedMessages(targetChat, retainedContext));

                // A replacement session holds none of this chat's earlier skill loads, so the
                // selection persisted on the chat has to be activated again for this turn.
                sessionLostSkillLoads = !string.Equals(
                    previousSessionId,
                    targetChat.CopilotSessionId,
                    StringComparison.Ordinal);

                _ = RefreshQuotaAsync();
            }

            sendSession = _sessionCache.TryGetValue(chatId, out var sessionForChat)
                ? sessionForChat
                : _activeSession;
            if (sendSession is null)
                throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);
            RestoreDisplayedSessionFromCache();

            // Setup may have normalized the saved effort against an older composer selection.
            if (hasEffortOverride)
                targetChat.LastReasoningEffortUsed = reasoningEffortOverride!.Trim();

            // Background/orchestrated turns carry the skill selection persisted on the chat, not the
            // live composer state — the target chat is usually not the displayed one.
            skillDirectives = sessionLostSkillLoads
                ? await ActivateExternalSkillsAsync(
                    sendSession,
                    targetChat,
                    targetChat.ActiveExternalSkillNames,
                    cts.Token)
                : string.Empty;
            var chatRuntime = GetOrCreateRuntimeState(targetChat.Id);
            chatRuntime.ActivePromptBudgetRetry = null;
            string basePrompt;
            if (needsReplayPrompt)
            {
                var fullRetained = await WithStoredHistoryAsync(targetChat, retainedContext, cts.Token);
                basePrompt = BuildBudgetedReplayPrompt(
                    targetChat,
                    fullRetained,
                    prompt,
                    wasEdited: false,
                    skillDirectives,
                    promptAdditions,
                    out var replayBudgetTokens);
                chatRuntime.ActivePromptBudgetRetry = new PromptBudgetRetryState(
                    fullRetained,
                    prompt,
                    WasEdited: false,
                    promptAdditions,
                    Attachments: null,
                    ExternalSkillNames: new List<string>(targetChat.ActiveExternalSkillNames),
                    RunOptions: runOptions,
                    LastReplayBudgetTokens: replayBudgetTokens,
                    PreserveMcpSelection: false,
                    UseStoredModelOptions: hasModelOverride || hasEffortOverride,
                    IsExternalSend: true);
            }
            else
            {
                basePrompt = prompt;
            }
            sendOptions = new MessageOptions { Prompt = skillDirectives + basePrompt + promptAdditions };
            localUserMessageCount = _dataStore.CountUserMessages(targetChat);
            localAssistantMessageCount = CountCompletedAssistantMessages(targetChat);

            var expectedSessionUserMessageCount = await CaptureExpectedSessionUserMessageCountAsync(
                sendSession,
                localUserMessageCount,
                cts.Token,
                verifyWithLiveEvents: false);
            // Apply the BYOK model's per-minute request limit (if configured) before this turn
            // consumes a network slot. No-op for non-BYOK models or models without a limit, so
            // existing chats are unaffected. Retries below reuse this turn's slot.
            await AcquireByokRateSlotAsync(targetChat, cts.Token);
            PreparePendingTurnTracking(targetChat, expectedSessionUserMessageCount, localAssistantMessageCount);
            await SendPauseAwareAsync(targetChat, sendSession, sendOptions, cts.Token,
                useStoredModelOptions: hasModelOverride || hasEffortOverride, validateBeforeSubmit: validateBeforeSend,
                runOptions: runOptions);
        }
        catch (Exception ex) when (IsSessionNotFoundError(ex) && cts is not null && sendOptions is not null)
        {
            try
            {
                var previousSessionId = targetChat.CopilotSessionId;
                InvalidateLocalSessionCache(targetChat);
                var ok = await EnsureSessionAsync(targetChat, cts.Token, allowCreateFallback: true);
                if (!ok)
                    throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);

                sendSession = _sessionCache.TryGetValue(targetChat.Id, out var sessionForChat)
                    ? sessionForChat
                    : _activeSession!;
                RestoreDisplayedSessionFromCache();
                if (!string.Equals(previousSessionId, sendSession.SessionId, StringComparison.Ordinal))
                {
                    // Only a replacement needs text replay; a resumed session keeps the original send.
                    skillDirectives = await ActivateExternalSkillsAsync(
                        sendSession,
                        targetChat,
                        targetChat.ActiveExternalSkillNames,
                        cts.Token);
                    var fullRetained = await WithStoredHistoryAsync(targetChat, retainedContext, cts.Token);
                    var replayPrompt = BuildBudgetedReplayPrompt(
                        targetChat,
                        fullRetained,
                        prompt,
                        wasEdited: false,
                        skillDirectives,
                        promptAdditions,
                        out var replayBudgetTokens);
                    GetOrCreateRuntimeState(targetChat.Id).ActivePromptBudgetRetry = new PromptBudgetRetryState(
                        fullRetained,
                        prompt,
                        WasEdited: false,
                        promptAdditions,
                        Attachments: null,
                        ExternalSkillNames: new List<string>(targetChat.ActiveExternalSkillNames),
                        RunOptions: runOptions,
                        LastReplayBudgetTokens: replayBudgetTokens,
                        PreserveMcpSelection: false,
                        UseStoredModelOptions: hasModelOverride || hasEffortOverride,
                        IsExternalSend: true);
                    sendOptions.Prompt = skillDirectives + replayPrompt + promptAdditions;
                }
                var expectedSessionUserMessageCount = await CaptureExpectedSessionUserMessageCountAsync(
                    sendSession,
                    localUserMessageCount,
                    cts.Token,
                    verifyWithLiveEvents: true);
                if (hasEffortOverride)
                    targetChat.LastReasoningEffortUsed = reasoningEffortOverride!.Trim();
                PreparePendingTurnTracking(targetChat, expectedSessionUserMessageCount, localAssistantMessageCount);
                await SendPauseAwareAsync(targetChat, sendSession, sendOptions, cts.Token,
                    useStoredModelOptions: hasModelOverride || hasEffortOverride, validateBeforeSubmit: validateBeforeSend,
                    runOptions: runOptions);
            }
            catch (BackgroundJobDeliveryInvalidatedException)
            {
                RemoveUnsentExternalMessage(targetChat, userMsg);
                throw;
            }
            catch (Exception retryEx)
            {
                ClearPendingTurnTracking(targetChat.Id);
                if (HandleSendError(retryEx, cts.IsCancellationRequested, chat: targetChat))
                    return;
                throw;
            }
        }
        catch (BackgroundJobDeliveryInvalidatedException)
        {
            RemoveUnsentExternalMessage(targetChat, userMsg);
            throw;
        }
        catch (Exception ex) when (sendOptions is not null && IsCopilotTransportError(ex))
        {
            var recovery = await TryRecoverTransportSendAsync(
                targetChat, sendOptions, useStoredModelOptions: hasModelOverride || hasEffortOverride,
                validateBeforeSubmit: validateBeforeSend, runOptions: runOptions);
            RestoreDisplayedSessionFromCache();
            if (recovery.Recovered)
                return;

            ClearPendingTurnTracking(targetChat.Id);
            if (HandleSendError(ex, cts?.IsCancellationRequested == true, recovery.FailureMessage, chat: targetChat))
                return;
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ClearPendingTurnTracking(targetChat.Id);
            var runtime = GetOrCreateRuntimeState(targetChat.Id);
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
            if (HandleSendError(ex, cts.IsCancellationRequested, chat: targetChat))
                return;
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

    internal static string BuildBackgroundJobPrompt(BackgroundJob job, string triggerContext)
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

        builder.Append("\n\nRespond as Lumi in this chat. Be concise, explain what changed or what you found, and mention what you will keep watching if the job remains enabled.");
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
        // So do the chats it brought in.
        ReplaceReferencedChats(userMessage.ReferencedChats);
        ReplacePendingAttachments(userMessage.Attachments);
        ReplaceActiveSkillsFromMessage(userMessage, syncToChat: false);
        ApplyMessageAgentSelection(userMessage, syncToChatAndSession: false);
        ApplyMessageModelSelection(userMessage);
        ApplyMessageMcpSelection(userMessage, syncToChat: false);
        OfferEditFileRewind(CurrentChat, userMessage);

        FocusComposerAtEndRequested?.Invoke();
    }

    private void UpdateUserMessageEditState()
    {
        var editing = IsEditingMessage ? _editingUserMessage : null;
        foreach (var userItem in TranscriptTurns
                     .SelectMany(static turn => turn.Items)
                     .OfType<UserMessageItem>())
        {
            userItem.UpdateEditState(editing?.Id, IsBusy);
        }

        MarkTurnsReplacedByEdit(TranscriptTurns, editing);
    }

    /// <summary>
    /// Marks the turns that sending an edit of <paramref name="edited"/> would replace: every turn after its
    /// own, since each user message starts a turn of its own. Its turn is found by the message or, while its
    /// older exchange shows only a placeholder, by where that exchange starts in storage. With no edit, none.
    /// </summary>
    internal static void MarkTurnsReplacedByEdit(IEnumerable<TranscriptTurn> turns, ChatMessage? edited)
    {
        var replaced = false;
        foreach (var turn in turns)
        {
            turn.IsReplacedByEdit = replaced;
            if (!replaced && edited is not null && StartsWith(turn, edited))
                replaced = true;
        }

        static bool StartsWith(TranscriptTurn turn, ChatMessage message)
            => turn.Items.Any(item => item is UserMessageItem user && user.Message.Id == message.Id)
               || (message.StorageSeq > 0
                   && TranscriptHistory.IsPlaceholder(turn)
                   && turn.HistorySegment is TranscriptHistorySegment segment
                   && segment.StartSeq == message.StorageSeq);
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

        if (string.IsNullOrWhiteSpace(PromptText))
            return;

        // The files the bar offers as the edit is sent; an offer that only appears later isn't taken. Ending the
        // edit below stops a read of them still running before it can resume the chat's session, and a read that
        // already resumed it is a pending release, which the resend waits for.
        var restoreFiles = EditFileRewind is { IsChosen: true } offer ? offer.Preview : null;

        var prompt = PromptText.Trim();
        var selectedReasoningEffort = GetPersistedReasoningEffortPreference();
        var attachments = TakePendingAttachments() ?? [];
        var originalModelPrompt = ComposeModelPrompt(userMessage.Content, userMessage);
        var edited = EditTargetFor(CurrentChat, userMessage);

        edited.Content = prompt;
        edited.Attachments = attachments
            .OfType<AttachmentFile>()
            .Select(static attachment => attachment.Path)
            .ToList();
        // The composer's reply (kept, changed, or dismissed while editing) becomes the edited turn's reply.
        edited.ReplyTo = PendingReply;
        // Likewise the chats it brings in and its Strategy chips.
        edited.ReferencedChats = TakeReferencedChats();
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
            restoreFiles: restoreFiles,
            originalEditedPrompt: originalModelPrompt);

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

    private (List<Guid> SkillIds, List<string> ExternalSkillNames) ResolveSkillSelectionsFromReferences(
        IEnumerable<SkillReference> skillReferences)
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
            capabilities ??= GetCapabilities();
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
        IEnumerable<Attachment>? attachments)
    {
        var materialized = attachments?.ToList();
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
        if (!await FinishVoiceBeforeSendAsync())
            return;
        var prompt = PromptText?.Trim();
        if (string.IsNullOrWhiteSpace(prompt))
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

        // Queue the draft, then stop. StopGeneration marks the runtime terminal, clears pending-turn
        // tracking, and drains the queue via SendMessageCore as a fresh (non-steered) turn. The queue
        // entry captures the current attachment paths, so later composer attachments stay independent.
        var chatId = chat.Id;
        if (BlockComposerResearchForModel(chat, DraftRunOptions, ResolveSelectedModelForChat(chat)))
            return;
        QueueBusySendPrompt(chatId, prompt, runOptions: TakeDraftRunOptions());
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
        bool isSilentRetry = false)
    {
        if (string.IsNullOrWhiteSpace(promptText))
            return;

        if (CurrentChat is { } queuedChat)
            RestoreQueuedExternalModelSelection(queuedChat, queuedMessage);

        var prompt = promptText.Trim();
        var guardChat = CurrentChat;
        var selectedModelForSend = guardChat is not null
            ? ResolveSelectedModelForChat(guardChat)
            : SelectedModel;
        if (BlockSendForByokOnly(guardChat, selectedModelForSend, prompt, consumeComposerPrompt)
            || BlockSendWhileMyLumiIsOff(guardChat, prompt, consumeComposerPrompt, queuedMessage))
            return;
        var runOptions = queuedMessage?.RunOptions
            ?? (consumeComposerPrompt ? DraftRunOptions : ChatRunOptions.None);
        if (BlockComposerResearchForModel(guardChat, runOptions, selectedModelForSend))
        {
            if (guardChat is not null && queuedMessage is not null)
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
            && IsChatRuntimeActive(activeChat.Id)
            && (!CanStartTurnOnReadySession(activeChat)
                || (queuedMessage is null && _queuedBusySendPrompts.ContainsKey(activeChat.Id))))
        {
            if (isSilentRetry)
                return;
            if (runOptions != ChatRunOptions.None)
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

        if (!_copilotService.IsConnected)
        {
            StatusText = Loc.Status_NotConnected;
            try { await _copilotService.ConnectAsync(); }
            catch
            {
                StatusText = Loc.Status_CheckAccess;
                if (queuedMessage is not null)
                {
                    // Nothing was sent and no session event will follow, so resolve the whole queue —
                    // otherwise later entries sit on "Queued…" with nothing to release them.
                    MarkQueuedBusySendFailed(queuedMessage);
                    if (CurrentChat is not null)
                        FailQueuedBusySends(CurrentChat.Id);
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

        if (consumeComposerPrompt && runOptions != ChatRunOptions.None && CurrentChat?.Id != guardChat?.Id)
            return;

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
            ? TakeReferencedChats()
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
        if (consumeComposerPrompt && !createdChat)
            SetDraftRunOptions(ChatRunOptions.None);
        MarkTurnAttended(targetChat.Id);
        ClearPersistedSuggestions(targetChat);
        targetChat.LastModelUsed = SelectedModel;
        ApplyResolvedModelSelectionToChat(targetChat, selectedReasoningEffort, selectedContextTier);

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
            userMsg.Model = SelectedModel;
            userMsg.ReasoningEffort = selectedReasoningEffort;
            userMsg.ContextWindowTier = selectedContextTier;
            if (attachments is { Count: > 0 })
                userMsg.Attachments = attachments.OfType<AttachmentFile>().Select(a => a.Path).ToList();

            if (ResolveQueuedViewModel(queuedMessage) is { } queuedViewModel)
                queuedViewModel.SteerState = MessageSteerState.None;
            else
                userMsg.SteerDelivery = MessageSteerState.None;

            QueueSaveChat(targetChat, saveIndex: true, touchIndex: true);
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

        BeginChatLifecycleTurn(targetChat);
        BeginInteractionReceiptTurn(GetOrCreateRuntimeState(targetChat.Id), userMsg);

        CancellationTokenSource? cts = null;
        MessageOptions? sendOptions = null;
        CopilotSession? sendSession = null;
        // Everything before the message being sent, which is supplied separately as the live prompt.
        // Derived from its position rather than "all but the last", because a reused queued bubble was
        // added earlier and other messages can sit after it.
        var retainedContext = targetChat.Messages
            .TakeWhile(message => !ReferenceEquals(message, userMsg))
            .ToList();
        // What the model receives for this message: the typed text, framed with its quote when it is a reply.
        var modelPrompt = ComposeModelPrompt(prompt, userMsg);
        var promptAdditions = BuildSendPromptAdditions(targetChat: targetChat);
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
            var needsSessionSetup = NeedsSessionSetup(targetChat);
            ScheduleStoredSessionRecovery(targetChat, retainedContext);
            if (ConsumePendingSessionInvalidation(targetChat))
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

            var needsReplayPrompt = false;
            var sessionLostSkillLoads = false;
            if (needsSessionSetup)
            {
                var previousSessionId = targetChat.CopilotSessionId;
                var ok = await EnsureSessionAsync(
                    targetChat, cts.Token, holdForConnectorSignIn: true, startingMessage: userMsg);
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

                needsReplayPrompt = ShouldReplayTranscriptAfterSessionReset(
                    createdChat,
                    previousSessionId,
                    targetChat.CopilotSessionId,
                    CountRetainedMessages(targetChat, retainedContext));

                // Skills are one-shot per session: a replacement session carries none of the loads
                // from earlier turns, so every still-selected skill has to be activated again rather
                // than only the ones queued since the last send.
                sessionLostSkillLoads = !string.Equals(
                    previousSessionId,
                    targetChat.CopilotSessionId,
                    StringComparison.Ordinal);

                // Agent is pre-selected via CreateSessionOptions.Agent in EnsureSessionAsync.
                // File-based Copilot agents are handled via system prompt injection.

                // Refresh quota in background
                _ = RefreshQuotaAsync();
            }

            // Capture the session that was set up for targetChat.
            // EnsureSessionAsync sets _activeSession, but it also awaits remote MCP servers, and the
            // user can switch chats during that wait — so take this chat's own cached session rather
            // than whatever _activeSession happens to point at now.
            sendSession = _sessionCache.TryGetValue(targetChat.Id, out var sessionForTargetChat)
                ? sessionForTargetChat
                : _activeSession!;
            RestoreDisplayedSessionFromCache();

            skillDirectives = await ActivateTurnExternalSkillsAsync(
                sendSession,
                targetChat,
                sessionLostSkillLoads,
                cts.Token);
            // The chats this message brings in travel with it, so a recovery replay keeps them too.
            modelPrompt += await BuildReferencedChatsContextAsync(userMsg, cts.Token);
            runtime.ActivePromptBudgetRetry = null;
            if (needsReplayPrompt)
            {
                var fullRetained = await WithStoredHistoryAsync(targetChat, retainedContext, cts.Token);
                basePrompt = BuildBudgetedReplayPrompt(
                    targetChat,
                    fullRetained,
                    modelPrompt,
                    wasEdited: false,
                    skillDirectives,
                    promptAdditions,
                    out var replayBudgetTokens,
                    modelId: userMsg?.Model ?? ResolveSelectedModelForChat(targetChat),
                    contextTier: selectedContextTier);
                runtime.ActivePromptBudgetRetry = new PromptBudgetRetryState(
                    fullRetained,
                    modelPrompt,
                    WasEdited: false,
                    promptAdditions,
                    Attachments: attachments,
                    ExternalSkillNames: new List<string>(targetChat.ActiveExternalSkillNames),
                    RunOptions: runOptions,
                    LastReplayBudgetTokens: replayBudgetTokens,
                    PreserveMcpSelection: false,
                    UseStoredModelOptions: false,
                    IsExternalSend: false);
            }
            else
            {
                basePrompt = modelPrompt;
            }
            sendOptions = new MessageOptions { Prompt = skillDirectives + basePrompt + promptAdditions };
            localUserMessageCount = _dataStore.CountUserMessages(targetChat);
            localAssistantMessageCount = CountCompletedAssistantMessages(targetChat);

            ApplyMessageAttachments(sendOptions, attachments);

            var expectedSessionUserMessageCount = await CaptureExpectedSessionUserMessageCountAsync(
                sendSession,
                localUserMessageCount,
                cts.Token,
                verifyWithLiveEvents: abortedPreviousTurn);
            // Apply the BYOK model's per-minute request limit (if configured) before this turn
            // consumes a network slot. No-op for non-BYOK models or models without a limit.
            await AcquireByokRateSlotAsync(targetChat, cts.Token);
            PreparePendingTurnTracking(
                targetChat,
                expectedSessionUserMessageCount,
                localAssistantMessageCount);
            // This turn-start send produces exactly one UserMessageEvent echo when the agent consumes the
            // prompt. Mark it so the steer-confirmation logic skips that first echo instead of mistaking it
            // for a steer being consumed (steers are only injected once the turn is already running).
            runtime.ExpectTurnStartUserEcho = true;
            await SendPauseAwareAsync(targetChat, sendSession, sendOptions, cts.Token, runOptions: runOptions);
            ClearPendingExternalSkillInjections();
        }
        catch (Exception ex) when (IsSessionNotFoundError(ex) && cts is not null && sendOptions is not null)
        {
            // Stale session cache — evict and resume
            try
            {
                StatusText = Loc.Status_Reconnecting;
                var previousSessionId = targetChat.CopilotSessionId;
                InvalidateLocalSessionCache(targetChat);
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
                sendSession = _sessionCache.TryGetValue(targetChat.Id, out var recoveredSessionForChat)
                    ? recoveredSessionForChat
                    : _activeSession!;
                RestoreDisplayedSessionFromCache();
                var sessionLostHistory = !string.Equals(
                    previousSessionId, sendSession.SessionId, StringComparison.Ordinal);
                // Pending activation may have failed on the stale handle even when its history survives.
                skillDirectives = await ActivateTurnExternalSkillsAsync(
                    sendSession, targetChat, sessionLostHistory, cts.Token);
                if (sessionLostHistory)
                {
                    var fullRetained = await WithStoredHistoryAsync(targetChat, retainedContext, cts.Token);
                    basePrompt = BuildBudgetedReplayPrompt(
                        targetChat,
                        fullRetained,
                        modelPrompt,
                        wasEdited: false,
                        skillDirectives,
                        promptAdditions,
                        out var replayBudgetTokens,
                        modelId: userMsg?.Model ?? ResolveSelectedModelForChat(targetChat),
                        contextTier: selectedContextTier);
                    GetOrCreateRuntimeState(targetChat.Id).ActivePromptBudgetRetry = new PromptBudgetRetryState(
                        fullRetained,
                        modelPrompt,
                        WasEdited: false,
                        promptAdditions,
                        Attachments: attachments,
                        ExternalSkillNames: new List<string>(targetChat.ActiveExternalSkillNames),
                        RunOptions: runOptions,
                        LastReplayBudgetTokens: replayBudgetTokens,
                        PreserveMcpSelection: false,
                        UseStoredModelOptions: false,
                        IsExternalSend: false);
                }
                sendOptions.Prompt = skillDirectives + basePrompt + promptAdditions;
                var expectedSessionUserMessageCount = await CaptureExpectedSessionUserMessageCountAsync(
                    sendSession,
                    localUserMessageCount,
                    cts.Token,
                    verifyWithLiveEvents: true);
                PreparePendingTurnTracking(
                    targetChat,
                    expectedSessionUserMessageCount,
                    localAssistantMessageCount);
                // Recovery replay is also a turn-start send: expect (and skip) its one turn-start echo.
                // `runtime` is scoped to the try above, so re-fetch the same cached per-chat state here.
                GetOrCreateRuntimeState(targetChat.Id).ExpectTurnStartUserEcho = true;
                await SendPauseAwareAsync(targetChat, sendSession, sendOptions, cts.Token, runOptions: runOptions);
                ClearPendingExternalSkillInjections();
            }
            catch (Exception retryEx)
            {
                if (IsCopilotTransportError(retryEx))
                {
                    var recovery = await TryRecoverTransportSendAsync(targetChat, sendOptions, runOptions: runOptions);
                    RestoreDisplayedSessionFromCache();
                    if (recovery.Recovered)
                        return;

                    ClearPendingTurnTracking(targetChat.Id);
                    HandleSendError(retryEx, cts.IsCancellationRequested, recovery.FailureMessage, chat: targetChat);
                    return;
                }

                ClearPendingTurnTracking(targetChat.Id);
                HandleSendError(
                    retryEx,
                    cts.IsCancellationRequested,
                    IsCopilotTransportError(retryEx) ? Loc.Status_ConnectionRecoveryFailed : null,
                    chat: targetChat);
            }
        }
        catch (Exception ex) when (sendOptions is not null && IsCopilotTransportError(ex))
        {
            var recovery = await TryRecoverTransportSendAsync(targetChat, sendOptions, runOptions: runOptions);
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

    private async Task<bool> TryReconnectCopilotAsync(CancellationToken ct)
    {
        try
        {
            await _copilotService.ForceReconnectAsync(ct);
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

        if (!_copilotService.IsConnected)
        {
            try { await _copilotService.ConnectAsync(); }
            catch { StatusText = Loc.Status_CheckAccess; return; }
        }

        if (CurrentChat?.Id == chat.Id && !IsEditingMessage && !IsPreparingEditedResend)
        {
            try
            {
                await SendMessageCore("Try again", consumeComposerPrompt: false, isSilentRetry: true);
            }
            catch (Exception ex)
            {
                HandleSendError(ex, wasCancelledByUser: false, chat: chat);
            }
        }
    }

    private async Task<(CancellationTokenSource? TurnCts, string? FailureMessage)> TryRecoverTransportConnectionAsync(Chat chat)
    {
        try
        {
            using var reconnectCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var runtime = GetOrCreateRuntimeState(chat.Id);
            MarkRuntimeActive(runtime, Loc.Status_Reconnecting, isStreaming: false);
            if (CurrentChat?.Id == chat.Id)
                ApplyDisplayedRuntimeState(runtime);

            if (!await TryReconnectCopilotAsync(reconnectCts.Token))
                return (null, Loc.Status_ConnectionRecoveryFailed);

            if (!await EnsureSessionAsync(chat, reconnectCts.Token, allowCreateFallback: false))
                return (null, Loc.Status_OriginalSessionUnavailable);

            var recoveredTurnCts = new CancellationTokenSource();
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
        bool useStoredModelOptions = false,
        Action? validateBeforeSubmit = null,
        ChatRunOptions runOptions = ChatRunOptions.None)
    {
        var pendingRuntime = GetOrCreateRuntimeState(chat.Id);
        int pendingSessionUserMessageCount;
        int pendingAssistantCount;
        lock (pendingRuntime)
        {
            pendingSessionUserMessageCount = pendingRuntime.PendingSessionUserMessageCount;
            pendingAssistantCount = pendingRuntime.PendingAssistantMessageCount;
        }

        var (recoveredTurnCts, failureMessage) = await TryRecoverTransportConnectionAsync(chat);
        // Use the session from cache — _activeSession may have been restored to the displayed chat
        if (recoveredTurnCts is null || !_sessionCache.TryGetValue(chat.Id, out var recoveredSession))
            return (false, failureMessage ?? Loc.Status_ConnectionRecoveryFailed);
        RestoreDisplayedSessionFromCache();

        var recoveredAnalysis = await AnalyzePendingTurnRecoveryAsync(
            recoveredSession,
            pendingSessionUserMessageCount,
            recoveredTurnCts.Token);
        if (!recoveredAnalysis.UserMessageObserved)
        {
            MarkRuntimeActive(pendingRuntime, Loc.Status_ConnectionRecoveredRetry);
            if (CurrentChat?.Id == chat.Id)
                ApplyDisplayedRuntimeState(pendingRuntime);

            var expectedSessionUserMessageCount = await CaptureExpectedSessionUserMessageCountAsync(
                recoveredSession,
                pendingSessionUserMessageCount,
                recoveredTurnCts.Token,
                verifyWithLiveEvents: true);
            SetPendingSessionUserMessageCount(chat.Id, expectedSessionUserMessageCount);
            await SendPauseAwareAsync(chat, recoveredSession, sendOptions.Clone(), recoveredTurnCts.Token,
                useStoredModelOptions: useStoredModelOptions, validateBeforeSubmit: validateBeforeSubmit, runOptions: runOptions);
            return (true, null);
        }

        if (await ApplyRecoveredTurnStateAsync(chat, recoveredAnalysis))
        {
            return (true, null);
        }

        if (recoveredAnalysis.ActiveToolCount > 0)
        {
            SchedulePostToolReconciliation(chat.Id, treatCompletedTurnAsIdle: true);
            return (true, null);
        }

        if (recoveredAnalysis.ActiveToolCount == 0
            && CountCompletedAssistantMessages(chat) > pendingAssistantCount)
        {
            await FinalizeRecoveredAssistantMessagesAsync(chat);
            return (true, null);
        }

        var recoveredByWaiting = await WaitForRecoveredTurnAsync(
            recoveredSession,
            chat,
            pendingSessionUserMessageCount,
            pendingAssistantCount,
            recoveredTurnCts.Token);
        return (recoveredByWaiting, recoveredByWaiting ? null : Loc.Status_ConnectionRecoveryFailed);
    }

    /// <summary>Restores <see cref="_activeSession"/> from the displayed chat's authoritative cache
    /// entry. This also repairs a temporarily cleared display pointer without resuming the session.</summary>
    private void RestoreDisplayedSessionFromCache()
    {
        if (CurrentChat is not null && _sessionCache.TryGetValue(CurrentChat.Id, out var displayedSession))
        {
            _activeSession = displayedSession;
            _activeSessionProviderSignature = _sessionProviderSignatures.GetValueOrDefault(CurrentChat.Id);
        }
        else
        {
            ClearActiveSessionState();
        }
    }

    private int CountCompletedAssistantMessages(Chat chat)
        => _dataStore.CountAnsweredAssistantMessages(chat);

    /// <summary>
    /// The conversation before a send for a replacement session: the chat's stored history followed by
    /// <paramref name="tailContext"/>, the part of the live tail before the message being sent.
    /// </summary>
    private async Task<List<ChatMessage>> WithStoredHistoryAsync(Chat chat, List<ChatMessage> tailContext, CancellationToken ct)
    {
        var history = await _dataStore.ReadHistoryConversationAsync(chat, ct);
        if (history.Count == 0)
            return tailContext;
        history.AddRange(tailContext);
        return history;
    }

    /// <summary>Messages before the one being sent, counting the chat's stored history.</summary>
    private int CountRetainedMessages(Chat chat, List<ChatMessage> tailContext)
        => tailContext.Count + _dataStore.GetTranscriptWindow(chat).HistoryCount;

    private async Task<int> CaptureExpectedSessionUserMessageCountAsync(
        CopilotSession session,
        int fallbackExpectedSessionUserMessageCount,
        CancellationToken ct,
        bool verifyWithLiveEvents)
    {
        var observedSessionUserMessageCount = 0;
        var foundObservedCount = false;

        var persistedUserMessageCount = await PendingTurnRecoveryAnalyzer.TryCountSessionUserMessagesAsync(
            session.SessionId,
            ct);
        if (persistedUserMessageCount.HasValue)
        {
            observedSessionUserMessageCount = persistedUserMessageCount.Value;
            foundObservedCount = true;
        }

        // An idle session's persisted log is the authoritative session-local ordinal and avoids
        // retransferring/deserializing the entire history through GetEventsAsync. Recovery retries
        // and sends that just aborted an active turn still request the live cross-check because
        // persistence can lag after the server has already accepted a user message.
        if (foundObservedCount && !verifyWithLiveEvents)
            return observedSessionUserMessageCount + 1;

        var liveEvents = await TryGetSessionEventsAsync(session, ct);
        if (liveEvents is not null)
        {
            var liveUserMessageCount = PendingTurnRecoveryAnalyzer.CountUserMessages(liveEvents);
            if (!foundObservedCount || liveUserMessageCount > observedSessionUserMessageCount)
            {
                observedSessionUserMessageCount = liveUserMessageCount;
                foundObservedCount = true;
            }
        }

        return foundObservedCount
            ? observedSessionUserMessageCount + 1
            : Math.Max(1, fallbackExpectedSessionUserMessageCount);
    }

    private bool WasCancelledByUser(Guid? chatId)
        => chatId.HasValue && _ctsSources.GetValueOrDefault(chatId.Value)?.IsCancellationRequested == true;

    private bool CanStartTurnOnReadySession(Chat chat)
        => !chat.IsPaused
           && !IsAssistantBusy(chat.Id)
           && (!_runtimeStates.TryGetValue(chat.Id, out var runtime) || !runtime.IsStopping)
           && !HasPendingQuestion(chat.Id)
           && _sessionCache.TryGetValue(chat.Id, out var session)
           && IsCachedSessionProviderConsistentWithSelection(chat.Id, session);

    /// <summary>
    /// The per-chat cache, not <see cref="_activeSession"/>, determines whether a session must be
    /// created or resumed. The active pointer is presentation state and may be temporarily cleared
    /// even while the chat still owns a valid cached session.
    /// </summary>
    private bool NeedsSessionSetup(Chat chat)
    {
        if (string.IsNullOrWhiteSpace(chat.CopilotSessionId)
            || !_sessionCache.TryGetValue(chat.Id, out var cachedSession))
        {
            return true;
        }

        try
        {
            return !string.Equals(
                cachedSession.SessionId,
                chat.CopilotSessionId,
                StringComparison.Ordinal)
                || !IsCachedSessionProviderConsistentWithSelection(chat.Id, cachedSession);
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
        if (!_sessionCache.TryGetValue(chatId, out var session))
        {
            if (string.IsNullOrWhiteSpace(chat.CopilotSessionId))
                return false;

            var resumed = await EnsureSessionAsync(
                chat,
                cancellationToken,
                allowCreateFallback: false);
            if (!resumed || !_sessionCache.TryGetValue(chatId, out session))
            {
                throw new InvalidOperationException(
                    Loc.Status_OriginalSessionUnavailable);
            }
        }

        SetManualStopRequested(chatId, true);
#pragma warning disable GHCP001
        var result = await session.Rpc.AbortAsync(cancellationToken: cancellationToken);
        if (!result.Success)
            throw new InvalidOperationException(result.Error ?? Loc.Status_StopRejected);
#pragma warning restore GHCP001

        return true;
    }

    /// <summary>Returns a cached session only when it is still usable on the current CLI connection.</summary>
    private async Task<CopilotSession?> TryGetReusableCachedSessionAsync(Chat chat, CancellationToken ct)
    {
        if (!_sessionCache.TryGetValue(chat.Id, out var cachedSession))
            return null;

        if (!await _copilotService.IsHealthyAsync(TimeSpan.FromSeconds(2)))
        {
            InvalidateLocalSessionCache(chat);
            return null;
        }

        try
        {
            await _copilotService.ReadSessionPlanAsync(cachedSession, ct);
            // Refresh the active-session provider signature from the cached entry so the next
            // mid-session model switch can detect when the cached session's endpoint no longer
            // matches the user's selected model.
            if (CurrentChat?.Id == chat.Id)
                _activeSessionProviderSignature = _sessionProviderSignatures.GetValueOrDefault(chat.Id);
            GetOrCreateRuntimeState(chat.Id).LastSessionActivityUtc = DateTimeOffset.UtcNow;
            return cachedSession;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsSessionNotFoundError(ex))
        {
            InvalidateLocalSessionCache(chat);
            return null;
        }
        catch (Exception ex) when (IsCopilotTransportError(ex))
        {
            InvalidateLocalSessionCache(chat);
            return null;
        }
        catch (ObjectDisposedException)
        {
            // The cached CopilotSession handle was disposed (its owning client was replaced on a
            // reconnect, or the session was torn down out-of-band) but _sessionCache still holds the
            // stale reference. Reusing it would surface "Cannot access a disposed object" on the next
            // send. Drop the cache entry and force EnsureSessionAsync to resume/create fresh.
            InvalidateLocalSessionCache(chat);
            return null;
        }
        catch
        {
            // A cached session that throws on a probe RPC is by definition not safely reusable.
            // Previously this returned the throwing session, which let a disposed/dead handle reach
            // _activeSession and broke every subsequent send with ObjectDisposedException. Invalidate
            // instead so the next send rebuilds the session; the persisted CopilotSessionId is kept by
            // InvalidateLocalSessionCache so the server-side session can still be resumed.
            InvalidateLocalSessionCache(chat);
            return null;
        }
    }

    /// <summary>Detects a stale cached session (the session ID is unknown to the current CLI process).</summary>
    internal static bool ShouldCreateSessionFallbackAfterResumeFailure(Exception? error)
        => error is not null && IsSessionNotFoundError(error);

    private static bool IsSessionNotFoundError(Exception ex)
        => CopilotService.IsMissingSessionError(
            errorType: null,
            message: FlattenExceptionMessages(ex));

    private static bool IsCopilotTransportError(Exception ex)
    {
        var message = FlattenExceptionMessages(ex);
        return message.Contains("JSON-RPC", StringComparison.OrdinalIgnoreCase)
               || message.Contains("remote party was lost", StringComparison.OrdinalIgnoreCase)
               || message.Contains("connection lost", StringComparison.OrdinalIgnoreCase)
               || message.Contains("broken pipe", StringComparison.OrdinalIgnoreCase)
               || message.Contains("pipe is being closed", StringComparison.OrdinalIgnoreCase)
               || message.Contains("stream closed", StringComparison.OrdinalIgnoreCase)
               || message.Contains("connection reset", StringComparison.OrdinalIgnoreCase)
               || message.Contains("connection aborted", StringComparison.OrdinalIgnoreCase)
               || message.Contains("transport connection", StringComparison.OrdinalIgnoreCase);
    }

    private static string FlattenExceptionMessages(Exception ex)
    {
        var builder = new StringBuilder();
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (builder.Length > 0)
                builder.Append(" → ");

            builder.Append(current.Message);
        }

        return builder.ToString();
    }

    /// <summary>Evicts a stale session from the local cache so EnsureSessionAsync will
    /// re-establish it via ResumeSessionAsync, preserving server-side context.</summary>
    private void InvalidateLocalSessionCache(Chat chat)
    {
        _sessionCache.TryGetValue(chat.Id, out var invalidatedSession);
        if (invalidatedSession is not null
            && !_copilotService.TryDetachSessionFromSdkRegistry(invalidatedSession))
        {
            // Resuming while the SDK still owns the old same-ID handle would fail registration and
            // route events to the poisoned object. Preserve the current attachment rather than enter
            // a half-detached state that neither recovery nor cleanup can own safely.
            return;
        }

        _sessionProviderSignatures.Remove(chat.Id);

        _sessionMcpPlans.Remove(chat.Id);
        DisposeSessionSubscription(chat.Id);

        if (CurrentChat?.Id == chat.Id
            || string.Equals(_activeSession?.SessionId, chat.CopilotSessionId, StringComparison.Ordinal))
        {
            ClearActiveSessionState();
        }

        // Do not send session.destroy on invalidation: every caller intends an immediate same-ID
        // resume, and destroy can hang on the unhealthy CLI that triggered recovery. Instead remove
        // the old handle from the SDK registry synchronously and retain it under Lumi ownership. A
        // successful same-ID resume adopts the server session; every abandonment path below releases
        // this retained handle and reaps its MCP subprocesses.
        if (invalidatedSession is null)
            return;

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

    /// <summary>
    /// Clears the in-memory active session and its provider routing signature. The two are
    /// always cleared together because the signature describes the active session's provider.
    /// </summary>
    private void ClearActiveSessionState()
    {
        _activeSession = null;
        _activeSessionProviderSignature = null;
    }

    /// <summary>
    /// Records the provider routing signature for a session on both the persisted
    /// <see cref="Chat.SessionProviderSignature"/> and the in-memory caches, so a later
    /// mid-session model change or app restart can detect a different endpoint and force
    /// a session recreation instead of silently routing requests to the wrong provider.
    /// </summary>
    private void RecordSessionProviderSignature(Chat chat, string? signature)
    {
        chat.SessionProviderSignature = signature;
        _activeSessionProviderSignature = signature;
        _sessionProviderSignatures[chat.Id] = signature;
    }

    private void DetachPersistedSession(Chat chat, string? sessionId = null)
    {
        var detachedSessionId = sessionId ?? chat.CopilotSessionId;
        if (detachedSessionId is not null && chat.SessionProviderSignature is null && chat.CopilotCreditUsage is null)
            chat.CopilotCreditUsage = new(detachedSessionId, SessionPartial: true);
        DisposeSessionSubscription(chat.Id);

        // Best-effort release every matching handle so its MCP subprocesses are reaped rather than
        // orphaned. This includes an invalidated handle retained while same-ID resume was attempted.
        CopilotSession? releasedSession = null;
        if (_sessionCache.TryGetValue(chat.Id, out var cachedSession)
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
        _sessionProviderSignatures.Remove(chat.Id);
        _sessionMcpPlans.Remove(chat.Id);
        if (!string.IsNullOrWhiteSpace(detachedSessionId)
            && string.Equals(_activeSession?.SessionId, detachedSessionId, StringComparison.Ordinal))
        {
            ClearActiveSessionState();
        }

        chat.CopilotSessionId = null;
        chat.SessionProviderSignature = null;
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
            builder.Append(EmbeddedAppData.BuildModelContext(_dataStore.GetAppMessages(contextChat)));
        if (contextChat is { IsCompanion: true } && TakeCompanionNotes(contextChat) is { Length: > 0 } reactions)
            builder.Append("\n\n").Append(reactions);
        if (contextChat is { IsCompanion: true } && TakeCompanionProfileNote(contextChat) is { Length: > 0 } profileNote)
            builder.Append("\n\n").Append(profileNote);
        if (contextChat is { IsCompanion: true } && TakeCompanionDigest(contextChat) is { Length: > 0 } digest)
            builder.Append("\n\n").Append(digest);
        if (contextChat is not null
            && _staleBackgroundJobPromptChats.Remove(contextChat.Id))
        {
            builder.Append(SystemPromptBuilder.BuildBackgroundJobsContext(
                _dataStore.SnapshotBackgroundJobs(),
                authoritative: true));
        }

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
        CopilotSession? session,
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
                var result = await session.Rpc.Commands.InvokeAsync(
                    commandId,
                    string.Empty,
                    cancellationToken: ct);
                if (result is Microsoft.Copilot.Rpc.SlashCommandInvocationResultAgentPrompt { Prompt: { Length: > 0 } directive })
                    builder.Append(directive).Append('\n');
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsSessionNotFoundError(ex) || IsCopilotTransportError(ex))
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
        CopilotSession session,
        CancellationToken ct)
    {
        try
        {
            var commands = await session.Rpc.Commands.ListAsync(null, ct).ConfigureAwait(true);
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
        CopilotSession? session,
        Chat chat,
        bool sessionLostHistory,
        CancellationToken ct)
    {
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

    private static bool ShouldReplayTranscriptAfterSessionReset(
        bool chatWasCreatedThisTurn,
        string? previousSessionId,
        string? currentSessionId,
        int retainedContextCount)
    {
        if (chatWasCreatedThisTurn || retainedContextCount == 0)
            return false;

        return string.IsNullOrWhiteSpace(previousSessionId)
               || !string.Equals(previousSessionId, currentSessionId, StringComparison.Ordinal);
    }

    /// <summary>Handles a send error by surfacing it as a status + error message in the transcript.
    /// Returns true when an automatic prompt-budget retry took over the turn.</summary>
    private bool HandleSendError(Exception ex, bool wasCancelledByUser, string? overrideMessage = null, Chat? chat = null)
    {
        var receiptChat = chat ?? CurrentChat;
        if (receiptChat is not null && _runtimeStates.TryGetValue(receiptChat.Id, out var receiptRuntime))
            SetInteractionReceiptStatus(receiptRuntime, wasCancelledByUser ? "Stopped" : "Failed", wasCancelledByUser ? null : overrideMessage ?? ex.Message);
        if (ex is OperationCanceledException && wasCancelledByUser)
            return false; // Cancelled by StopGeneration — expected

        chat ??= CurrentChat;

        if (chat is not null)
            ClearPendingTurnTracking(chat.Id);

        // Classify from the raw backend failure. Retryable errors preserve the current session unless
        // history is known to be poisoned or the session is confirmed missing.
        var flattened = FlattenExceptionMessages(ex);
        if (overrideMessage is null
            && chat is not null
            && CopilotService.IsPromptBudgetExceededError(null, flattened)
            && TryStartPromptBudgetRetry(chat, GetOrCreateRuntimeState(chat.Id), flattened))
        {
            return true;
        }

        if (chat is not null)
            GetOrCreateRuntimeState(chat.Id).ActivePromptBudgetRetry = null;

        var isTransientServerError = overrideMessage is null
            && CopilotService.IsTransientServerAuthError(flattened);
        if (isTransientServerError && chat is not null)
            InvalidateLocalSessionCache(chat);

        var classification = isTransientServerError
            ? new SendFailureClassification(
                SessionFailureDisposition.RetrySameSession,
                IsImageError: false)
            : CopilotService.ClassifySendFailure(
                statusCode: null,
                errorType: null,
                message: flattened,
                hasTerminalOverride: overrideMessage is not null);
        var isImageError = classification.IsImageError;
        var isPromptBudgetError = overrideMessage is null
            && CopilotService.IsPromptBudgetExceededError(null, flattened);
        var message = overrideMessage ?? flattened;
        var display = isTransientServerError
            ? Loc.Status_TransientAuthRetry
            : isImageError
                ? Loc.Status_ImageRejectedReset
                : isPromptBudgetError
                    ? Loc.Status_PromptBudgetExceeded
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
            // No session.idle/abort event will follow. Only a resumable reply can keep its queue.
            FailQueuedBusySends(chat.Id);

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

        return false;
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
        return runtime.PauseResumeOperation is { IsCompleted: false } pending
            ? StopAfterPauseTransitionAsync(chat, resolvePendingSteersAsFailed, pending)
            : StopGenerationWithIntentAsync(chat, resolvePendingSteersAsFailed, preservePause: false);
    }

    private async Task<string?> StopAfterPauseTransitionAsync(
        Chat chat, bool resolvePendingSteersAsFailed, Task<string?> pending)
    {
        ReleaseChatCancellation(chat.Id, cancel: true);
        await pending;
        return await StopGenerationWithIntentAsync(chat, resolvePendingSteersAsFailed, preservePause: false);
    }

    private Task<string?> StopGenerationWithIntentAsync(
        Chat chat,
        bool resolvePendingSteersAsFailed,
        bool preservePause)
    {
        var runtime = GetOrCreateRuntimeState(chat.Id);
        if (runtime.StopOperation is { IsCompleted: false } pending)
            return pending;

        var operation = runtime.StopOperation = StopGenerationCoreAsync(chat, resolvePendingSteersAsFailed, preservePause);
        _ = operation.ContinueWith(
            _ => Dispatcher.UIThread.Post(() =>
            {
                // The store must reevaluate ownership after the stop guard, not only after SDK idle.
                if (!_isDisposed)
                {
                    OnPropertyChanged(nameof(IsSessionActive));
                    OnPropertyChanged(nameof(ShowContinuationStatus));
                    NotifyPermissionPropertiesChanged();
                }
            }),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return operation;
    }

    private async Task<string?> StopGenerationCoreAsync(
        Chat chat,
        bool resolvePendingSteersAsFailed,
        bool preservePause)
    {
        var chatId = chat.Id;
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
        runtime.ActivePromptBudgetRetry = null;
        SetManualStopRequested(chatId, true);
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

        try
        {
            await AbortCachedTurnAsync(chat);
            MarkAssistantIdle(runtime);
            if (_sessionCache.TryGetValue(chatId, out var session))
            {
                await StopRemainingSessionTasksAsync(session, runtime, confirmStopped: preservePause);
                if (!preservePause && chat.IsPaused)
                {
#pragma warning disable GHCP001
                    await session.Rpc.Queue.SetDrainPausedAsync(false);
#pragma warning restore GHCP001
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Chat] Abort failed for {chatId}: {ex}");
            var error = Loc.Get(nameof(Loc.Status_StopFailed), ex.Message);
            SetManualStopRequested(chatId, false);
            if (IsCopilotTransportError(ex))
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

        var stoppedTools = MarkToolsStopped(chat, runningBackgroundShells);
        var settledStatus = preservePause ? Loc.Get("Chat_Paused") : Loc.Status_Stopped;
        MarkRuntimeTerminal(runtime, settledStatus);
        if (!preservePause)
        {
            // Cancel task explicitly discards a paused continuation; Stop on a running reply does not.
            if (chat.IsPaused)
                SetUnfinishedTurn(chat, UnfinishedChatTurn.None);
            runtime.IsComposerAutopilot = false;
            chat.PauseNeedsContinuation = false;
            chat.PauseContinuesAutopilot = false;
            SetChatPaused(chat, paused: false);
        }
        if (wasActiveTurn && !preservePause)
        {
            PublishTerminalChatLifecycleEventOnce(
                chat,
                ChatLifecycleEventTypes.Aborted,
                Loc.Status_RunStopped);
        }
        ClearPendingTurnTracking(chatId);

        // Both the assistant abort and explicit background cancellation have now completed.
        if (CurrentChat?.Id == chatId)
            CompleteAllBackgroundShellsAndStop();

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

        if (stoppedTools || canceledQuestions)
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
        if (touchIndex)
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
               || string.Equals(normalizedTitle, Loc.Sidebar_NewChat, StringComparison.Ordinal);
    }

    private void QueueGeneratedChatTitle(Chat chat, string firstUserMessage)
    {
        if (!_dataStore.Data.Settings.AutoGenerateTitles || string.IsNullOrWhiteSpace(firstUserMessage))
            return;

        var provisionalTitle = chat.Title;
        _ = GenerateTitleForChatAsync(chat, firstUserMessage, provisionalTitle);
    }

    private async Task GenerateTitleForChatAsync(Chat chat, string firstUserMessage, string? expectedCurrentTitle)
    {
        // Title generation runs concurrently with the main send over the shared Copilot client.
        // A large/heavy first message is more likely to stall the pipeline or trigger a transport
        // reconnect that invalidates the title's in-flight lightweight session, leaving the chat
        // stuck on its provisional truncated title. Retry a few times (with backoff) so a transient
        // failure or a mid-flight reconnect recovers onto a fresh client instead of silently giving up.
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var generatedTitle = await _copilotService.GenerateTitleAsync(firstUserMessage).ConfigureAwait(false);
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
                            && other.UpdatedAt > since
                            && (other.MessageCount > 0 || other.Messages.Count > 0))
            .ToList();
        return (brief, activeChats);
    }

    private void QueueAutonomousMemoryCheckpoint(Chat chat)
    {
        if (!_dataStore.Data.Settings.EnableMemoryAutoSave)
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
            if (message.Role == "user" && !string.IsNullOrWhiteSpace(message.Content))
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

        if (userIndex < 0)
            return null;

        var userMessage = chat.Messages[userIndex];
        var assistantMessage = chat.Messages[assistantIndex];
        var recentConversation = chat.Messages
            .Where(m => IsMemoryConversation(chat, m))
            .TakeLast(8)
            .Select(m => new MemoryAgentConversationItem
            {
                Role = m.Role,
                Content = m.Content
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
            UserMessage = userMessage.Content,
            // My Lumi's turn can end in a reaction alone, its silence only marking the turn's end.
            AssistantMessage = chat.IsCompanion ? LatestAnswerText(chat) ?? "(no reply)" : assistantMessage.Content,
            UserName = _dataStore.Data.Settings.UserName,
            ProjectId = project?.Id,
            ProjectName = project?.Name,
            ExistingMemories = memories,
            RecentConversation = recentConversation
        };
    }

    // The words the user and Lumi said to each other. My Lumi's chat also holds what the user never wrote (its cues, a
    // job's wake, another chat's message) and what Lumi kept to itself (a silence, words written alongside its work), so
    // only its bubbles count there.
    private static bool IsMemoryConversation(Chat chat, ChatMessage message)
        => message.Role is "user" or "assistant"
           && !string.IsNullOrWhiteSpace(message.Content)
           && (!chat.IsCompanion || Services.MyLumi.CompanionText.ShownText(message) is not null);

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
                ?? _copilotService.GenerateSuggestionsAsync(request));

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
            .LastOrDefault(m => m.Role == "user" && !string.IsNullOrWhiteSpace(m.Content));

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
            lastUser?.Content,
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
                if (message.Role == "user" && !string.IsNullOrWhiteSpace(message.Content))
                {
                    if (message.Id == latestUserMessageId)
                        break;
                    if (user is not null)
                        turns.Add(new FollowUpTurn(user, reply ?? ""));
                    user = message.Content;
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
            m.Role == "user" && !string.IsNullOrWhiteSpace(m.Content));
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
    /// Formats a model ID into a display name by splitting on hyphens and applying
    /// known token mappings (e.g. "claude-opus-4.6-1m" → "Claude Opus 4.6 1M").
    /// For BYOK tokens (e.g. "byok:abc123") the display is resolved from the
    /// display-name cache maintained by <see cref="MainViewModel"/>.
    /// </summary>
    internal static string? FormatModelDisplay(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;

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

        var segments = modelId.Split('-');
        var parts = new List<string>(segments.Length);

        foreach (var seg in segments)
        {
            var lower = seg.ToLowerInvariant();

            // Context-window indicators like "1m", "2m" → "1M", "2M"
            if (ContextWindowRegex().IsMatch(lower))
            {
                parts.Add(seg.ToUpperInvariant());
                continue;
            }

            // Version numbers like "4.6", "5", "5.1" — keep as-is
            if (VersionSegmentRegex().IsMatch(lower))
            {
                parts.Add(seg);
                continue;
            }

            // Known tokens → proper casing
            if (KnownModelTokens.TryGetValue(lower, out var display))
            {
                parts.Add(display);
                continue;
            }

            // Unknown segment — title-case
            if (seg.Length > 0)
                parts.Add(char.ToUpperInvariant(seg[0]) + seg[1..]);
        }

        return string.Join(" ", parts);
    }

    private static readonly Dictionary<string, string> KnownModelTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = "Claude", ["opus"] = "Opus", ["sonnet"] = "Sonnet", ["haiku"] = "Haiku",
        ["gpt"] = "GPT", ["gemini"] = "Gemini", ["o1"] = "o1", ["o3"] = "o3", ["o4"] = "o4",
        ["codex"] = "Codex", ["mini"] = "Mini", ["max"] = "Max",
        ["pro"] = "Pro", ["preview"] = "Preview", ["turbo"] = "Turbo",
    };

    [GeneratedRegex(@"^\d+m$", RegexOptions.IgnoreCase)]
    private static partial Regex ContextWindowRegex();

    [GeneratedRegex(@"^\d+(\.\d+)?$")]
    private static partial Regex VersionSegmentRegex();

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
        RewindFilesPreview? restoreFiles = null,
        string? originalEditedPrompt = null)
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
        if (IsModelBlockedByByokOnlyFlag(resendModel))
        {
            StatusText = Loc.Byok_Error_ByokOnly;
            AppendSendBlockedMessage(CurrentChat, Loc.Byok_Error_ByokOnly);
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

        // Regenerate/edit shares the same completed interruption as Stop and Send now.
        if (IsChatRuntimeActive(targetChat.Id))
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

        // A regeneration from stored history also needs to keep other sends out while it cuts history.
        var needsHistoryReservation = !wasEdited && (editsStoredHistory || onAccepted is not null);
        using var historyReservation = needsHistoryReservation ? TryReserveExternalSend(targetChat.Id) : null;
        var resendReservation = editReservation ?? historyReservation;
        var competingSend = wasEdited
            ? HasPendingAssistantWork(targetChat.Id)
            : needsHistoryReservation ? historyReservation is null : IsExternalSendReserved(targetChat.Id);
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

        var prompt = userMessage.Content;
        // The resent turn keeps its reply: the model gets the same quoted framing as the original send.
        var modelPrompt = ComposeModelPrompt(prompt, userMessage);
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

        // Capture turn counts and the preceding user prompt before cutting so rewind can align
        // previously-replayed sessions from the tail and recognize an unrecorded last turn.
        var totalUserCountBeforeCut = _dataStore.CountUserMessages(CurrentChat);
        var lastRetainedUserPrompt = wasEdited
            ? await ReadLastRetainedUserPromptAsync(CurrentChat, userMessage, cancellationToken)
            : null;

        if (CurrentChat?.Id != targetChat.Id)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        if (!editsStoredHistory)
        {
            idx = CurrentChat.Messages.FindIndex(message => message.Id == userMessage.Id);
            if (idx < 0)
            {
                if (onAccepted is not null)
                    StatusText = Loc.Get("Remote_MessageNotFound");
                return;
            }
        }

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
        var removedUserCount = Math.Max(1, totalUserCountBeforeCut - retainedUserCount);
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
        var newUserMsg = new ChatMessage
        {
            Role = "user",
            Content = prompt,
            Author = userMessage.Author,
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
            ReferencedChats = userMessage.ReferencedChats?.Select(static reference => reference.Clone()).ToList(),
            RunOptions = userMessage.RunOptions
        };
        CurrentChat.Messages.Add(newUserMsg);
        BeginChatLifecycleTurn(CurrentChat);
        Messages.Add(new ChatMessageViewModel(newUserMsg));
        // The phone's receipt is saved with the edit itself; a replay is recognised from memory at once,
        // and nothing yields here, so the turn still starts in the chat that was cut.
        if (remoteDeviceId is { Length: > 0 } && remoteRequestId is { Length: > 0 })
        {
            targetChat.LastRemoteDeviceId = remoteDeviceId;
            targetChat.LastRemoteRequestId = remoteRequestId;
        }
        QueueSaveChat(CurrentChat, saveIndex: true, touchIndex: true);
        ChatUpdated?.Invoke();
        ScrollToEndRequested?.Invoke();
        onAccepted?.Invoke();

        // Resend
        if (!_copilotService.IsConnected)
        {
            StatusText = Loc.Status_NotConnected;
            try { await _copilotService.ConnectAsync(); }
            catch
            {
                StatusText = Loc.Status_ConnectionFailedShort;
                var connErrorMsg = new ChatMessage
                {
                    Role = "error",
                    Author = Loc.Author_Lumi,
                    Content = Loc.Status_ConnectionFailedShort
                };
                CurrentChat.Messages.Add(connErrorMsg);
                PublishTerminalChatLifecycleEventOnce(
                    CurrentChat,
                    ChatLifecycleEventTypes.Error,
                    Loc.Status_ConnectionFailedShort);
                var connVm = new ChatMessageViewModel(connErrorMsg);
                Messages.Add(connVm);
                ScrollToEndRequested?.Invoke();
                return;
            }
        }

        MessageOptions? resendOptions = null;
        string? resendPrompt = null;
        var promptAdditions = BuildSendPromptAdditions(
            consumePendingSkillInjections: false,
            targetChat: CurrentChat);
        // Editing/regenerating rewinds (or recreates) the session past the original turn, which drops
        // that turn's skill load. Re-activate the selected file-based skills so the replacement turn
        // runs with the same skill context. Hoisted so the recovery path below reuses the directives.
        var skillDirectives = string.Empty;
        var localUserMessageCount = 0;
        var localAssistantMessageCount = 0;
        try
        {
            // Cancel any previous in-flight request for this chat
            var chatId = CurrentChat.Id;
            var resendChat = CurrentChat;
            var abortedPreviousTurn = ReleasePreviousTurnCancellation(chatId);
            if (abortedPreviousTurn)
                await AbortCachedTurnAsync(resendChat);

            if (CurrentChat?.Id != resendChat.Id)
                return;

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
            // fallback InvalidateCurrentSession() (which disposes any CTS still tracked in
            // _ctsSources) can never dispose this turn's CTS.
            var shouldReplayPrompt = wasEdited;
            var previousSessionId = CurrentChat.CopilotSessionId;

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var historyRewound = false;
            if (wasEdited)
            {
                var rewind = await TryRewindEditedHistoryAsync(
                    CurrentChat,
                    retainedUserCount,
                    removedUserCount,
                    originalEditedPrompt,
                    lastRetainedUserPrompt,
                    restoreFiles,
                    cts.Token);
                historyRewound = rewind.HistoryRewound;
                if (rewind.Files is { } files)
                    ShowFileRewind(newUserMsg, files);
                if (historyRewound)
                {
                    shouldReplayPrompt = false;
                    if (editRequiresSessionReconfiguration)
                    {
                        ReconfigureSession(CurrentChat);
                        _pendingSkillInjections.Clear();
                        needsSessionSetup = true;
                    }
                    else
                    {
                        needsSessionSetup = false;
                    }
                }
                else
                {
                    // Rewind unavailable — recreate the session and replay the retained
                    // transcript as text so no pre-edit server context leaks into the reply.
                    InvalidateCurrentSession();
                    if (editRequiresSessionReconfiguration)
                        _pendingSkillInjections.Clear();
                    needsSessionSetup = true;
                }
            }

            _ctsSources[chatId] = cts;
            // Every turn carries the reader's widget states from the whole chat.
            promptAdditions += await BuildInteractionContextAsync(resendChat, cts.Token);

            if (needsSessionSetup)
            {
                var ok = await EnsureSessionAsync(
                    CurrentChat, cts.Token, preserveMcpSelection: userMessage.HasMcpSelection);

                if (!ok)
                {
                    AppendResendSessionUnavailable(CurrentChat);
                    return;
                }

                var sessionWasReplaced = !string.Equals(
                    previousSessionId,
                    CurrentChat.CopilotSessionId,
                    StringComparison.Ordinal);
                if (sessionWasReplaced)
                {
                    shouldReplayPrompt = ShouldReplayTranscriptAfterSessionReset(
                        chatWasCreatedThisTurn: false,
                        previousSessionId,
                        CurrentChat.CopilotSessionId,
                        CountRetainedMessages(CurrentChat, retainedContext));
                    if (wasEdited)
                        historyRewound = false;
                }
            }

            if (historyRewound)
            {
                CancelPendingMidSessionModelSync();
                var reconciled = await SwitchModelMidSessionAsync(
                    userMessage.Model,
                    selectedReasoningEffort,
                    selectedContextWindowTier);
                if (!reconciled)
                {
                    ClearPendingSessionInvalidation(chatId);
                    _ctsSources.Remove(chatId);
                    InvalidateCurrentSession();
                    _ctsSources[chatId] = cts;
                    historyRewound = false;
                    shouldReplayPrompt = true;

                    var ok = await EnsureSessionAsync(
                        CurrentChat, cts.Token, preserveMcpSelection: userMessage.HasMcpSelection);
                    if (!ok)
                    {
                        AppendResendSessionUnavailable(CurrentChat);
                        return;
                    }
                }
            }

            RestoreDisplayedSessionFromCache();
            var runtime = GetOrCreateRuntimeState(CurrentChat.Id);
            MarkRuntimeActive(runtime, Loc.Status_Thinking);
            ApplyDisplayedRuntimeState(runtime);
            // The existing reply lifecycle owns the chat from here.
            resendReservation?.Dispose();
            if (WorktreePath is { Length: > 0 } wtPath && attachments.Count > 0)
            {
                var projDir = GetProjectWorkingDirectory();
                // Mirror the normal send path: rebase against the effective worktree working
                // directory (not the raw worktree root) so subdirectory-rooted projects resolve
                // attachment paths correctly. Re-save afterwards so the persisted message carries
                // the corrected paths (the earlier save ran before this rebase).
                var effectiveWorktreeDir = GitService.ResolveWorktreeWorkingDirectory(wtPath, projDir);
                RebaseAttachmentPaths(attachments, newUserMsg, projDir, effectiveWorktreeDir);
                QueueSaveChat(CurrentChat, saveIndex: false);
            }

            // After a successful rewind the edit is a normal fresh turn; only the fallback
            // path replays the retained transcript as text.
            //
            // Skills are one-shot per session. A rewind truncates the resent turn (and with it its
            // skill load), and the fallback recreates the session outright — both need the turn's own
            // skills activated again, resolved from the message being resent rather than from the live
            // composer selection, which may have moved on. A plain regenerate keeps the session and its
            // history intact, so the original load still applies and only newly queued skills are sent.
            var sessionLostSkillLoads = historyRewound
                || !string.Equals(previousSessionId, CurrentChat.CopilotSessionId, StringComparison.Ordinal);
            skillDirectives = sessionLostSkillLoads
                ? await ActivateExternalSkillsAsync(
                    _activeSession,
                    CurrentChat,
                    ResolveSkillSelectionsFromReferences(newUserMsg.ActiveSkills).ExternalSkillNames,
                    cts.Token)
                : await ActivateTurnExternalSkillsAsync(
                    _activeSession,
                    CurrentChat,
                    sessionLostHistory: false,
                    cts.Token);

            // The resent turn reads the chats it brings in again, as they are now.
            modelPrompt += await BuildReferencedChatsContextAsync(newUserMsg, cts.Token);
            runtime.ActivePromptBudgetRetry = null;
            var resendUsesEditReplay = wasEdited && !historyRewound;
            var resendUsesReplay = resendUsesEditReplay || shouldReplayPrompt;
            if (resendUsesReplay)
            {
                var fullRetained = await WithStoredHistoryAsync(CurrentChat, retainedContext, cts.Token);
                var replayBody = BuildBudgetedReplayPrompt(
                    CurrentChat,
                    fullRetained,
                    modelPrompt,
                    wasEdited: resendUsesEditReplay,
                    skillDirectives,
                    promptAdditions,
                    out var replayBudgetTokens,
                    modelId: userMessage.Model,
                    contextTier: selectedContextWindowTier);
                resendPrompt = replayBody + promptAdditions;
                runtime.ActivePromptBudgetRetry = new PromptBudgetRetryState(
                    fullRetained,
                    modelPrompt,
                    WasEdited: resendUsesEditReplay,
                    promptAdditions,
                    Attachments: attachments.Count > 0 ? attachments : null,
                    ExternalSkillNames: ResolveSkillSelectionsFromReferences(newUserMsg.ActiveSkills).ExternalSkillNames,
                    RunOptions: newUserMsg.RunOptions,
                    LastReplayBudgetTokens: replayBudgetTokens,
                    PreserveMcpSelection: userMessage.HasMcpSelection,
                    UseStoredModelOptions: false,
                    IsExternalSend: false);
            }
            else
            {
                resendPrompt = modelPrompt + promptAdditions;
            }

            resendOptions = new MessageOptions { Prompt = skillDirectives + resendPrompt };
            if (attachments.Count > 0)
                resendOptions.Attachments = attachments;

            localUserMessageCount = _dataStore.CountUserMessages(CurrentChat);
            localAssistantMessageCount = CountCompletedAssistantMessages(CurrentChat);
            var resendSession = _activeSession
                ?? throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);
            var expectedSessionUserMessageCount = await CaptureExpectedSessionUserMessageCountAsync(
                resendSession,
                localUserMessageCount,
                cts.Token,
                verifyWithLiveEvents: abortedPreviousTurn);
            await AcquireByokRateSlotAsync(CurrentChat, cts.Token);
            PreparePendingTurnTracking(
                CurrentChat,
                expectedSessionUserMessageCount,
                localAssistantMessageCount);
            await SendPauseAwareAsync(CurrentChat, resendSession, resendOptions, cts.Token,
                runOptions: newUserMsg.RunOptions);
            ClearPendingExternalSkillInjections();
        }
        catch (Exception ex) when (IsSessionNotFoundError(ex) && CurrentChat is not null)
        {
            // Stale session cache — evict and resume
            try
            {
                var cts = _ctsSources.GetValueOrDefault(CurrentChat.Id);
                if (cts is null) return;
                StatusText = Loc.Status_Reconnecting;
                var previousSessionId = CurrentChat.CopilotSessionId;
                InvalidateLocalSessionCache(CurrentChat);
                var ok = await EnsureSessionAsync(
                    CurrentChat, cts.Token, preserveMcpSelection: userMessage.HasMcpSelection);
                if (!ok)
                {
                    ClearPendingTurnTracking(CurrentChat.Id);
                    HandleSendError(
                        new InvalidOperationException(Loc.Status_OriginalSessionUnavailable),
                        wasCancelledByUser: false,
                        overrideMessage: Loc.Status_OriginalSessionUnavailable);
                    return;
                }
                var sessionWasReplaced = !string.Equals(
                    previousSessionId, CurrentChat.CopilotSessionId, StringComparison.Ordinal);
                if (sessionWasReplaced || resendOptions is null)
                {
                    skillDirectives = await ActivateExternalSkillsAsync(
                        _activeSession,
                        CurrentChat,
                        ResolveSkillSelectionsFromReferences(userMessage.ActiveSkills).ExternalSkillNames,
                        cts.Token);
                    if (sessionWasReplaced)
                    {
                        var fullRetained = await WithStoredHistoryAsync(CurrentChat, retainedContext, cts.Token);
                        var replayBody = BuildBudgetedReplayPrompt(
                            CurrentChat,
                            fullRetained,
                            modelPrompt,
                            wasEdited: wasEdited,
                            skillDirectives,
                            promptAdditions,
                            out var replayBudgetTokens,
                            modelId: userMessage.Model,
                            contextTier: selectedContextWindowTier);
                        resendPrompt = replayBody + promptAdditions;
                        GetOrCreateRuntimeState(CurrentChat.Id).ActivePromptBudgetRetry = new PromptBudgetRetryState(
                            fullRetained,
                            modelPrompt,
                            WasEdited: wasEdited,
                            promptAdditions,
                            Attachments: attachments.Count > 0 ? attachments : null,
                            ExternalSkillNames: ResolveSkillSelectionsFromReferences(userMessage.ActiveSkills).ExternalSkillNames,
                            RunOptions: newUserMsg.RunOptions,
                            LastReplayBudgetTokens: replayBudgetTokens,
                            PreserveMcpSelection: userMessage.HasMcpSelection,
                            UseStoredModelOptions: false,
                            IsExternalSend: false);
                    }
                    else
                    {
                        resendPrompt = modelPrompt + promptAdditions;
                    }
                    resendOptions = new MessageOptions { Prompt = skillDirectives + resendPrompt };
                    if (attachments.Count > 0)
                        resendOptions.Attachments = attachments;
                }
                else
                {
                    skillDirectives = await ActivateTurnExternalSkillsAsync(
                        _activeSession, CurrentChat, sessionLostHistory: false, cts.Token);
                    resendOptions.Prompt = skillDirectives + resendPrompt;
                }

                var expectedSessionUserMessageCount = await CaptureExpectedSessionUserMessageCountAsync(
                    _activeSession!,
                    localUserMessageCount,
                    cts.Token,
                    verifyWithLiveEvents: true);
                PreparePendingTurnTracking(
                    CurrentChat,
                    expectedSessionUserMessageCount,
                    localAssistantMessageCount);
                await SendPauseAwareAsync(CurrentChat, _activeSession!, resendOptions, cts.Token,
                    runOptions: newUserMsg.RunOptions);
                ClearPendingExternalSkillInjections();
            }
            catch (Exception retryEx)
            {
                if (CurrentChat is not null && resendOptions is not null && IsCopilotTransportError(retryEx))
                {
                    var recovery = await TryRecoverTransportSendAsync(CurrentChat, resendOptions,
                        runOptions: newUserMsg.RunOptions);
                    if (recovery.Recovered)
                        return;

                    ClearPendingTurnTracking(CurrentChat.Id);
                    HandleSendError(retryEx, WasCancelledByUser(CurrentChat?.Id), recovery.FailureMessage);
                    return;
                }

                ClearPendingTurnTracking(CurrentChat!.Id);
                HandleSendError(retryEx, WasCancelledByUser(CurrentChat?.Id));
            }
        }
        catch (Exception ex) when (CurrentChat is not null && resendOptions is not null && IsCopilotTransportError(ex))
        {
            var recovery = await TryRecoverTransportSendAsync(CurrentChat, resendOptions,
                runOptions: newUserMsg.RunOptions);
            if (recovery.Recovered)
                return;

            ClearPendingTurnTracking(CurrentChat.Id);
            HandleSendError(ex, WasCancelledByUser(CurrentChat?.Id), recovery.FailureMessage);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by StopGeneration — expected
            if (CurrentChat is not null)
                ClearPendingTurnTracking(CurrentChat.Id);
        }
        catch (Exception ex)
        {
            if (CurrentChat is not null)
                ClearPendingTurnTracking(CurrentChat.Id);
            HandleSendError(ex, WasCancelledByUser(CurrentChat?.Id));
        }

        void RejectCompetingSend()
        {
            StatusText = Loc.Get("Chat_ResendChatBusy");
            if (wasEdited && onAccepted is null)
                ReturnEditToComposer(userMessage);
        }
    }

    private void AppendResendSessionUnavailable(Chat chat)
    {
        StatusText = Loc.Status_SessionExpiredStartNew;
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
        int removedUserCount,
        string? originalEditedPrompt,
        string? lastRetainedUserPrompt,
        RewindFilesPreview? restoreFiles,
        CancellationToken ct)
    {
        // A session that can't be found or lined up leaves every file as it is.
        var notRewound = new SessionRewindResult(false,
            restoreFiles is null ? null : RewindFilesOutcome.NotRestored(RewindFilesStatus.Unavailable));

        // No persisted session means there is nothing server-side to rewind.
        if (string.IsNullOrWhiteSpace(chat.CopilotSessionId))
            return notRewound;

        try
        {
            var session = await GetOrResumeSessionAsync(chat, ct);
            if (session is null)
                return notRewound;

            var selection = await FindSessionTurnSelectionAsync(
                session,
                retainedUserCount,
                removedUserCount,
                originalEditedPrompt,
                lastRetainedUserPrompt,
                ct);
            if (selection.Kind == EditRewindResolutionKind.AlreadyAtTarget)
            {
                // The edited last turn never reached the server, so the session is already positioned
                // cleanly right before it and can send the edit directly as a normal turn.
                return new SessionRewindResult(
                    HistoryRewound: true,
                    Files: restoreFiles is null ? null : RewindFilesOutcome.NotRestored(RewindFilesStatus.Unavailable));
            }

            if (selection.Kind != EditRewindResolutionKind.TruncateAtEvent || selection.TargetEvent is not { } target)
                return notRewound;

            // Rewinding to the target user event drops it and everything after, leaving exactly
            // the retained history; the edit is then resent as a normal turn. The files go back only
            // as the edit bar previewed them: for this same turn of this same session.
            return await SessionRewind.RewindAsync(session, target.Id.ToString(), restoreFiles, ct);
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

    private const long DefaultFallbackContextTokenLimit = 128_000;
    private const long MinimumReplayTokenBudget = 1_024;
    private const double ReplayContextBudgetFraction = 0.50;
    private const long MaxCondensedSummaryTokens = 6_000;
    private const int CondensedSummaryLineMaxChars = 160;

    private bool TryStartPromptBudgetRetry(Chat chat, ChatRuntimeState runtime, string? errorMessage)
    {
        if (runtime.ActivePromptBudgetRetry is not { } retryState)
            return false;

        // Consume immediately so a second failure cannot loop and RetainedContext is not kept pinned
        // on ChatRuntimeState for the rest of the turn.
        runtime.ActivePromptBudgetRetry = null;

        var tighterBudget = ComputeTighterReplayTokenBudget(retryState.LastReplayBudgetTokens, errorMessage);
        var nextState = retryState with
        {
            LastReplayBudgetTokens = tighterBudget
        };

        _ = RetryAfterPromptBudgetExceededAsync(chat, nextState);
        return true;
    }

    private async Task RetryAfterPromptBudgetExceededAsync(Chat chat, PromptBudgetRetryState retryState)
    {
        var chatId = chat.Id;
        var runtime = GetOrCreateRuntimeState(chatId);
        CancellationTokenSource? cts = null;
        try
        {
            // Discard the failed session so the oversized replay message is not left behind in its
            // server history (where a follow-up message would trigger blind truncation).
            InvalidateChatSession(chat);

            MarkRuntimeActive(runtime, Loc.Status_PromptBudgetTrimmingRetry, isStreaming: false);
            if (CurrentChat?.Id == chatId)
                ApplyDisplayedRuntimeState(runtime);

            cts = new CancellationTokenSource();
            _ctsSources[chatId] = cts;

            var ok = await EnsureSessionAsync(
                chat,
                cts.Token,
                allowCreateFallback: true,
                preserveMcpSelection: retryState.PreserveMcpSelection);
            if (!ok || !_sessionCache.TryGetValue(chatId, out var retrySession))
            {
                HandleSendError(
                    new InvalidOperationException(Loc.Status_PromptBudgetExceeded),
                    wasCancelledByUser: false,
                    overrideMessage: Loc.Status_PromptBudgetExceeded,
                    chat: chat);
                return;
            }
            RestoreDisplayedSessionFromCache();

            var skillDirectives = retryState.ExternalSkillNames.Count > 0
                ? await ActivateExternalSkillsAsync(retrySession, chat, retryState.ExternalSkillNames, cts.Token)
                : string.Empty;

            var reservedTokens = EstimateReplayTokens(skillDirectives) + EstimateReplayTokens(retryState.PromptAdditions);
            var effectiveBudget = Math.Max(0L, retryState.LastReplayBudgetTokens - reservedTokens);
            var replayBody = retryState.WasEdited
                ? BuildBudgetedEditedReplayPrompt(retryState.RetainedContext, retryState.LatestPrompt, effectiveBudget)
                : BuildBudgetedSessionRecoveryReplayPrompt(retryState.RetainedContext, retryState.LatestPrompt, effectiveBudget);

            var retryOptions = new MessageOptions
            {
                Prompt = skillDirectives + replayBody + retryState.PromptAdditions
            };
            ApplyMessageAttachments(retryOptions, retryState.Attachments);

            var localUserMessageCount = _dataStore.CountUserMessages(chat);
            var localAssistantMessageCount = CountCompletedAssistantMessages(chat);
            var expectedSessionUserMessageCount = await CaptureExpectedSessionUserMessageCountAsync(
                retrySession,
                localUserMessageCount,
                cts.Token,
                verifyWithLiveEvents: true);
            await AcquireByokRateSlotAsync(chat, cts.Token);
            PreparePendingTurnTracking(chat, expectedSessionUserMessageCount, localAssistantMessageCount);
            runtime.ExpectTurnStartUserEcho = true;
            await SendPauseAwareAsync(
                chat,
                retrySession,
                retryOptions,
                cts.Token,
                useStoredModelOptions: retryState.UseStoredModelOptions,
                runOptions: retryState.RunOptions);
            if (!retryState.IsExternalSend && CurrentChat?.Id == chatId)
                ClearPendingExternalSkillInjections();
        }
        catch (OperationCanceledException) when (cts?.IsCancellationRequested == true || WasCancelledByUser(chatId))
        {
            runtime.ActivePromptBudgetRetry = null;
            ClearPendingTurnTracking(chatId);
        }
        catch (Exception ex)
        {
            runtime.ActivePromptBudgetRetry = null;
            ClearPendingTurnTracking(chatId);
            HandleSendError(ex, WasCancelledByUser(chatId), chat: chat);
        }
    }

    private long ResolveReplayContextTokenLimit(Chat chat, string? modelId = null, string? contextTier = null)
    {
        var effectiveModel = !string.IsNullOrWhiteSpace(modelId)
            ? modelId
            : ResolveSelectedModelForChat(chat);
        var effectiveTier = !string.IsNullOrWhiteSpace(contextTier)
            ? ResolveContextWindowTierForModel(contextTier, effectiveModel)
            : ResolveSelectedContextWindowTierForChat(chat, effectiveModel);

        var runtime = GetOrCreateRuntimeState(chat.Id);
        var resolved = ResolveKnownContextTokenLimitForIdentity(
            runtime,
            effectiveModel,
            effectiveTier,
            reportedTokenLimit: 0);
        if (resolved > 0)
            return resolved;

        if (chat.ContextTokenLimit > 0
            && (string.IsNullOrWhiteSpace(effectiveModel)
                || string.IsNullOrWhiteSpace(chat.LastModelUsed)
                || string.Equals(chat.LastModelUsed, effectiveModel, StringComparison.OrdinalIgnoreCase)))
        {
            return chat.ContextTokenLimit;
        }

        return DefaultFallbackContextTokenLimit;
    }

    private string BuildBudgetedReplayPrompt(
        Chat chat,
        List<ChatMessage> retainedContext,
        string latestPrompt,
        bool wasEdited,
        string skillDirectives,
        string promptAdditions,
        out long totalReplayBudgetTokens,
        string? modelId = null,
        string? contextTier = null)
    {
        var contextLimit = ResolveReplayContextTokenLimit(chat, modelId, contextTier);
        totalReplayBudgetTokens = ComputeReplayTokenBudget(contextLimit, reservedPromptTokens: 0);
        var reservedTokens = EstimateReplayTokens(skillDirectives) + EstimateReplayTokens(promptAdditions);
        var replayBodyBudget = Math.Max(0L, totalReplayBudgetTokens - reservedTokens);

        return wasEdited
            ? BuildBudgetedEditedReplayPrompt(retainedContext, latestPrompt, replayBodyBudget)
            : BuildBudgetedSessionRecoveryReplayPrompt(retainedContext, latestPrompt, replayBodyBudget);
    }

    internal static long ComputeReplayTokenBudget(long contextTokenLimit, long reservedPromptTokens = 0)
    {
        var effectiveLimit = contextTokenLimit > 0 ? contextTokenLimit : DefaultFallbackContextTokenLimit;
        var allowance = Math.Max(MinimumReplayTokenBudget, (long)(effectiveLimit * ReplayContextBudgetFraction));
        return Math.Max(0L, allowance - Math.Max(0L, reservedPromptTokens));
    }

    internal static long ComputeTighterReplayTokenBudget(long previousReplayBudgetTokens, string? errorMessage)
    {
        var fallback = previousReplayBudgetTokens > MinimumReplayTokenBudget
            ? previousReplayBudgetTokens / 2
            : 0L;

        if (CopilotService.TryParsePromptBudgetError(errorMessage, out var requestedTokens, out var limitTokens)
            && requestedTokens > limitTokens
            && limitTokens > 0)
        {
            var overshoot = requestedTokens - limitTokens;
            var scaledFromOvershoot = previousReplayBudgetTokens > overshoot
                ? (long)((previousReplayBudgetTokens - overshoot) * 0.70)
                : (long)(limitTokens * 0.25);
            var proportional = (long)(previousReplayBudgetTokens * ((double)limitTokens / requestedTokens) * 0.65);
            var tightened = Math.Min(Math.Min(fallback, scaledFromOvershoot), proportional);
            if (tightened < MinimumReplayTokenBudget)
                return previousReplayBudgetTokens > MinimumReplayTokenBudget ? MinimumReplayTokenBudget : 0L;
            return tightened;
        }

        return fallback;
    }

    internal static long EstimateReplayTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        // Calibrated against real Copilot sessions (Claude Opus ~2.20 chars/token on dense
        // markdown/JSON/paths, Gemini ~3.15 chars/token, non-ASCII ~1 char/token).
        long hundredths = 0;
        foreach (var ch in text)
        {
            if (ch > 0x7F)
                hundredths += 100;
            else if (char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch))
                hundredths += 40;
            else
                hundredths += 55;
        }

        return Math.Max(1L, (hundredths + 99) / 100);
    }

    private static string BuildSessionRecoveryReplayPrompt(List<ChatMessage> retainedContext, string latestPrompt)
        => BuildBudgetedSessionRecoveryReplayPrompt(
            retainedContext,
            latestPrompt,
            ComputeReplayTokenBudget(DefaultFallbackContextTokenLimit));

    internal static string BuildBudgetedSessionRecoveryReplayPrompt(
        List<ChatMessage> retainedContext,
        string latestPrompt,
        long maxReplayTokens)
        => BuildReplayPrompt(
            retainedContext,
            latestPrompt,
            "The previous backend chat session is unavailable. Continue using ONLY the conversation context below.",
            "Treat the transcript as the complete conversation history so far.",
            "Latest user message:",
            maxReplayTokens);

    private static string BuildResendPrompt(
        List<ChatMessage> retainedContext,
        string prompt,
        bool wasEdited,
        bool shouldReplayPrompt,
        string promptAdditions)
    {
        var resendPrompt = wasEdited
            ? BuildEditedReplayPrompt(retainedContext, prompt)
            : shouldReplayPrompt
                ? BuildSessionRecoveryReplayPrompt(retainedContext, prompt)
                : prompt;

        return resendPrompt + promptAdditions;
    }

    private static string BuildEditedReplayPrompt(List<ChatMessage> retainedContext, string editedPrompt)
        => BuildBudgetedEditedReplayPrompt(
            retainedContext,
            editedPrompt,
            ComputeReplayTokenBudget(DefaultFallbackContextTokenLimit));

    internal static string BuildBudgetedEditedReplayPrompt(
        List<ChatMessage> retainedContext,
        string editedPrompt,
        long maxReplayTokens)
        => BuildReplayPrompt(
            retainedContext,
            editedPrompt,
            "The user edited an earlier message. Use ONLY the corrected conversation context below.",
            "Ignore any previous conversation state not included here.",
            "Latest user message (edited):",
            maxReplayTokens);

    private static string BuildReplayPrompt(
        List<ChatMessage> retainedContext,
        string latestPrompt,
        string instruction,
        string followUpInstruction,
        string latestLabel,
        long maxReplayTokens)
    {
        if (retainedContext.Count == 0)
            return latestPrompt;

        var entries = new List<(string Role, string FormattedLine, string RawContent, long Tokens)>(retainedContext.Count);
        long totalEntryTokens = 0;
        foreach (var msg in retainedContext)
        {
            if (string.IsNullOrWhiteSpace(msg.Content))
                continue;

            if (msg.Role is not ("user" or "assistant" or "system"))
                continue;

            var role = msg.Role switch
            {
                "assistant" => "Assistant",
                "system" => "System",
                _ => "User"
            };
            var trimmed = msg.Content.Trim();
            var replyMarker = msg.Role == "user"
                ? MessageReplyFormatter.DescribeForTranscript(msg.ReplyTo)
                    + ChatReferenceFormatter.DescribeForTranscript(msg.ReferencedChats)
                : "";
            var formatted = $"{role}: {replyMarker}{trimmed}";
            var tokens = EstimateReplayTokens(formatted) + 1;
            entries.Add((role, formatted, trimmed, tokens));
            totalEntryTokens += tokens;
        }

        if (entries.Count == 0)
            return latestPrompt;

        var framingTokens =
            EstimateReplayTokens(instruction)
            + EstimateReplayTokens(followUpInstruction)
            + EstimateReplayTokens("Conversation so far:")
            + EstimateReplayTokens(latestLabel)
            + EstimateReplayTokens(latestPrompt)
            + 32;

        var historyBudget = maxReplayTokens - framingTokens;

        // Fast path: full retained history fits within the prompt budget — emit verbatim unchanged.
        if (totalEntryTokens <= historyBudget)
        {
            var lines = new List<string>(entries.Count + 7)
            {
                instruction,
                followUpInstruction,
                "",
                "Conversation so far:"
            };
            foreach (var entry in entries)
                lines.Add(entry.FormattedLine);
            lines.Add("");
            lines.Add(latestLabel);
            lines.Add(latestPrompt);
            return string.Join("\n", lines);
        }

        var trimmedLines = new List<string>
        {
            instruction,
            followUpInstruction,
            ""
        };

        if (historyBudget <= 64)
        {
            trimmedLines.Add($"[Earlier conversation omitted to fit the model's prompt budget ({entries.Count} messages omitted).]");
            trimmedLines.Add("");
            trimmedLines.Add(latestLabel);
            trimmedLines.Add(latestPrompt);
            return string.Join("\n", trimmedLines);
        }

        // Reserve a small slice for a condensed summary of omitted older turns while keeping the
        // bulk of the budget (~87.5%+) for the newest turns verbatim.
        var summaryBudget = historyBudget >= 600
            ? Math.Min(MaxCondensedSummaryTokens, historyBudget / 8)
            : 0L;
        var verbatimBudget = historyBudget - summaryBudget;

        var firstKeptIndex = entries.Count;
        long verbatimTokens = 0;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var nextTokens = entries[i].Tokens;
            if (verbatimTokens + nextTokens > verbatimBudget)
                break;
            verbatimTokens += nextTokens;
            firstKeptIndex = i;
        }

        // If even the single newest retained message exceeded verbatimBudget, keep as much of it as
        // fits in historyBudget (head + tail) so we still give immediate turn context.
        string? truncatedNewestLine = null;
        if (firstKeptIndex == entries.Count)
        {
            var newest = entries[^1];
            var noticeAllowance = 64L;
            var singleBudget = Math.Max(0L, historyBudget - noticeAllowance);
            if (newest.Tokens <= singleBudget)
            {
                firstKeptIndex = entries.Count - 1;
                verbatimTokens = newest.Tokens;
            }
            else if (singleBudget >= 128)
            {
                firstKeptIndex = entries.Count - 1;
                truncatedNewestLine = TruncateLineToTokenBudget(newest.FormattedLine, singleBudget);
                verbatimTokens = EstimateReplayTokens(truncatedNewestLine);
            }
        }

        var omittedCount = firstKeptIndex;
        var keptCount = entries.Count - firstKeptIndex;
        var notice = omittedCount > 0
            ? $"[Earlier conversation trimmed to fit the model's prompt budget: {omittedCount} earlier messages condensed/omitted; newest {keptCount} messages included below.]"
            : "[Most recent turn truncated to fit the model's prompt budget.]";
        var noticeTokens = EstimateReplayTokens(notice) + 8;
        trimmedLines.Add(notice);

        var remainingSummaryBudget = Math.Max(0L, historyBudget - verbatimTokens - noticeTokens - 16);
        if (omittedCount > 0 && remainingSummaryBudget >= 120)
        {
            var summaryHeader = "Earlier turns (condensed):";
            var summaryLines = BuildCondensedEarlierTurnsSummary(
                entries,
                omittedCount,
                remainingSummaryBudget - EstimateReplayTokens(summaryHeader) - 4);
            if (summaryLines.Count > 0)
            {
                trimmedLines.Add(summaryHeader);
                trimmedLines.AddRange(summaryLines);
            }
        }

        if (keptCount > 0)
        {
            trimmedLines.Add("");
            trimmedLines.Add("Conversation so far (most recent verbatim):");
            if (truncatedNewestLine is not null)
            {
                trimmedLines.Add(truncatedNewestLine);
            }
            else
            {
                for (var i = firstKeptIndex; i < entries.Count; i++)
                    trimmedLines.Add(entries[i].FormattedLine);
            }
        }

        trimmedLines.Add("");
        trimmedLines.Add(latestLabel);
        trimmedLines.Add(latestPrompt);

        return string.Join("\n", trimmedLines);
    }

    private static List<string> BuildCondensedEarlierTurnsSummary(
        List<(string Role, string FormattedLine, string RawContent, long Tokens)> entries,
        int omittedCount,
        long tokenBudget)
    {
        if (omittedCount <= 0 || tokenBudget < 40)
            return [];

        // Keep the very first omitted turn (captures original chat goal) plus the newest omitted
        // turns leading right into the verbatim window, in chronological order.
        var selectedTail = new List<(int Index, string Line, long Tokens)>();
        long usedTokens = 0;

        string? firstLine = null;
        long firstTokens = 0;
        if (omittedCount > 1)
        {
            var candidate = FormatCondensedSummaryLine(entries[0].Role, entries[0].RawContent);
            var cost = EstimateReplayTokens(candidate) + 1;
            if (cost + 24 <= tokenBudget)
            {
                firstLine = candidate;
                firstTokens = cost;
                usedTokens += firstTokens;
            }
        }

        var lowerBound = firstLine is not null ? 1 : 0;
        for (var i = omittedCount - 1; i >= lowerBound; i--)
        {
            var line = FormatCondensedSummaryLine(entries[i].Role, entries[i].RawContent);
            var cost = EstimateReplayTokens(line) + 1;
            if (usedTokens + cost > tokenBudget)
                break;

            selectedTail.Add((i, line, cost));
            usedTokens += cost;
        }

        selectedTail.Reverse();

        var result = new List<string>(selectedTail.Count + 2);
        if (firstLine is not null)
        {
            result.Add(firstLine);
            if (selectedTail.Count > 0 && selectedTail[0].Index > 1)
                result.Add($"- [... {selectedTail[0].Index - 1} earlier messages omitted ...]");
            else if (selectedTail.Count == 0 && omittedCount > 1)
                result.Add($"- [... {omittedCount - 1} earlier messages omitted ...]");
        }
        else if (selectedTail.Count > 0 && selectedTail[0].Index > 0)
        {
            result.Add($"- [... {selectedTail[0].Index} earlier messages omitted ...]");
        }

        foreach (var item in selectedTail)
            result.Add(item.Line);

        return result;
    }

    private static string FormatCondensedSummaryLine(string role, string rawContent)
    {
        var singleLine = new StringBuilder(Math.Min(rawContent.Length, CondensedSummaryLineMaxChars + 8));
        var previousWasSpace = false;
        foreach (var ch in rawContent)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasSpace && singleLine.Length > 0)
                {
                    singleLine.Append(' ');
                    previousWasSpace = true;
                }
            }
            else
            {
                singleLine.Append(ch);
                previousWasSpace = false;
            }

            if (singleLine.Length >= CondensedSummaryLineMaxChars)
                break;
        }

        var snippet = singleLine.ToString().TrimEnd();
        if (rawContent.Length > CondensedSummaryLineMaxChars)
            snippet += "...";
        return $"- {role}: {snippet}";
    }

    private static string TruncateLineToTokenBudget(string line, long tokenBudget)
    {
        const string marker = "\n[... truncated for prompt budget ...]\n";
        var markerTokens = EstimateReplayTokens(marker);
        if (tokenBudget <= markerTokens + 16)
            return marker.Trim();

        var allowedContentTokens = tokenBudget - markerTokens;
        // Conservative lower bound on characters per token (~1 char/token worst case for non-ASCII,
        // binary-search exact prefix/suffix lengths so EstimateReplayTokens stays within budget).
        var headBudget = allowedContentTokens / 2;
        var tailBudget = allowedContentTokens - headBudget;

        var headLen = FitPrefixToTokens(line, headBudget);
        var tailLen = FitSuffixToTokens(line, tailBudget, minStart: headLen);
        if (headLen + tailLen >= line.Length)
            return line;

        return string.Concat(line.AsSpan(0, headLen), marker, line.AsSpan(line.Length - tailLen));
    }

    private static int FitPrefixToTokens(string text, long tokenBudget)
    {
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo + 1) / 2);
            if (EstimateReplayTokens(text[..mid]) <= tokenBudget)
                lo = mid;
            else
                hi = mid - 1;
        }
        if (lo > 0 && lo < text.Length && char.IsHighSurrogate(text[lo - 1]))
            lo--;
        return lo;
    }

    private static int FitSuffixToTokens(string text, long tokenBudget, int minStart)
    {
        var maxLen = Math.Max(0, text.Length - minStart);
        int lo = 0, hi = maxLen;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo + 1) / 2);
            if (EstimateReplayTokens(text[^mid..]) <= tokenBudget)
                lo = mid;
            else
                hi = mid - 1;
        }
        if (lo > 0 && lo < text.Length && char.IsLowSurrogate(text[^lo]))
            lo--;
        return lo;
    }

}

public partial class ChatMessageViewModel : ObservableObject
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

    public void NotifyLinkedChatChanged()
    {
        LinkedChatId = Message.LinkedChatId;
        LinkedChatTitle = Message.LinkedChatTitle;
        PresentationRevision++;
    }
}
