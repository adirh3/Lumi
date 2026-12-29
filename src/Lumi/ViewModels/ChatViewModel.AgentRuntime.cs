using System.Diagnostics;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Microsoft.Copilot;
using Chat = Lumi.Models.Chat;
using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    private readonly AgentRuntimeRegistry _agentRuntimes;

    internal AgentRuntime RuntimeFor(Chat chat) => _agentRuntimes.ForChat(chat);
    private readonly List<IDisposable> _runtimeObservers = [];
    private readonly Dictionary<string, AgentEfforts> _agentEfforts = new(StringComparer.Ordinal);
    private bool _pickedDraftAgent;
    private string? _draftAgentEffort;

    private AgentCapabilities CapabilitiesFor(Chat? chat, string? selection = null)
    {
        if (chat is not null && CachedSession(chat.Id) is { } session)
            return session.Capabilities;
        return (AgentRuntimeRegistry.CanChoose(chat) ? _agentRuntimes.ForModel(selection ?? chat?.LastModelUsed) : _agentRuntimes.ForChat(chat)).Capabilities;
    }

    internal AgentCapabilities SelectedCapabilities => CapabilitiesFor(CurrentChat, SelectedModel);

    /// <summary>Why the chosen agent can't take the message, shown over the composer.</summary>
    public string? AgentNotice => !AgentRuntimeRegistry.IsAgentModel(SelectedModel) ? null
        : RuntimeBlockReason(CurrentChat, SelectedModel, RequestedDraftOptions);

    private bool HasAgentChoices(Chat? chat) => _agentRuntimes.Available.Count > 0
        || chat?.AgentRuntimeId is not null || AgentRuntimeRegistry.IsAgentModel(chat?.LastModelUsed);

    /// <summary>What a new chat can run on: the accounts' models and every installed agent's.</summary>
    internal IReadOnlyList<string> NewChatModels =>
        [.. AvailableModels, .. _agentRuntimes.Available.SelectMany(agent => agent.DraftSelections())];

    internal bool OffersAgentModel(string model) => _agentRuntimes.Offers(model);

    private IEnumerable<string> ComposerModels()
    {
        if (CurrentChat is { AgentRuntimeId: not null } chat)
        {
            var owner = _agentRuntimes.ForChat(chat);
            if (_runtimeStates.GetValueOrDefault(chat.Id)?.AgentModels is { Count: > 0 } models
                && (CachedSession(chat.Id) is not null || owner.Models.Count == 0))
                return models.Keys.Select(owner.Selection);
            // Keep a retired model visible, but let the user choose a replacement before resuming.
            var saved = chat.LastModelUsed ?? owner.Selection();
            return owner.Models.Count == 0 ? [saved] : owner.DraftSelections().Append(saved);
        }
        if (!AgentRuntimeRegistry.CanChoose(CurrentChat))
            return AvailableModels;

        var choices = NewChatModels;
        // A pick can be ahead of the agent's list: one made before it was read, or the one a sub-chat has from its parent.
        // Keep its row, so the picker never has to display the internal routing token.
        var picked = CurrentChat is { } empty ? empty.LastModelUsed : SelectedModel;
        return picked is not null && AgentRuntimeRegistry.IsAgentModel(picked) ? choices.Append(picked) : choices;
    }

    /// <summary>
    /// An agent was connected, updated or disconnected. A chat it works in finishes first, and goes on with what is there now.
    /// </summary>
    private void OnAgentsChanged()
    {
        foreach (var chatId in _sessionCache.Keys.ToArray())
            if (_runtimeStates.GetValueOrDefault(chatId)?.Chat is { } chat && CachedSession(chatId) is { } session
                && !ReferenceEquals(session.Service, _agentRuntimes.ForChat(chat).Service))
                InvalidateSessionConfiguration(chat);
        if (CurrentChat is null && AgentRuntimeRegistry.IsAgentModel(SelectedModel) && _agentRuntimes.ForModel(SelectedModel).Service is null)
            RestoreDefaultModelSelection();
        RebuildModelOptions();
        OnPropertyChanged(nameof(AgentNotice));
        ModelCatalogVersion++;
        OnPropertyChanged(nameof(ModelCatalogVersion));
    }

    /// <summary>A new chat nobody said anything in starts on the new default.</summary>
    internal void OnDefaultModelChanged()
    {
        if (CurrentChat is null && DraftAgentPick is null)
            RestoreDefaultModelSelection();
    }

    /// <summary>
    /// Copilot's runtime finds the skills, agents and connectors in folders for every agent, signed in or not. A chat that
    /// doesn't run on it can open before it is up.
    /// </summary>
    private async Task StartFolderDiscoveryAsync(CancellationToken ct)
    {
        if (_copilotService is not { IsConnected: false } copilot)
            return;
        try
        {
            await copilot.ConnectAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The chat goes on with what Lumi finds by itself.
            Trace.TraceWarning("[Chat] Folder discovery isn't available: {0}", ex.Message);
        }
    }

    /// <summary>
    /// Reads the agents' models, and what each can do, again when someone is about to choose from them: in the composer, in
    /// a starter's card or on a phone.
    /// </summary>
    internal Task RefreshAgentModelsAsync() => Task.WhenAll(_agentRuntimes.Available.Select(RefreshAgentModelsAsync));

    private async Task RefreshAgentModelsAsync(AgentRuntime owner)
    {
        if (!await AgentRuntimeRegistry.RefreshModelsAsync(owner) || _isDisposed)
            return;
        RebuildModelOptions();
        if (AgentRuntimeRegistry.RuntimeId(SelectedModel) == owner.Id)
            UpdateQualityLevels(SelectedModel);
        ModelCatalogVersion++;
        OnPropertyChanged(nameof(ModelCatalogVersion));
    }

    // A session tells the efforts of a model that the agent's list doesn't have.
    private AgentEfforts? EffortsFor(string? model) =>
        model is null || !AgentRuntimeRegistry.IsAgentModel(model) ? null
        : _agentRuntimes.ModelInfoFor(model) is { SupportedReasoningEfforts: { Count: > 0 } levels } info
            ? new AgentEfforts(info.DefaultReasoningEffort, [.. levels])
            : _agentEfforts.GetValueOrDefault(model);

    // An empty sub-chat can inherit a selection before its first send binds the runtime.
    private string? StoredAgentEffort => CurrentChat is { } chat && AgentRuntimeRegistry.IsAgentModel(chat.LastModelUsed)
        ? chat.LastReasoningEffortUsed : _draftAgentEffort;

    /// <summary>Only a draft-specific pick is parked. An inherited default follows Settings.</summary>
    internal (string Model, string? Effort)? DraftAgentPick => CurrentChat is null && AgentRuntimeRegistry.IsAgentModel(SelectedModel)
        && (_pickedDraftAgent || _draftAgentEffort is not null)
        ? (SelectedModel!, SelectedAgentEffort) : null;

    private string? SelectedAgentEffort =>
        EffortsFor(SelectedModel) is { } efforts
            ? efforts.Available.FirstOrDefault(value => ModelSelectionHelper.EffortToDisplay(value) == SelectedQuality)
            : StoredAgentEffort;

    private void UpdateAgentOptions(ChatRuntimeState runtime, IAgentSession session)
    {
        if (runtime.Chat is not { } chat || !ReferenceEquals(CachedSession(chat.Id), session)
            || session.ModelOptions is not { } options)
            return;

        // Evicting an idle CLI must not evict the choices the user can make before resuming.
        runtime.AgentModels = options.Models;
        AgentRuntimeRegistry.Remember(_agentRuntimes.ForChat(chat), options.Models ?? new Dictionary<string, string>());
        _agentEfforts[_agentRuntimes.ForChat(chat).Selection(options.CurrentModel)] = options.Efforts;
        if (CurrentChat == chat)
        {
            RebuildModelOptions();
            UpdateQualityLevels(SelectedModel);
        }
    }

    /// <summary>
    /// Whether an agent can run a chat that another program starts. Its own tools are allowed there only in a project the user
    /// shared, and ask first, reading included. Without one the chat has only the tools it brought, and only Copilot's can be taken away.
    /// </summary>
    internal static bool CanServePrograms(AgentCapabilities agent, Guid? projectId) =>
        projectId is null ? agent.AcceptsAccountModels : agent.AsksBeforeReading;

    private string? RuntimeBlockReason(Chat? chat, string? model, ChatRunOptions runOptions)
    {
        if (!AgentRuntimeRegistry.CanSelect(chat, model))
            return Loc.Get("AgentRuntime_Locked");
        var owner = _agentRuntimes.ForModel(model);
        if (owner.Service is null)
            return owner.UnavailableMessage;
        var capabilities = CapabilitiesFor(chat, model);
        if (!CanSandbox(chat, capabilities))
            return Loc.Get("AgentRuntime_Sandbox", owner.Name);
        var strategy = ChatStrategies.FromOption(runOptions) ?? Strategies?.For(chat);
        if (strategy?.RuntimeBlock(capabilities) is { } reason)
            return reason;
        if (!capabilities.HasRunOptions && runOptions != ChatRunOptions.None || chat is { LocalApiKeyId: not null } && !CanServePrograms(capabilities, chat.ProjectId))
            return Loc.Get("AgentRuntime_Incompatible");
        return null;
    }

    private LumiAgent? AgentFor(Chat? chat) => chat is null ? ActiveAgent
        : chat.AgentId is { } id ? _dataStore.Data.Agents.FirstOrDefault(agent => agent.Id == id) : null;

    internal IAgentSession? CachedSession(Guid chatId) => _sessionCache.GetValueOrDefault(chatId);

    private IAgentSession SessionForTurn(Chat chat) =>
        CachedSession(chat.Id) ?? throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);

    private async Task ApplyAgentModelAsync(Chat chat, ChatRuntimeState runtime, IAgentSession session,
        ChatMessage? userMessage, CancellationToken ct)
    {
        // Only a message sent with a pick of its own overrides the chat's.
        var (model, effort) = userMessage?.Model is { } picked
            ? (picked, userMessage.ReasoningEffort) : (chat.LastModelUsed, chat.LastReasoningEffortUsed);
        try
        {
            var modelId = AgentRuntimeRegistry.ModelId(model);
            var requested = ResolveReasoningEffortForModel(effort, model);
            if (requested is not null && EffortsFor(model) is null && session.ModelOptions is { } currentOptions)
            {
                // Only the previous model's preference is known. Discover the new model's
                // choices before carrying it over; otherwise keep the model's own default.
                if (modelId is not null && currentOptions.CurrentModel != modelId)
                    await session.SetModelAsync(modelId, new SetModelOptions(), ct);
                if (session.ModelOptions?.Efforts.Available.Contains(requested) != true)
                    requested = null;
            }
            await session.SetModelAsync(modelId, new SetModelOptions { ReasoningEffort = requested }, ct);
        }
        finally
        {
            // Even a rejected effort can follow a successful model change.
            UpdateAgentOptions(runtime, session);
        }
        var options = session.ModelOptions;
        var selection = options?.CurrentModel is { Length: > 0 } current && options.Models?.ContainsKey(current) == true
            ? _agentRuntimes.ForChat(chat).Selection(current) : model;
        var actualEffort = options?.Efforts.Current;
        runtime.ActiveModelId = selection;
        if (chat.LastModelUsed == model)
        {
            chat.LastModelUsed = selection;
            if (chat.LastReasoningEffortUsed == effort)
                chat.LastReasoningEffortUsed = actualEffort;
            if (CurrentChat?.Id == chat.Id)
                ApplyModelSelection(selection, chat.LastReasoningEffortUsed);
        }
        if (userMessage is not null && (userMessage.Model != selection || userMessage.ReasoningEffort != actualEffort))
        {
            userMessage.Model = selection;
            userMessage.ReasoningEffort = actualEffort;
            QueueSaveChat(chat, saveIndex: true);
        }
    }
}
