using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Services;

namespace Lumi.ViewModels;

// The default chat agent and the preferred account model are independent.
public partial class SettingsViewModel
{
    private readonly AgentRuntimeRegistry _agentRuntimes;

    /// <summary>The models a new chat can start on, and My Lumi can talk on: the accounts' and the agents'.</summary>
    public ObservableCollection<ModelOption> DefaultModelOptions { get; } = [];
    internal IEnumerable<string> AvailableDefaultModels =>
        AvailableModels.Concat(_agentRuntimes.Available.SelectMany(static agent => agent.DraftSelections()));
    public string[]? DefaultQualityLevels => StartsOnAgent ? null : QualityLevels;
    public string[]? DefaultContextWindowTiers => StartsOnAgent ? null : ContextWindowTiers;
    private bool StartsOnAgent => _dataStore.Data.Settings.DefaultAgentModel is not null;

    /// <summary>What new chats start on was changed from or to an agent.</summary>
    internal event Action? DefaultAgentChanged;

    /// <summary>The model new chats start on.</summary>
    public string DefaultModel
    {
        get => _dataStore.Data.Settings.NewChatModel;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            var isAgent = AgentRuntimeRegistry.IsAgentModel(value);
            if (!isAgent)
                PreferredModel = value;
            SetDefaultAgent(isAgent ? value : null);
        }
    }

    internal void SetDefaultAgent(string? model)
    {
        if (_dataStore.Data.Settings.DefaultAgentModel == model)
            return;
        _dataStore.Data.Settings.DefaultAgentModel = model;
        Save();
        NotifyDefaultModelChanged();
        DefaultAgentChanged?.Invoke();
    }

    internal void NotifyDefaultModelChanged()
    {
        RebuildDefaultModelOptions();
        SyncAiFeatureModelChoices();
        OnPropertyChanged(nameof(BackgroundModelStatus));
        OnPropertyChanged(nameof(DefaultModel));
        OnPropertyChanged(nameof(DefaultQualityLevels));
        OnPropertyChanged(nameof(DefaultContextWindowTiers));
        NotifyModified();
    }

    /// <summary>Reads the accounts' and the agents' models again, as the default is about to be chosen.</summary>
    [RelayCommand]
    private Task RefreshDefaultModelsAsync() => RefreshModelsAsync(_agentRuntimes.Available);

    [RelayCommand]
    private Task RefreshAiFeatureModelsAsync() => RefreshModelsAsync(HelperAgents);

    private Task RefreshModelsAsync(IEnumerable<AgentRuntime> agents)
    {
        return Task.WhenAll([RefreshModelCatalogAsync(), .. agents.Select(ReadAsync)]);

        async Task ReadAsync(AgentRuntime agent)
        {
            if (await AgentRuntimeRegistry.RefreshModelsAsync(agent))
            {
                RebuildDefaultModelOptions();
                SyncAiFeatureModelChoices();
                OnPropertyChanged(nameof(BackgroundModelStatus));
            }
        }
    }

    private void RebuildDefaultModelOptions()
    {
        // What is picked stays listed while its agent has yet to name its models.
        var settings = _dataStore.Data.Settings;
        var saved = new[] { settings.DefaultAgentModel, settings.MyLumi.Model }.OfType<string>().Where(AgentRuntimeRegistry.IsAgentModel);
        ModelOptionCatalog.SyncOptions(DefaultModelOptions, [.. AvailableDefaultModels.Union(saved)], settings, _modelOptionMetadata);
        foreach (var option in DefaultModelOptions.Where(static option => AgentRuntimeRegistry.IsAgentModel(option.Id)))
            ModelOptionCatalog.NameAgentModel(option, _agentRuntimes);
    }
}
