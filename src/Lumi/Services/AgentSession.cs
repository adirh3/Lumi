using System.Text.Json;
using Lumi.Localization;
using Lumi.Models;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Services;

// What a runtime's protocol can and can't do. Every runtime gets the same session configuration (instructions, tools,
// skills, agents, connectors, approvals), so none of that is optional: an adapter delivers it or fails to open.
// A session refines its service's defaults after the protocol handshake.
internal sealed record AgentCapabilities
{
    /// <summary>Finds the project's and the user's Copilot skills, agents and connectors by itself.</summary>
    public bool DiscoversConfiguration { get; init; }
    /// <summary>Runs the custom-agent roster itself, interpreting Tools as an SDK-wide allowlist.</summary>
    public bool HasNativeSubagents { get; init; }
    /// <summary>Cuts its own history back to a message, and can put files back with it. Otherwise an edit starts a new session.</summary>
    public bool CanRewind { get; init; }
    public bool CanPause { get; init; }
    public bool CanSteer { get; init; }
    /// <summary>Hands back a message sent into the running reply that the agent hasn't read yet.</summary>
    public bool CanWithdrawSteer { get; init; }
    public bool CanResume { get; init; }
    public bool CanFork { get; init; }
    /// <summary>Autopilot, Parallel and Research.</summary>
    public bool HasRunOptions { get; init; }
    public bool HasSandbox { get; init; }
    /// <summary>Can run one isolated request with no tools except the ones the feature supplies.</summary>
    public bool HasIsolatedHelpers { get; init; }
    /// <summary>Asks before it reads too, not only before it changes something.</summary>
    public bool AsksBeforeReading { get; init; }
    public bool PersistsOnCreate { get; init; }
    /// <summary>Runs the user's own AI accounts and Copilot accounts, and switches between them.</summary>
    public bool AcceptsAccountModels { get; init; }
    public bool HasModelQueue { get; init; }
    public bool HasBackgroundTasks { get; init; }
    /// <summary>What still runs in a session goes on when the chat opens it again with another configuration.</summary>
    public bool KeepsWorkOnReopen { get; init; }
    public bool HasContextManagement { get; init; }
    /// <summary>Auto-review's reviewer works within the chat's rules. One that doesn't is left out of a chat with any that restrict.</summary>
    public bool ReviewerFollowsRules { get; init; }
    public bool SupportsImages { get; init; }

    public static readonly AgentCapabilities Unavailable = new();
    public static readonly AgentCapabilities Copilot = new()
    {
        DiscoversConfiguration = true, HasNativeSubagents = true, CanRewind = true, CanPause = true, CanSteer = true, CanWithdrawSteer = true,
        CanResume = true, CanFork = true,
        HasRunOptions = true, HasSandbox = true, AsksBeforeReading = true, PersistsOnCreate = true, AcceptsAccountModels = true, HasModelQueue = true,
        HasBackgroundTasks = true, KeepsWorkOnReopen = true, HasContextManagement = true, ReviewerFollowsRules = true, SupportsImages = true,
        HasIsolatedHelpers = true
    };
}
internal sealed record AgentEfforts(string? Current, string[] Available);
internal sealed record AgentModelOptions(string? CurrentModel, IReadOnlyDictionary<string, string>? Models, AgentEfforts Efforts);

// Automatic recovery is safe only if the runtime can tell whether it accepted the prompt.
internal enum SendRecovery { None, Resume, Reconnect }

// A per-process session can be released outright. A shared server session can instead
// be detached locally for a new handle to adopt, or remain attached if that failed.
internal enum SessionDetach { Release, RetainForResume, Failed }

internal interface IAgentService
{
    AgentCapabilities Capabilities { get; }
    bool IsConnected { get; }
    Task ConnectAsync(CancellationToken ct = default);
    Task ForceReconnectAsync(CancellationToken ct = default);
    Task<bool> IsHealthyAsync(TimeSpan? timeout = null);
    IDisposable? ObserveSessions(Action reconnected, Action<string> deleted) => null;
    bool CanRetryResume(Exception error) => false;
    bool CanReplaceMissingSession(Exception error) => false;
    Task<List<ModelInfo>> GetModelsAsync(CancellationToken ct = default);
    Task<bool> RefreshModelCatalogAsync(bool force = false, CancellationToken ct = default);
    ModelCatalogSnapshot? CachedModelCatalog { get; }
    Task<AccountGetQuotaResult?> GetAccountQuotaAsync(CancellationToken ct = default);
    bool IsExternalOnly => false;
    bool IsGitHubAuthenticated => false;
    bool CanUseCopilotImages => false;
    Task<SandboxHostSupport?> GetSandboxHostSupportAsync(CancellationToken ct = default) =>
        throw new NotSupportedException();
    SandboxHostSupport? KnownSandboxHostSupport => null;
    Task<IAgentSession> CreateSessionAsync(CreateSessionOptions config, CancellationToken ct = default);
    Task<IAgentSession> ResumeSessionAsync(string sessionId, ResumeSessionOptions config, CancellationToken ct = default);
    Task<string?> RunHelperAsync(LightweightSessionOptions options, string prompt, TimeSpan timeout, CancellationToken ct) =>
        throw new NotSupportedException(Loc.Get("AgentRuntime_Incompatible"));
    SendRecovery GetSendRecovery(Exception error);
    SendFailureClassification ClassifySendFailure(int? statusCode, string? errorType, string? message, bool hasTerminalOverride);
    SendFailureClassification ClassifyPersistedSendFailure(SessionFailureDisposition? disposition, string? message);
    string UnexpectedAbortMessage => Loc.Status_RunAborted;
    Task<TResult?> UseResumedSessionReadOnlyAsync<TResult>(
        string sessionId, Func<IAgentSession, CancellationToken, Task<TResult?>> operation, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<string?> ForkSessionAsync(string? sourceSessionId, string? toEventId = null,
        string? name = null, CancellationToken ct = default) => throw new NotSupportedException();
    /// <summary>
    /// Opens connectors for an agent that runs elsewhere, with the sign-ins Lumi keeps. The session has no model and no
    /// history, only the connectors: it tells of them and controls them as a chat's session does, and nothing of it stays.
    /// </summary>
    Task<IAgentSession> OpenConnectorsAsync(SessionMcpOptions connectors, string? folder, CancellationToken ct) =>
        throw new NotSupportedException();
}

// The session's live handle stays with its adapter. Shared callers use the SDK's options and events.
internal interface IAgentSession : IAsyncDisposable
{
    IAgentService Service { get; }
    string SessionId { get; }
    bool IsConnected { get; }
    AgentCapabilities Capabilities { get; }
    AgentModelOptions? ModelOptions { get; }
    Task ValidateAsync(CancellationToken ct);
    Task SetModelAsync(string? model, SetModelOptions options, CancellationToken cancellationToken = default);
    IDisposable On<T>(Action<T> handler) where T : SessionEvent;
    Task<string> SendAsync(MessageOptions options, CancellationToken cancellationToken = default);
    Task AbortAsync(CancellationToken cancellationToken = default);
    Task ApplyTurnOptionsAsync(CancellationToken ct) => Task.CompletedTask;
    IDisposable? OnConnectionLost(Action handler) => null;
    SessionDetach TryDetachForResume() => SessionDetach.Release;

    // Null means there is no independent receipt log against which a lost send can be reconciled.
    Task<int?> GetExpectedUserMessageCountAsync(int fallback, bool verifyWithLiveEvents, CancellationToken ct);

    // Keep the SDK's request/result types, never the live RPC clients. A runtime implements
    // only the optional operations it advertises; an unsupported operation must fail closed.
    string? AppliedAccountId => null;
    bool HasTrackedAccount => false;
    bool WouldChangeAccount(string? model) => false;
    Task SelectAccountAsync(string? model, CancellationToken ct) => throw new NotSupportedException();
    Task<UsageGetMetricsResult> GetUsageAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<bool> DisableGitHubInferenceAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<CurrentModel> GetCurrentModelAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<SessionModelSwitchResult> SwitchModelAsync(SessionModelRoute route, SetModelOptions options, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<bool> HasQueuedSwitchAsync(IReadOnlyList<string> ids, CancellationToken ct) => throw new NotSupportedException();
    Task RemoveQueuedSwitchAsync(IEnumerable<string> ids) => throw new NotSupportedException();
    /// <summary>Asks for a message sent into the running reply back, unread (<see cref="AgentCapabilities.CanWithdrawSteer"/>).</summary>
    Task<QueueWithdrawMessageResult> WithdrawSteerAsync(string messageId, string prompt) => throw new NotSupportedException();
    Task<bool> SetResponseDetailAsync(ResponseDetailLevel detail, CancellationToken ct) => Task.FromResult(true);

    Task<(bool Exists, string? Content)> ReadSessionPlanAsync(CancellationToken ct = default) =>
        Task.FromResult<(bool, string?)>((false, null));
    Task<PlanReadSqlTodosWithDependenciesResult> ReadSqlTodosAsync() => throw new NotSupportedException();
    Task<IReadOnlyList<SessionEvent>> GetEventsAsync(CancellationToken ct = default) =>
        throw new NotSupportedException();
    Task<SessionRewindResult> RewindAsync(string turn, RewindFilesPreview? files, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<RewindFilesPreview> PreviewRewindAsync(string turn, CancellationToken ct) => throw new NotSupportedException();
    /// <summary>
    /// The turn whose message was sent with <paramref name="clientTurnId"/>, once the session settles: its event, or
    /// none when the session never recorded the message. Not confirmed when it doesn't settle in time.
    /// </summary>
    Task<(bool Confirmed, string? EventId)> FindRecordedTurnAsync(string clientTurnId, TimeSpan settleBudget, CancellationToken ct) =>
        throw new NotSupportedException();
    /// <summary>
    /// Goes back to before that stopped turn. A lost answer is settled by what the chat's session
    /// (<paramref name="owningSession"/>, null once the chat has another) still records.
    /// </summary>
    Task<SessionRewindResult> RewindStoppedTurnAsync(string turnEventId, string clientTurnId, RewindFilesPreview? files,
        Func<Task<IAgentSession?>> owningSession, TimeSpan settleBudget) => throw new NotSupportedException();
    /// <summary>Stops the reply, but not the sub-agents and commands in the background.</summary>
    Task<bool> InterruptMainTurnAsync() => throw new NotSupportedException();
    Task ContinueAsync(CancellationToken ct) => throw new NotSupportedException();
    Task SetDrainPausedAsync(bool paused, CancellationToken ct = default) => throw new NotSupportedException();
    Task<IList<TaskInfo>> ListTasksAsync(CancellationToken ct = default) => throw new NotSupportedException();
    Task<TaskProgress?> GetTaskProgressAsync(string id) => throw new NotSupportedException();
    Task<bool> CancelTaskAsync(string id) => throw new NotSupportedException();
    /// <summary>
    /// Commands (by task id) the agent left running, such as a server it started, that end with this session. They keep
    /// the session, but none of its replies waits for them.
    /// </summary>
    IReadOnlyCollection<string> KeptCommandIds => [];
    Task StartFleetAsync(MessageOptions options, CancellationToken ct) =>
        throw new NotSupportedException(Loc.Get("Composer_ParallelUnavailable"));
    Task<ModeSetResult> SetModeAsync(SessionMode mode, CancellationToken ct = default) => throw new NotSupportedException();
    Task<SlashCommandInvocationResult> InvokeCommandAsync(string command, string input, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<CommandList> ListCommandsAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<SkillsLoadDiagnostics> ReloadSkillsAsync() => throw new NotSupportedException();
    Task SelectAgentAsync(string? name) => throw new NotSupportedException();

    Task RequirePermissionsAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<PermissionsSetModeResult> SetPermissionModeAsync(PermissionMode mode, CancellationToken ct) =>
        throw new NotSupportedException();
    Task ResetApprovalsAsync(CancellationToken ct) => throw new NotSupportedException();
    /// <summary>False when the runtime can take Always-ask rules only at startup.</summary>
    bool TryUpdateAskLayer(ManagedSettings? layer) => false;
    Task ConfigurePermissionsAsync(bool fullAccess, bool allowReads, PermissionRulesSet rules, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<PendingPermissionRequestList> PendingPermissionsAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<bool> DecidePermissionAsync(string id, PermissionDecision decision, PermissionDecisionContext context, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<bool> GrantPathAsync(string id, PermissionDecisionContext context, CancellationToken ct) => throw new NotSupportedException();
    Task<bool> DisableSandboxAsync(string id, PermissionDecisionContext context, CancellationToken ct) => throw new NotSupportedException();
    Task<SessionSandboxResetSessionChoicesResult> ResetSandboxAsync(SandboxConfig config, SandboxConfigSource source, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<bool> UpdateSandboxAsync(SessionUpdatePermissionOptions permissions, CancellationToken ct) =>
        throw new NotSupportedException();

    Task<MetadataRecomputeContextTokensResult> RecomputeContextTokensAsync(string model, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<MetadataContextInfoResult> GetContextInfoAsync(long promptLimit, string? model, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<HistoryCompactResult> CompactAsync(CancellationToken ct) => throw new NotSupportedException();
    Task AbortCompactionAsync(CancellationToken ct) => throw new NotSupportedException();

    Task<McpServerList> ListMcpServersAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<McpConfiguredServerList> ListConfiguredMcpServersAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<bool> MoveMcpLoadingToBackgroundAsync(CancellationToken ct) => throw new NotSupportedException();
    Task SetMcpServerEnabledAsync(string server, bool enabled, CancellationToken ct = default) => throw new NotSupportedException();
    Task RestartMcpServerAsync(string server) => throw new NotSupportedException();
    Task<IList<McpTools>> ListConnectorToolsAsync(string server, CancellationToken ct) => throw new NotSupportedException();
    /// <summary>Calls a connector's tool, which is approved already, and returns its MCP result.</summary>
    Task<IDictionary<string, JsonElement>> CallConnectorToolAsync(string server, string tool, object arguments, CancellationToken ct) =>
        throw new NotSupportedException();
    bool SupportsMcpApps => false;
    Task<McpAppsReadResourceResult> ReadAppResourceAsync(string server, string uri, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<IDictionary<string, JsonElement>> CallAppToolAsync(string server, string name,
        IDictionary<string, JsonElement>? arguments, CancellationToken ct) => throw new NotSupportedException();
    Task<CanvasList> ListCanvasesAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<CanvasListOpenResult> ListOpenCanvasesAsync() => throw new NotSupportedException();
    Task<OpenCanvasInstance> OpenCanvasAsync(string canvas, string instance, string? extension, object? input, CancellationToken ct) =>
        throw new NotSupportedException();
    Task CloseCanvasAsync(string instance) => throw new NotSupportedException();
    Task<string> StartMcpOAuthLoginAsync(string serverName, Action signInWindowShown) => throw new NotSupportedException();
    Task DeclineSamplingAsync(string requestId) => throw new NotSupportedException();
}

public partial class CopilotService : IAgentService
{
    AgentCapabilities IAgentService.Capabilities => AgentCapabilities.Copilot;
    ModelCatalogSnapshot? IAgentService.CachedModelCatalog => CachedModelCatalog;
    bool IAgentService.CanRetryResume(Exception error) => error is not CopilotAccountUnavailableException;
    bool IAgentService.CanReplaceMissingSession(Exception error) =>
        IsMissingSessionError(null, AgentSessionErrors.Message(error));
    string IAgentService.UnexpectedAbortMessage => State is ConnectionState.Disconnected or ConnectionState.Error
        ? Loc.Status_ConnectionLost : Loc.Status_CopilotStoppedResponding;

    IDisposable IAgentService.ObserveSessions(Action reconnected, Action<string> deleted)
    {
        Reconnected += reconnected;
        SessionDeletedRemotely += deleted;
        return new ActionDisposable(() =>
        {
            Reconnected -= reconnected;
            SessionDeletedRemotely -= deleted;
        });
    }

    Task<TResult?> IAgentService.UseResumedSessionReadOnlyAsync<TResult>(
        string sessionId, Func<IAgentSession, CancellationToken, Task<TResult?>> operation, CancellationToken ct)
        where TResult : default =>
        UseResumedSessionReadOnlyAsync(sessionId, (session, token) => operation(AttachSession(session), token), ct);

    SendRecovery IAgentService.GetSendRecovery(Exception error)
    {
        var message = AgentSessionErrors.Message(error);
        if (error is CopilotAccountReloadRequiredException || IsMissingSessionError(null, message) || IsManagedPolicySettlementRace(error))
            return SendRecovery.Resume;
        return IsTransportError(message) ? SendRecovery.Reconnect : SendRecovery.None;
    }

    SendFailureClassification IAgentService.ClassifySendFailure(
        int? statusCode, string? errorType, string? message, bool hasTerminalOverride) =>
        !hasTerminalOverride && IsTransientServerAuthError(statusCode, errorType, message)
            ? new(SessionFailureDisposition.RetrySameSession, IsImageError: false) { IsTransientServerError = true }
            : ClassifySendFailure(statusCode, errorType, message, hasTerminalOverride);

    SendFailureClassification IAgentService.ClassifyPersistedSendFailure(SessionFailureDisposition? disposition, string? message)
        => ClassifyPersistedSendFailure(disposition, message);

    internal static bool IsTransportError(string message) =>
        message.Contains("JSON-RPC", StringComparison.OrdinalIgnoreCase)
        || message.Contains("remote party was lost", StringComparison.OrdinalIgnoreCase)
        || message.Contains("connection lost", StringComparison.OrdinalIgnoreCase)
        || message.Contains("broken pipe", StringComparison.OrdinalIgnoreCase)
        || message.Contains("pipe is being closed", StringComparison.OrdinalIgnoreCase)
        || message.Contains("stream closed", StringComparison.OrdinalIgnoreCase)
        || message.Contains("connection reset", StringComparison.OrdinalIgnoreCase)
        || message.Contains("connection aborted", StringComparison.OrdinalIgnoreCase)
        || message.Contains("transport connection", StringComparison.OrdinalIgnoreCase);

    internal IAgentSession AttachSession(CopilotSession session) => new CopilotAgentSession(this, session);

    async Task<IAgentSession> IAgentService.CreateSessionAsync(CreateSessionOptions config, CancellationToken ct)
        => AttachSession(await CreateSessionAsync(config, ct).ConfigureAwait(false));

    async Task<IAgentSession> IAgentService.ResumeSessionAsync(string sessionId, ResumeSessionOptions config, CancellationToken ct)
        => AttachSession(await ResumeSessionAsync(sessionId, config, ct).ConfigureAwait(false));

    async Task<IAgentSession> IAgentService.OpenConnectorsAsync(SessionMcpOptions connectors, string? folder, CancellationToken ct)
    {
        await ConnectAsync(ct).ConfigureAwait(false);
        var all = connectors.Servers ?? new SessionServers();
        var others = all.Where(static server => server.Value is not McpHttpServerConfig remote || !GitHubMcpWebSearchBootstrap.IsGitHubCopilotMcpUrl(remote.Url))
            .ToDictionary();
        if (others.Count < all.Count)
            try
            {
                return await OpenAsync(all, usesGitHub: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // GitHub's own connector signs in with the GitHub account picked in Lumi, which can be gone or signed out.
                System.Diagnostics.Trace.TraceWarning("[Copilot] GitHub's connector is left out: {0}", ex.Message);
            }
        return await OpenAsync(others, usesGitHub: false).ConfigureAwait(false);

        async Task<IAgentSession> OpenAsync(IDictionary<string, McpServerConfig> servers, bool usesGitHub)
        {
            var definitions = ((connectors.Servers as SessionServers)?.Definitions ?? []).Where(server => servers.ContainsKey(server.Key)).ToDictionary();
            // Cancelling this only forgets the session, which the runtime opens all the same.
            var session = await CreateSessionAsync(SessionConfigBuilder.BuildForConnectors(
                connectors, servers.Where(server => !definitions.ContainsKey(server.Key)).ToDictionary(), folder), CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (usesGitHub)
                    await SelectGitHubAccountAsync(session, model: null, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return new ConnectorSession(this, session, definitions);
            }
            catch
            {
                await DisposeAndDeleteSessionAsync(session).ConfigureAwait(false);
                throw;
            }
        }
    }
}

/// <summary>
/// The session in which Lumi's runtime holds the connectors of an agent that runs elsewhere. Nothing resumes it, so it is
/// deleted when it is let go.
/// </summary>
internal sealed class ConnectorSession : CopilotAgentSession
{
    private readonly IReadOnlyDictionary<string, string> _definitions;
    private readonly Task _opened;

    /// <param name="definitions">The connectors the runtime would discover by itself, which it opens from its own definition of them.</param>
    public ConnectorSession(CopilotService owner, CopilotSession session, IReadOnlyDictionary<string, string> definitions) : base(owner, session)
    {
        _definitions = definitions;
        _opened = Task.WhenAll(definitions.Keys.Select(OpenAsync));
    }

    private async Task OpenAsync(string name)
    {
        try
        {
            using var definition = JsonDocument.Parse(_definitions[name]);
            // This also starts one that never ran, and leaves one alone that is switched off.
            await Session.Rpc.Mcp.RestartServerAsync(name, definition.RootElement).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The list says so too.
            System.Diagnostics.Trace.TraceWarning("[Copilot] {0} didn't open: {1}", name, ex.Message);
        }
    }

    public override async Task<McpServerList> ListMcpServersAsync(CancellationToken ct)
    {
        await _opened.WaitAsync(ct).ConfigureAwait(false);
        return await base.ListMcpServersAsync(ct).ConfigureAwait(false);
    }

    public override async Task SetMcpServerEnabledAsync(string server, bool enabled, CancellationToken ct = default)
    {
        await base.SetMcpServerEnabledAsync(server, enabled, ct).ConfigureAwait(false);
        // The runtime doesn't know how to start one that was off from the beginning.
        if (enabled && _definitions.ContainsKey(server) && !(await Session.Rpc.Mcp.IsServerRunningAsync(server, ct).ConfigureAwait(false)).Running)
            await OpenAsync(server).WaitAsync(ct).ConfigureAwait(false);
    }

    public override ValueTask DisposeAsync() => new(Owner.DisposeAndDeleteSessionAsync(Session));
}

internal class CopilotAgentSession(CopilotService owner, CopilotSession session) : IAgentSession
{
    private readonly long _generation = owner.ConnectionGeneration;

    protected CopilotService Owner => owner;
    protected CopilotSession Session => session;

    public IAgentService Service => owner;
    public string SessionId => session.SessionId;
    public bool IsConnected => _generation == owner.ConnectionGeneration;
    public AgentCapabilities Capabilities => AgentCapabilities.Copilot;
    public AgentModelOptions? ModelOptions => null; // Copilot publishes its catalog independently of a session.
    public string? AppliedAccountId => owner.GetAppliedAccountId(session);
    public bool HasTrackedAccount => owner.HasTrackedAccount(session);
    public bool WouldChangeAccount(string? model) => owner.WouldChangeGitHubAccount(session, model);
    public Task SelectAccountAsync(string? model, CancellationToken ct) => owner.SelectGitHubAccountAsync(session, model, ct);
    public Task ApplyTurnOptionsAsync(CancellationToken ct) => owner.ApplyProgrammaticToolCallingForTurnAsync(session, ct);
    public Task<(bool Exists, string? Content)> ReadSessionPlanAsync(CancellationToken ct = default) =>
        owner.ReadSessionPlanAsync(session, ct);
    public Task<IReadOnlyList<SessionEvent>> GetEventsAsync(CancellationToken ct = default) => session.GetEventsAsync(ct);
    public SessionDetach TryDetachForResume() => owner.TryDetachSessionFromSdkRegistry(session)
        ? SessionDetach.RetainForResume : SessionDetach.Failed;

    public IDisposable OnConnectionLost(Action handler)
    {
        void Exited(long generation)
        {
            if (generation == _generation)
                handler();
        }
        owner.CliProcessExited += Exited;
        return new ActionDisposable(() => owner.CliProcessExited -= Exited);
    }

    public async Task ValidateAsync(CancellationToken ct)
    {
        if (!IsConnected || !await owner.IsHealthyAsync(TimeSpan.FromSeconds(2)))
            throw new InvalidOperationException(Loc.Status_ConnectionLost);
        await ReadSessionPlanAsync(ct);
    }

#pragma warning disable GHCP001
    public async Task<bool> InterruptMainTurnAsync() => (await session.Rpc.InterruptMainTurnAsync()).Interrupted;
    public Task ContinueAsync(CancellationToken ct) => session.Rpc.SendMessagesAsync([], cancellationToken: ct);
    public Task SetDrainPausedAsync(bool paused, CancellationToken ct = default) =>
        session.Rpc.Queue.SetDrainPausedAsync(paused, ct);
    public Task<CurrentModel> GetCurrentModelAsync(CancellationToken ct) => session.Rpc.Model.GetCurrentAsync(ct);
    public Task<SessionModelSwitchResult> SwitchModelAsync(SessionModelRoute route, SetModelOptions options, CancellationToken ct) =>
        SessionModelSwitch.SwitchAsync(session, route, options, ct);
    public async Task<bool> HasQueuedSwitchAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        (await session.Rpc.Queue.PendingItemsAsync(ct)).Items.Any(item => ids.Contains(item.Id));
    public Task RemoveQueuedSwitchAsync(IEnumerable<string> ids) => SessionModelSwitch.RemoveQueuedAsync(session, ids);
    public Task<QueueWithdrawMessageResult> WithdrawSteerAsync(string messageId, string prompt) =>
        session.Rpc.Queue.WithdrawMessageAsync(messageId, prompt);
    public Task<SessionRewindResult> RewindAsync(string turn, RewindFilesPreview? files, CancellationToken ct) =>
        SessionRewind.RewindAsync(session, turn, files, ct);
    public Task<RewindFilesPreview> PreviewRewindAsync(string turn, CancellationToken ct) =>
        SessionRewind.PreviewFilesAsync(session, turn, ct);
    public Task<(bool Confirmed, string? EventId)> FindRecordedTurnAsync(string clientTurnId, TimeSpan settleBudget, CancellationToken ct) =>
        SessionRewind.FindRecordedTurnAsync(session, clientTurnId, settleBudget, ct);
    public Task<SessionRewindResult> RewindStoppedTurnAsync(string turnEventId, string clientTurnId, RewindFilesPreview? files,
        Func<Task<IAgentSession?>> owningSession, TimeSpan settleBudget) =>
        SessionRewind.RewindStoppedTurnAsync(session, turnEventId, clientTurnId, files,
            async () => await owningSession() is CopilotAgentSession live ? live.Session : null, settleBudget);
    public Task<IList<TaskInfo>> ListTasksAsync(CancellationToken ct = default) => CopilotSessionTasks.ListAsync(session, ct);
    public Task<TaskProgress?> GetTaskProgressAsync(string id) => CopilotSessionTasks.GetProgressAsync(session, id);
    public async Task<bool> CancelTaskAsync(string id) => (await session.Rpc.Tasks.CancelAsync(id)).Cancelled;
    public Task<ModeSetResult> SetModeAsync(SessionMode mode, CancellationToken ct = default) =>
        session.Rpc.Mode.SetAsync(mode, cancellationToken: ct);
    public Task<SlashCommandInvocationResult> InvokeCommandAsync(string command, string input, CancellationToken ct) =>
        session.Rpc.Commands.InvokeAsync(command, input, cancellationToken: ct);
    public Task<CommandList> ListCommandsAsync(CancellationToken ct) => session.Rpc.Commands.ListAsync(null, ct);
    public Task<SkillsLoadDiagnostics> ReloadSkillsAsync() => session.Rpc.Skills.ReloadAsync();
    public Task SelectAgentAsync(string? name) => name is null ? session.Rpc.Agent.DeselectAsync() : session.Rpc.Agent.SelectAsync(name);
    public Task<PlanReadSqlTodosWithDependenciesResult> ReadSqlTodosAsync() =>
        session.Rpc.Plan.ReadSqlTodosWithDependenciesAsync(CancellationToken.None);
    public Task<UsageGetMetricsResult> GetUsageAsync(CancellationToken ct) => session.Rpc.Usage.GetMetricsAsync(ct);
    public async Task<bool> SetResponseDetailAsync(ResponseDetailLevel detail, CancellationToken ct) =>
        (await session.Rpc.Options.UpdateAsync(
            inference: new SessionUpdateInferenceOptions { Verbosity = SessionConfigBuilder.CreateResponseVerbosity(detail) },
            cancellationToken: ct)).Success;
    public async Task<bool> DisableGitHubInferenceAsync(CancellationToken ct) =>
        (await session.Rpc.Options.UpdateAsync(
            github: new SessionUpdateGitHubOptions { Capi = new() { Enabled = false } }, cancellationToken: ct)).Success;

    public async Task RequirePermissionsAsync(CancellationToken ct)
    {
        if (!(await session.Rpc.Permissions.SetRequiredAsync(true, cancellationToken: ct)).Success)
            throw new InvalidOperationException(Loc.Get("Approval_PolicyNotApplied"));
    }

    public Task<PermissionsSetModeResult> SetPermissionModeAsync(PermissionMode mode, CancellationToken ct) =>
        session.Rpc.Permissions.SetModeAsync(mode, cancellationToken: ct);

    public async Task ResetApprovalsAsync(CancellationToken ct)
    {
        if (!(await session.Rpc.Permissions.ResetSessionApprovalsAsync(includeLocation: false, ct)).Success)
            throw new InvalidOperationException(Loc.Get("Approval_PolicyNotApplied"));
    }

    public async Task ConfigurePermissionsAsync(bool fullAccess, bool allowReads, PermissionRulesSet rules, CancellationToken ct)
    {
        var result = await session.Rpc.Permissions.ConfigureAsync(
            approveAllToolPermissionRequests: fullAccess ? null : false,
            approveAllReadPermissionRequests: allowReads, rules: rules, cancellationToken: ct);
        if (!result.Success)
            throw new InvalidOperationException(Loc.Get("Approval_PolicyNotApplied"));
    }

    public Task<PendingPermissionRequestList> PendingPermissionsAsync(CancellationToken ct) =>
        session.Rpc.Permissions.PendingRequestsAsync(ct);
    public async Task<bool> DecidePermissionAsync(string id, PermissionDecision decision, PermissionDecisionContext context, CancellationToken ct) =>
        (await session.Rpc.Permissions.HandlePendingPermissionRequestAsync(id, decision, context, ct)).Success;
    public async Task<bool> GrantPathAsync(string id, PermissionDecisionContext context, CancellationToken ct) =>
        (await session.Rpc.Sandbox.GrantPathForRequestAsync(id, context, ct)).Success;
    public async Task<bool> DisableSandboxAsync(string id, PermissionDecisionContext context, CancellationToken ct) =>
        (await session.Rpc.Sandbox.DisableForSessionAsync(id, context, ct)).Success;
    public Task<SessionSandboxResetSessionChoicesResult> ResetSandboxAsync(SandboxConfig config, SandboxConfigSource source, CancellationToken ct) =>
        session.Rpc.Sandbox.ResetSessionChoicesAsync(config, source, ct);
    public async Task<bool> UpdateSandboxAsync(SessionUpdatePermissionOptions permissions, CancellationToken ct) =>
        (await session.Rpc.Options.UpdateAsync(permissions: permissions, cancellationToken: ct)).Success;

    public Task<MetadataRecomputeContextTokensResult> RecomputeContextTokensAsync(string model, CancellationToken ct) =>
        session.Rpc.Metadata.RecomputeContextTokensAsync(model, ct);
    public Task<MetadataContextInfoResult> GetContextInfoAsync(long promptLimit, string? model, CancellationToken ct) =>
        session.Rpc.Metadata.ContextInfoAsync(promptLimit, 0, selectedModel: model, cancellationToken: ct);
    public Task<HistoryCompactResult> CompactAsync(CancellationToken ct) =>
        session.Rpc.History.CompactAsync(new SessionHistoryCompactRequest { Trigger = SessionHistoryCompactRequestTrigger.Manual }, ct);
    public Task AbortCompactionAsync(CancellationToken ct) => session.Rpc.History.AbortManualCompactionAsync(ct);

    public virtual Task<McpServerList> ListMcpServersAsync(CancellationToken ct) => session.Rpc.Mcp.ListAsync(ct);
    public Task<McpConfiguredServerList> ListConfiguredMcpServersAsync(CancellationToken ct) => session.Rpc.Mcp.ListConfiguredAsync(ct);
    public async Task<bool> MoveMcpLoadingToBackgroundAsync(CancellationToken ct) =>
        (await session.Rpc.Mcp.MoveLoadingToBackgroundAsync(ct)).MovedToBackground;
    public virtual Task SetMcpServerEnabledAsync(string server, bool enabled, CancellationToken ct = default) =>
        enabled ? session.Rpc.Mcp.EnableAsync(server, cancellationToken: ct) : session.Rpc.Mcp.DisableAsync(server, cancellationToken: ct);
    public Task RestartMcpServerAsync(string server) => session.Rpc.Mcp.RestartServerAsync(server, null);
    public async Task<IList<McpTools>> ListConnectorToolsAsync(string server, CancellationToken ct) =>
        (await session.Rpc.Mcp.ListToolsAsync(server, ct)).Tools;
    public async Task<IDictionary<string, JsonElement>> CallConnectorToolAsync(string server, string tool, object arguments, CancellationToken ct) =>
        await session.Rpc.Mcp.CallToolAsync(server, tool, arguments, ct) ?? new Dictionary<string, JsonElement>();
    public bool SupportsMcpApps => session.Capabilities.Ui?.McpApps == true;
    public Task<McpAppsReadResourceResult> ReadAppResourceAsync(string server, string uri, CancellationToken ct) =>
        session.Rpc.Mcp.Apps.ReadResourceAsync(server, uri, ct);
    public Task<IDictionary<string, JsonElement>> CallAppToolAsync(string server, string name,
        IDictionary<string, JsonElement>? arguments, CancellationToken ct) =>
        session.Rpc.Mcp.Apps.CallToolAsync(server, name, server, arguments, null, ct);
    public Task<CanvasList> ListCanvasesAsync(CancellationToken ct) => session.Rpc.Canvas.ListAsync(ct);
    public Task<CanvasListOpenResult> ListOpenCanvasesAsync() => session.Rpc.Canvas.ListOpenAsync();
    public Task<OpenCanvasInstance> OpenCanvasAsync(string canvas, string instance, string? extension, object? input, CancellationToken ct) =>
        session.Rpc.Canvas.OpenAsync(canvas, instance, extension, input, ct);
    public Task CloseCanvasAsync(string instance) => session.Rpc.Canvas.CloseAsync(instance);
    public Task<string> StartMcpOAuthLoginAsync(string serverName, Action signInWindowShown) =>
        owner.StartMcpOAuthLoginAsync(session, serverName, signInWindowShown: signInWindowShown);
    public Task DeclineSamplingAsync(string requestId) => session.Rpc.Ui.HandlePendingSamplingAsync(requestId);
#pragma warning restore GHCP001

#if DEBUG
    internal Task InitializeToolsAsync(CancellationToken ct) => session.Rpc.Tools.InitializeAndValidateAsync(ct);
    internal Task ExecuteToolAsync(string name, JsonElement args, string id, CancellationToken ct) =>
        session.Rpc.Tools.ExecuteAsync(name, args, id, ct);
    internal async Task<object> DiagnoseAppAsync(string? server) => server is null
        ? await session.Rpc.Canvas.ListAsync() : await session.Rpc.Mcp.Apps.DiagnoseAsync(server);
    internal SessionCapabilities SdkCapabilities => session.Capabilities;
#endif

    public Task SetModelAsync(string? model, SetModelOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        return session.SetModelAsync(model, options, cancellationToken);
    }

    public IDisposable On<T>(Action<T> handler) where T : SessionEvent => session.On(handler);
    public Task<string> SendAsync(MessageOptions options, CancellationToken cancellationToken = default) =>
        session.SendAsync(options, cancellationToken);

    public async Task StartFleetAsync(MessageOptions options, CancellationToken ct)
    {
        var result = await session.Rpc.Fleet.StartAsync(options.Prompt, options.Attachments, cancellationToken: ct)
            .ConfigureAwait(false);
        if (!result.Started)
            throw new InvalidOperationException(Loc.Get("Composer_ParallelUnavailable"));
    }

    public async Task<int?> GetExpectedUserMessageCountAsync(int fallback, bool verifyWithLiveEvents, CancellationToken ct)
    {
        // The idle session's log avoids transferring the whole history. After interruption or
        // recovery it can lag a prompt the runtime already accepted, so check the live log too.
        var observed = await PendingTurnRecoveryAnalyzer.TryCountSessionUserMessagesAsync(SessionId, ct)
            .ConfigureAwait(false);
        if (observed is null || verifyWithLiveEvents)
        {
            try
            {
                var events = await session.GetEventsAsync(ct).ConfigureAwait(false);
                observed = Math.Max(observed ?? 0, PendingTurnRecoveryAnalyzer.CountUserMessages(events));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                System.Diagnostics.Trace.TraceWarning("[Chat] Couldn't check the live message count: {0}", ex.Message);
            }
        }
        return observed + 1 ?? Math.Max(1, fallback);
    }

    public virtual ValueTask DisposeAsync() => new(owner.ReleaseSessionAsync(session));

    public async Task AbortAsync(CancellationToken ct)
    {
        var result = await session.Rpc.AbortAsync(cancellationToken: ct).ConfigureAwait(false);
        if (!result.Success)
            throw new InvalidOperationException(result.Error ?? Loc.Status_StopRejected);
    }
}

internal static class AgentSessionErrors
{
    public static string Message(Exception error)
    {
        if (error.InnerException is null)
            return error.Message;

        var message = new System.Text.StringBuilder(error.Message);
        for (var current = error.InnerException; current is not null; current = current.InnerException)
            message.Append(" → ").Append(current.Message);
        return message.ToString();
    }
}
