using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Services.Acp;

// Lumi holds the connectors, so what the chat asks about them is answered by the session that opened them.
internal sealed partial class AcpAgentSession
{
    // The tools each connector had when the agent's process started. Agents read them only when a session opens.
    private readonly ConcurrentDictionary<string, (int Version, JsonArray Tools)> _lent = new(StringComparer.OrdinalIgnoreCase);

    private void OnConnectorEvent(SessionEvent evt)
    {
        lock (_gate)
            Emit(evt);
    }

    private JsonNode? LentTool(string server, string tool) =>
        _lent.GetValueOrDefault(server).Tools?.FirstOrDefault(known => (string?)known!["name"] == tool);

    private AcpToolCall DescribeConnectorCall(AcpToolCall call, JsonNode? tool) => call with
    {
        Title = (string?)tool?["title"], IsReadOnly = (bool?)tool?["annotations"]?["readOnlyHint"] == true,
        Transport = _connectors.TransportOf(call.Server!)
    };

    /// <summary>A connector as an MCP server of the agent's, whose tools take the note its model adds to a call.</summary>
    private AcpMcpServer Lend(string name) => new(name, _ =>
    {
        var tools = _lent[name].Tools.DeepClone().AsArray();
        if (_owner.NoteArgument is { } note)
            foreach (var tool in tools)
                (tool!["inputSchema"]!["properties"] ??= new JsonObject())[note] ??= new JsonObject { ["type"] = "string" };
        return Task.FromResult(tools);
    }, (tool, arguments) =>
    {
        if (LentTool(name, tool) is not { } definition)
            return Task.FromResult(AcpToolServer.Result("This connector tool isn't available.", failed: true));
        // Unless the connector has an argument of that name itself, it would refuse the call.
        if (_owner.NoteArgument is { } note
            && definition["inputSchema"]?["properties"]?[note] is null)
            arguments.Remove(note);
        return CallConnectorAsync(name, tool, arguments, definition);
    });

    /// <summary>
    /// The MCP servers for a process that starts: Lumi's own, and the connectors that have tools now. It isn't told of the
    /// others, because a CLI can keep what it last heard of a connector for all of its sessions.
    /// </summary>
    private async Task<JsonArray> LendAsync(CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await _connectors.SettleAsync(patience.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The tools of one that is slow to start reach the agent with the next message.
        }
        foreach (var name in _connectors.Names)
        {
            var version = _connectors.VersionOf(name);
            var tools = await _connectors.ListToolsAsync(name, ct).ConfigureAwait(false);
            _lent[name] = (tools is null ? -1 : version, tools ?? []);
        }
        return [.. _servers.Where(server => !_lent.TryGetValue((string)server!["name"]!, out var lent) || lent.Tools.Count > 0)
            .Select(static server => server!.DeepClone())];
    }

    /// <summary>Once a connector has other tools than the agent was told of, as after a sign-in, its process has to start again.</summary>
    private async Task TakeInConnectorsAsync(CancellationToken ct)
    {
        if (_connectors.Names.Count == 0)
            return;
        await _connectors.OpenAsync(ct).ConfigureAwait(false);
        await _connectors.SettleAsync(ct).ConfigureAwait(false);
        var isOutdated = false;
        foreach (var (name, lent) in _lent)
            if (_connectors.VersionOf(name) is var version && version != lent.Version
                && await _connectors.ListToolsAsync(name, ct).ConfigureAwait(false) is { } tools)
            {
                if (JsonNode.DeepEquals(tools, lent.Tools))
                    _lent[name] = (version, lent.Tools);
                else
                    isOutdated = true;
            }
        lock (_gate)
        {
            if (!isOutdated || _turn is not null || _isResting || _commands.Count > 0)
                return;
            // Replacing the whole session would also stop any sub-agents. Otherwise a chat that
            // can't resume reopens with its transcript, before this message reaches the CLI.
            if (!Capabilities.CanResume && _hasConversation && _subagents.Count > 0)
                return;
            Rest();
            if (!_isResting)
                throw Closed();
        }
    }

    public Task<McpServerList> ListMcpServersAsync(CancellationToken ct) => _connectors.ListAsync(ct);

    public async Task<McpConfiguredServerList> ListConfiguredMcpServersAsync(CancellationToken ct) =>
        await (await _connectors.OpenAsync(ct).ConfigureAwait(false)).ListConfiguredMcpServersAsync(ct).ConfigureAwait(false);

    // Only the next message waits for them, and not for one that is switched off.
    public Task<bool> MoveMcpLoadingToBackgroundAsync(CancellationToken ct) => Task.FromResult(true);

    public Task SetMcpServerEnabledAsync(string server, bool enabled, CancellationToken ct = default) => _connectors.SetEnabledAsync(server, enabled, ct);

    public async Task RestartMcpServerAsync(string server) =>
        await (await _connectors.OpenAsync(CancellationToken.None).ConfigureAwait(false)).RestartMcpServerAsync(server).ConfigureAwait(false);

    public async Task<string> StartMcpOAuthLoginAsync(string serverName, Action signInWindowShown) =>
        await (await _connectors.OpenAsync(CancellationToken.None).ConfigureAwait(false)).StartMcpOAuthLoginAsync(serverName, signInWindowShown).ConfigureAwait(false);

    public async Task DeclineSamplingAsync(string requestId) =>
        await (await _connectors.OpenAsync(CancellationToken.None).ConfigureAwait(false)).DeclineSamplingAsync(requestId).ConfigureAwait(false);
}
