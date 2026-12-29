using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lumi.Services.EmbeddedApps;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Services.Acp;

/// <summary>
/// A chat's connectors. Lumi opens them itself and lends their tools to the chat's agents, so a sign-in or a key never
/// reaches an agent, and a connector works the same whichever agent uses it.
/// </summary>
/// <param name="host">Opens them. All of Lumi's chats share the sign-ins it keeps.</param>
/// <param name="raise">Hears what happens to them.</param>
internal sealed class AcpConnectors(IAgentService? host, SessionMcpOptions? options, string? folder, Action<SessionEvent> raise) : IAsyncDisposable
{
    private sealed class Connector(McpServerConfig config)
    {
        private McpServerStatus? _settled;
        private int _version;

        public bool IsGitHubs { get; } = config is McpHttpServerConfig remote && GitHubMcpWebSearchBootstrap.IsGitHubCopilotMcpUrl(remote.Url);
        public McpServerTransport Transport { get; } = config is McpStdioServerConfig ? McpServerTransport.Stdio : McpServerTransport.Http;
        public bool Offers(string tool) => config.Tools is not { } offered || offered.Contains("*") || offered.Contains(tool);
        public McpServerStatus Status { get; private set; } = McpServerStatus.Pending;

        /// <summary>Goes up whenever its tools may have come, gone or changed.</summary>
        public int Version => _version;

        public bool IsStarting => Status == McpServerStatus.Pending || Status == McpServerStatus.NotConfigured || Status.Value == "starting";

        public void Report(McpServerStatus status)
        {
            Status = status;
            if (IsStarting || _settled == status)
                return;
            _settled = status;
            Changed();
        }

        public void Changed() => Interlocked.Increment(ref _version);
    }

    private readonly Dictionary<string, Connector> _connectors = (options?.Servers ?? new Dictionary<string, McpServerConfig>())
        .ToDictionary(static server => server.Key, static server => new Connector(server.Value), StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _opening = new(1, 1);
    private volatile IAgentSession? _session;
    private bool _isClosed;

    /// <summary>Those an agent can borrow. One can't go by the name that Lumi's own tools have.</summary>
    public IReadOnlyCollection<string> Names { get; } =
        [.. (options?.Servers?.Keys ?? []).Where(static name => !name.Equals(AcpToolServer.Name, StringComparison.OrdinalIgnoreCase))];

    public int VersionOf(string name) => _connectors[name].Version;

    public McpServerTransport? TransportOf(string name) => _connectors.GetValueOrDefault(name)?.Transport;

    /// <summary>The session that holds them. Its runtime can restart, and it is opened again then.</summary>
    public async Task<IAgentSession> OpenAsync(CancellationToken ct)
    {
        if (_session is { IsConnected: true } ready)
            return ready;
        await _opening.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The chat can still ask how they are doing while it closes.
            ObjectDisposedException.ThrowIf(_isClosed, this);
            if (_session is { IsConnected: true } opened)
                return opened;
            if (_session is { } gone)
            {
                _session = null;
                foreach (var connector in _connectors.Values)
                    if (connector.Status != McpServerStatus.Disabled)
                        connector.Report(McpServerStatus.Pending);
                await gone.DisposeAsync().ConfigureAwait(false);
            }

            var session = await (host ?? throw new NotSupportedException()).OpenConnectorsAsync(options!, folder, ct).ConfigureAwait(false);
            session.On<SessionMcpServerStatusChangedEvent>(change =>
            {
                _connectors.GetValueOrDefault(change.Data.ServerName)?.Report(change.Data.Status);
                raise(change);
            });
            session.On<McpToolsListChangedEvent>(change => _connectors.GetValueOrDefault(change.Data.ServerName)?.Changed());
            session.On<SamplingRequestedEvent>(raise);
            _ = CatchUpAsync(session);
            return _session = session;
        }
        finally
        {
            _opening.Release();
        }
    }

    // A change can come before anyone listens, or not at all. A message would wait for one that seems to be starting.
    private async Task CatchUpAsync(IAgentSession session)
    {
        try
        {
            foreach (var server in (await ListAsync(session, CancellationToken.None).ConfigureAwait(false)).Servers)
                if (_connectors.GetValueOrDefault(server.Name) is { IsStarting: true } connector)
                    connector.Report(server.Status);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[ACP] The connectors' states couldn't be read: {0}", ex.Message);
        }
    }

    /// <summary>All connectors and their states, once each has started or failed to.</summary>
    public async Task<McpServerList> ListAsync(CancellationToken ct) => await ListAsync(await OpenAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    private async Task<McpServerList> ListAsync(IAgentSession session, CancellationToken ct)
    {
        var list = await session.ListMcpServersAsync(ct).ConfigureAwait(false);
        // Lumi's runtime says nothing of one it leaves out, as it does with GitHub's when there is no GitHub account.
        foreach (var (name, connector) in _connectors)
            if (!list.Servers.Any(server => string.Equals(server.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                connector.Report(McpServerStatus.Failed);
                list.Servers.Add(new()
                {
                    Name = name, Status = McpServerStatus.Failed, Error = connector.IsGitHubs ? "it needs a GitHub account in Lumi" : "Lumi's runtime left it out"
                });
            }
        return list;
    }

    public async Task SetEnabledAsync(string name, bool enabled, CancellationToken ct)
    {
        // One the session never had comes with the next session.
        if (!_connectors.TryGetValue(name, out var connector))
            throw new NotSupportedException();
        // It stays off if their session has to be opened again.
        var off = (options!.DisabledServers ?? []).Where(other => !string.Equals(other, name, StringComparison.OrdinalIgnoreCase));
        options.DisabledServers = [.. enabled ? off : off.Append(name)];
        // Lumi's runtime switches off one that is still starting only once it has started. Nobody has to wait for that,
        // while the next message waits for one that is starting now.
        connector.Report(enabled ? McpServerStatus.Pending : McpServerStatus.Disabled);
        try
        {
            var session = await OpenAsync(ct).ConfigureAwait(false);
            await session.SetMcpServerEnabledAsync(name, enabled, ct).ConfigureAwait(false);
            _ = CatchUpAsync(session);
        }
        catch when (enabled)
        {
            connector.Report(McpServerStatus.Failed);
            throw;
        }
    }

    /// <summary>Waits while any of them is starting. A session that is lost meanwhile would never tell.</summary>
    public async Task SettleAsync(CancellationToken ct)
    {
        while (_session is not { IsConnected: false } && _connectors.Values.Any(static connector => connector.IsStarting))
            await Task.Delay(50, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The tools of a connector as MCP lists them, without those the user switched off or meant only for the connector's own
    /// app. None unless it is connected, and null when it doesn't answer.
    /// </summary>
    public async Task<JsonArray?> ListToolsAsync(string name, CancellationToken ct)
    {
        var connector = _connectors[name];
        if (connector.Status != McpServerStatus.Connected)
            return [];
        try
        {
            var session = await OpenAsync(ct).ConfigureAwait(false);
            return [.. (await session.ListConnectorToolsAsync(name, ct).ConfigureAwait(false))
                .Where(tool => connector.Offers(tool.Name) && tool.Ui?.Visibility?.Contains(McpToolUiVisibility.Model) != false).Select(Describe)];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Trace.TraceWarning("[ACP] {0} didn't list its tools: {1}", name, ex.Message);
            return null;
        }
    }

    /// <summary>What a connector's tool answers, as MCP says it.</summary>
    public async Task<JsonObject> CallToolAsync(string name, string tool, JsonObject arguments, CancellationToken ct)
    {
        if (!_connectors[name].Offers(tool))
            return AcpToolServer.Result("The user switched this tool off.", failed: true);
        try
        {
            var session = await OpenAsync(ct).ConfigureAwait(false);
            var result = EmbeddedAppData.ToJsonObject(await session.CallConnectorToolAsync(name, tool, AcpToolCall.ToElement(arguments), ct).ConfigureAwait(false));
            result["content"] ??= new JsonArray();
            return result;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return AcpToolServer.Result(AgentSessionErrors.Message(ex), failed: true);
        }
    }

    private static JsonObject Describe(McpTools tool)
    {
        static JsonObject? Schema(IDictionary<string, JsonElement>? schema) => schema is null ? null : EmbeddedAppData.ToJsonObject(schema);
        var described = new JsonObject
        {
            ["name"] = tool.Name, ["title"] = tool.Title, ["description"] = tool.Description,
            ["inputSchema"] = Schema(tool.InputSchema) ?? new() { ["type"] = "object" }, ["outputSchema"] = Schema(tool.OutputSchema)
        };
        if (tool.Annotations is { } hints)
            described["annotations"] = new JsonObject
            {
                ["title"] = hints.Title, ["readOnlyHint"] = hints.ReadOnlyHint, ["destructiveHint"] = hints.DestructiveHint,
                ["idempotentHint"] = hints.IdempotentHint, ["openWorldHint"] = hints.OpenWorldHint
            };
        // MCP leaves out what a tool doesn't have.
        foreach (var part in new[] { described, described["annotations"] as JsonObject })
            foreach (var empty in part?.Where(static field => field.Value is null).Select(static field => field.Key).ToArray() ?? [])
                part!.Remove(empty);
        return described;
    }

    public async ValueTask DisposeAsync()
    {
        await _opening.WaitAsync().ConfigureAwait(false);
        try
        {
            _isClosed = true;
            if (_session is { } session)
                await session.DisposeAsync().ConfigureAwait(false);
            _session = null;
        }
        finally
        {
            _opening.Release();
        }
    }
}
