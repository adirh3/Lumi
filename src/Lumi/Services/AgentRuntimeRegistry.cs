using System.Collections.Concurrent;
using System.Diagnostics;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.Acp;
using Lumi.Services.Discover;
using Microsoft.Copilot;

namespace Lumi.Services;

// A null runtime id is the original Copilot runtime, including all BYOK accounts.
// A registered but unavailable runtime still owns its saved chats.
internal sealed record AgentRuntime(string? Id, string Name, IAgentService? Service)
{
    public AgentCapabilities Capabilities => Service?.Capabilities ?? AgentCapabilities.Unavailable;
    public string UnavailableMessage => Id is null ? Loc.Remote_ModelUnavailable : Loc.Get("AgentRuntime_NotConnected", Name);
    public IAgentService RequireService() => Service ?? throw new InvalidOperationException(UnavailableMessage);

    public IReadOnlyList<ModelInfo> Models => Service?.CachedModelCatalog?.Models ?? [];

    public IEnumerable<string> DraftSelections() => Models is { Count: > 0 } models
        ? models.Select(model => Selection(model.Id)) : [Selection()];

    public string Selection(string? model = null)
    {
        if (Id is null)
            return model ?? throw new ArgumentNullException(nameof(model));
        var token = AgentRuntimeRegistry.Prefix + Id;
        return string.IsNullOrEmpty(model) ? token : $"{token}:{model}";
    }
}

/// <summary>What chats can run on: Lumi's Copilot runtime, and the agents the user connected.</summary>
internal sealed class AgentRuntimeRegistry
{
    internal const string Prefix = "agent:";
    public AgentRuntime Default { get; }
    // What agents call their models, for whoever only has the model of a saved message.
    private static readonly ConcurrentDictionary<string, string> ModelNames = new(StringComparer.Ordinal);
    // Replaced rather than changed: a chat in the background can be looking.
    private volatile IReadOnlyDictionary<string, AgentRuntime> _agents = new Dictionary<string, AgentRuntime>();

    /// <summary>An agent was connected, replaced by another version of itself, or disconnected.</summary>
    public event Action? Changed;

    public AgentRuntimeRegistry(IAgentService? defaultService, UserSettings settings) : this(defaultService)
    {
        foreach (var connection in settings.Agents)
            Set(Create(connection));
    }

    public AgentRuntimeRegistry(IAgentService? defaultService, params AgentRuntime[] agents)
    {
        Default = new(null, "GitHub Copilot", defaultService);
        foreach (var agent in agents)
            Set(agent);
    }

    public IReadOnlyList<AgentRuntime> Available { get; private set; } = [];

    /// <summary>An agent as chats run on it. Without its program it still owns its chats, but they can't go on.</summary>
    public AgentRuntime Create(AgentConnection connection)
    {
        var host = Default.Service;
        // Elsewhere than on Windows the PATH is that of the user's login shell. Lumi's start mustn't wait for it, so there the agent looks it up.
        var command = OperatingSystem.IsWindows() || Path.IsPathFullyQualified(connection.Command) ? CommandLocator.Find(connection.Command) : connection.Command;
        return new(connection.Id, connection.Name, command is null ? null : connection.Id switch
        {
            AgentCatalog.Claude => ClaudeCode.Create(command, host),
            AgentCatalog.Gemini => AntigravityCli.Create(command, host),
            AgentCatalog.Grok => GrokBuild.Create(command, host),
            _ => new AcpAgentService(command, [.. connection.Arguments])
            {
                // Most agents call the mode in which they ask by this name.
                Name = connection.Name, ConnectorHost = host, Environment = connection.Environment, AskMode = "default"
            }
        });
    }

    public void Connect(AgentRuntime agent)
    {
        Set(agent);
        Changed?.Invoke();
    }

    public void Disconnect(string id)
    {
        Set(Find(id) with { Service = null });
        Changed?.Invoke();
    }

    private void Set(AgentRuntime agent)
    {
        if (string.IsNullOrWhiteSpace(agent.Id) || agent.Id.Contains(':'))
            throw new ArgumentException("A runtime id must be nonempty and cannot contain ':'.", nameof(agent));
        _agents = new Dictionary<string, AgentRuntime>(_agents) { [agent.Id] = agent };
        Available = [.. _agents.Values.Where(static agent => agent.Service is not null)];
        Remember(agent, agent.Models.Select(static model => KeyValuePair.Create(model.Id, model.Name)));
    }

    /// <summary>Takes note of what an agent calls its models, once it has told them.</summary>
    public static void Remember(AgentRuntime agent, IEnumerable<KeyValuePair<string, string>> models)
    {
        foreach (var (id, name) in models)
            ModelNames[agent.Selection(id)] = name;
    }

    /// <summary>Reads what models an agent has, and what each can do. False when that is nothing new.</summary>
    public static async Task<bool> RefreshModelsAsync(AgentRuntime agent)
    {
        if (agent.Service is not { } service)
            return false;
        try
        {
            if (service.CachedModelCatalog is null ? (await service.GetModelsAsync()).Count == 0 : !await service.RefreshModelCatalogAsync())
                return false;
        }
        catch (Exception ex)
        {
            // It may need a sign-in, which the first message to it asks for.
            Trace.TraceWarning("[ACP] {0}'s models aren't available: {1}", agent.Name, ex.Message);
            return false;
        }
        Remember(agent, agent.Models.Select(static model => KeyValuePair.Create(model.Id, model.Name)));
        return true;
    }

    /// <summary>What an agent calls its model, when that is known. The one it picks itself says no more than which agent it was.</summary>
    public static string? NameOf(string selection) => ModelId(selection) == "default" ? AgentCatalog.NameOf(RuntimeId(selection)!) : ModelNames.GetValueOrDefault(selection);

    public AgentRuntime ForId(string id) => Find(id);
    public AgentRuntime ForChat(Chat? chat) => Find(chat?.AgentRuntimeId);
    public AgentRuntime ForModel(string? selection) => Find(RuntimeId(selection));

    public ModelInfo? ModelInfoFor(string selection)
    {
        var id = ModelId(selection);
        return ForModel(selection).Models.FirstOrDefault(item => item.Id == id);
    }

    /// <summary>Whether a new chat can start on an agent's model. A saved pick stands until the agent lists its models.</summary>
    public bool Offers(string selection) => ForModel(selection) is { Id: not null, Service: not null } owner
        && (owner.Models.Count == 0 || ModelId(selection) is null || owner.DraftSelections().Contains(selection));

    public bool OffersHelper(string selection) => ForModel(selection).Capabilities.HasIsolatedHelpers && Offers(selection);

    private AgentRuntime Find(string? id) => id is null ? Default
        : _agents.TryGetValue(id, out var agent) ? agent : new AgentRuntime(id, AgentCatalog.NameOf(id), null);

    /// <summary>
    /// Whether the next message can go to any agent. A chat stays with the one its first message went to. My Lumi is one chat
    /// for good, so it goes along with its model.
    /// </summary>
    public static bool CanChoose(Chat? chat) => chat is null or { IsCompanion: true } or
        { AgentRuntimeId: null, AgentSessionId: null, CopilotSessionId: null, MessageCount: 0, Messages.Count: 0 };

    /// <summary>My Lumi's next message goes to a different agent than the one it last talked on.</summary>
    public static bool Moves(Chat chat, string? model = null) =>
        chat.IsCompanion && chat.AgentRuntimeId != RuntimeId(model ?? chat.LastModelUsed);

    public static bool CanSelect(Chat? chat, string? selection) =>
        CanChoose(chat) || chat?.AgentRuntimeId == RuntimeId(selection);

    public static bool IsAgentModel(string? selection) => selection?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    public static string? RuntimeId(string? selection)
    {
        if (selection is null || !IsAgentModel(selection))
            return null;
        var separator = selection.IndexOf(':', Prefix.Length);
        return separator < 0 ? selection[Prefix.Length..] : selection[Prefix.Length..separator];
    }

    public static string? ModelId(string? selection)
    {
        if (selection is null || !IsAgentModel(selection))
            return selection;
        var separator = selection.IndexOf(':', Prefix.Length);
        return separator < 0 ? null : selection[(separator + 1)..];
    }
}
