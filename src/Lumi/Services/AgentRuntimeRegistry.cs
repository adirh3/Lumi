using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.Acp;
using Microsoft.Copilot;

namespace Lumi.Services;

// A null runtime id is the original Copilot runtime, including all BYOK accounts.
// A registered but unavailable runtime still owns its saved chats.
internal sealed record AgentRuntime(string? Id, string Name, IAgentService? Service)
{
    public string GroupName { get; init; } = Name;
    public string? SetupMessageKey { get; init; }
    public AgentCapabilities Capabilities => Service?.Capabilities ?? AgentCapabilities.Unavailable;
    public string UnavailableMessage => Loc.Get(SetupMessageKey ?? "Remote_ModelUnavailable");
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

internal sealed class AgentRuntimeRegistry
{
    internal const string Prefix = "agent:";
    public AgentRuntime Default { get; }
    private readonly Dictionary<string, AgentRuntime> _agents = new(StringComparer.Ordinal);

    public static AgentRuntimeRegistry CreateDefault(IAgentService? defaultService) => new(defaultService, AntigravityCli.Create(defaultService));

    public AgentRuntimeRegistry(IAgentService? defaultService, params AgentRuntime[] agents)
    {
        Default = new(null, "GitHub Copilot", defaultService);
        foreach (var agent in agents)
        {
            if (string.IsNullOrWhiteSpace(agent.Id) || agent.Id.Contains(':'))
                throw new ArgumentException("A runtime id must be nonempty and cannot contain ':'.", nameof(agents));
            _agents.Add(agent.Id, agent);
        }
        Available = agents.Where(agent => agent.Service is not null).ToArray();
    }

    public IReadOnlyList<AgentRuntime> Available { get; }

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

    private AgentRuntime Find(string? id) => id is null ? Default
        : _agents.TryGetValue(id, out var agent) ? agent : new AgentRuntime(id, id, null);

    public static bool CanChoose(Chat? chat) => chat is null or
        { IsCompanion: false, AgentRuntimeId: null, AgentSessionId: null, CopilotSessionId: null, MessageCount: 0, Messages.Count: 0 };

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
