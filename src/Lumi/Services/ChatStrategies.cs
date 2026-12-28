using System.Runtime.CompilerServices;
using Lumi.Features;
using Lumi.Models;
using Lumi.ViewModels;
using StrataTheme.Controls;
using AIFunction = Microsoft.Extensions.AI.AIFunction;

namespace Lumi.Services;

/// <summary>
/// A built-in strategy is selected like a run option, but configures the chat, not the agent runtime.
/// Its activation bit is a stable draft/queue value, consumed before the first turn starts.
/// </summary>
internal sealed record ChatStrategyDefinition(
    string Id,
    ChatRunOptions Activation,
    Func<bool, StrataComposerDraftOption> ComposerOption,
    Func<DataStore, Chat, ChatUsage?> Usage,
    Func<AgentCapabilities, string?> RuntimeBlock,
    Func<DataStore, ChatSessionStore, IChatStrategy> Create)
{
    public string Command { get; } = "/" + Id.ToLowerInvariant();
    public IReadOnlyList<ChatToolInfo> Tools { get; init; } = [];
    public IReadOnlyList<ChatActivityKind> Activities { get; init; } = [];
}

/// <summary>Cheap to resolve without loading a chat, its session or its workspace.</summary>
internal sealed record ChatUsage(bool Personal = true, bool ReferenceParent = true, bool VisibleHistoryOnly = false);

internal sealed record ChatToolInfo(string Name, string Glyph, string Icon, Func<string> Label,
    Func<string?, string?>? Detail = null, bool SkipsApproval = false);

/// <summary>One instance per session store, shared by all windows and unattended chat owners.</summary>
internal interface IChatStrategy : IDisposable
{
    string? StartError(Chat? chat);
    void Start(Chat chat, string prompt);
    void Leave(Chat chat);
    ChatConfiguration Configure(Chat chat);
}

/// <summary>Contributions to the normal session and turn builders. None of these owns a runtime session.</summary>
internal sealed class ChatConfiguration
{
    /// <summary>A scoped replacement for the standard cross-chat instructions and tools.</summary>
    public Skill? Orchestration { get; init; }
    public Func<IEnumerable<AIFunction>>? Tools { get; init; }
    public Func<string>? TurnContext { get; init; }
    /// <summary>Called on the runtime thread after a root tool, never on a child agent's behalf.</summary>
    public Func<string?>? NextToolContext { get; init; }
    public Func<ChatMessage, string, string>? FormatPrompt { get; init; }
    public Func<Guid, ChatDelivery>? Incoming { get; init; }
    public ChatExecutionHold? ExecutionHold { get; init; }
    public IChatPauseTarget? PauseTarget { get; init; }
    public Func<ChatWorkspacePage?>? Workspace { get; init; }
}

/// <summary>How to deliver a message from another chat. The default is an ordinary conversation turn.</summary>
internal readonly record struct ChatDelivery(bool ReplyToSender = false, bool DeferWhileHeld = false);

/// <summary>Borrow another chat's pause without copying its state. Only that owner can release the hold.</summary>
internal sealed record ChatExecutionHold(Chat Owner, Func<string> Describe)
{
    public string? Reason => Owner.IsPaused ? Describe() : null;
}

internal sealed class ChatStrategies : IDisposable
{
    private static readonly Dictionary<ChatRunOptions, ChatStrategyDefinition> Activations = BuiltInStrategies.All
        .ToDictionary(static definition => definition.Activation);
    private static readonly Dictionary<string, ChatToolInfo> Tools = BuiltInStrategies.All
        .SelectMany(static definition => definition.Tools).ToDictionary(static tool => tool.Name, StringComparer.Ordinal);
    private static readonly Dictionary<string, ChatActivityKind> Activities = BuiltInStrategies.All
        .SelectMany(static definition => definition.Activities).ToDictionary(static activity => activity.Id, StringComparer.Ordinal);

    private readonly DataStore _store;
    private readonly ChatSessionStore _sessions;
    private readonly Dictionary<ChatStrategyDefinition, IChatStrategy> _strategies = [];
    private readonly ConditionalWeakTable<Chat, ChatConfiguration> _configurations = new();

    static ChatStrategies()
    {
        var names = new HashSet<string>(Enum.GetNames<ChatRunOptions>(), StringComparer.OrdinalIgnoreCase);
        foreach (var definition in BuiltInStrategies.All)
        {
            if (!int.IsPow2((int)definition.Activation) || Enum.IsDefined(definition.Activation) || !names.Add(definition.Id))
                throw new InvalidOperationException($"Invalid strategy activation for {definition.Id}.");
        }
    }

    public ChatStrategies(DataStore store, ChatSessionStore sessions)
    {
        _store = store;
        _sessions = sessions;
        foreach (var definition in BuiltInStrategies.All)
            _strategies.Add(definition, definition.Create(store, sessions));
    }

    public static ChatToolInfo? Tool(string name) => Tools.GetValueOrDefault(name);
    public static ChatActivityKind? Activity(string id) => Activities.GetValueOrDefault(id);
    public static IReadOnlyList<ChatStrategyDefinition> Definitions => BuiltInStrategies.All;

    public static ChatStrategyDefinition? FromOption(ChatRunOptions option) =>
        option == ChatRunOptions.None ? null : Activations.GetValueOrDefault(option);

    private static (ChatStrategyDefinition? Definition, ChatUsage? Usage) Match(DataStore store, Chat? chat)
    {
        if (chat is not null)
            foreach (var definition in BuiltInStrategies.All)
                if (definition.Usage(store, chat) is { } usage)
                    return (definition, usage);
        return default;
    }

    public static ChatUsage? Usage(DataStore store, Chat chat) => Match(store, chat).Usage;
    public static bool IsPersonal(DataStore store, Chat chat) => Usage(store, chat)?.Personal != false;

    public IChatStrategy this[ChatStrategyDefinition definition] => _strategies[definition];

    public ChatStrategyDefinition? For(Chat? chat) => Match(_store, chat).Definition;

    public ChatConfiguration? Configuration(Chat? chat)
    {
        if (chat is null || For(chat) is not { } definition)
            return null;
        return _configurations.TryGetValue(chat, out var current) ? current : _configurations.GetValue(chat, this[definition].Configure);
    }

    public void Activate(ChatStrategyDefinition definition, Chat chat, string prompt)
    {
        this[definition].Start(chat, prompt);
        Refresh(chat);
    }

    // Enrollment can also be withdrawn while a first turn is starting. Invalidate even
    // when the strategy has already removed its membership record.
    public void Refresh(Chat chat)
    {
        _configurations.Remove(chat);
        _sessions.ApplyToSurfaces(surface => surface.OnChatConfigurationChanged(chat));
    }

    public void Leave(Chat chat)
    {
        if (For(chat) is { } definition)
            this[definition].Leave(chat);
    }

    public void Dispose()
    {
        foreach (var strategy in _strategies.Values)
            strategy.Dispose();
    }
}
