using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Features;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>What a context picker chooses for the chat: who Lumi is, where the chat lives, what it may use, and the strategy for the next message.</summary>
public enum ContextPickerKind
{
    Agent,
    Project,
    Skills,
    Connectors,
    Strategy
}

/// <summary>One row of a context picker: an agent, project, skill, connector, or strategy the PC offers.</summary>
public sealed partial class ContextOption : ObservableObject
{
    internal ContextOption(
        ContextPickerKind kind,
        string name,
        string label,
        string? value,
        string? glyph,
        string? description,
        bool isNone = false,
        bool isEnabled = true)
    {
        Kind = kind;
        Name = name;
        Label = label;
        Value = string.IsNullOrWhiteSpace(value) ? null : value;
        Glyph = glyph ?? "";
        Description = description;
        IsNone = isNone;
        IsEnabled = isEnabled;
    }

    public ContextPickerKind Kind { get; }

    /// <summary>The name the desktop knows it by; empty for the row that clears an agent or project.</summary>
    public string Name { get; }

    public string Label { get; }

    public string? Value { get; }

    public string Glyph { get; }

    public string? Description { get; }

    /// <summary>The "No agent" / "No project" row.</summary>
    public bool IsNone { get; }

    public bool IsEnabled { get; }

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    /// <summary>Agents and skills wear their own emoji, as in Customize; the rest their kind's icon.</summary>
    public bool UsesGlyph => !IsNone && Kind is ContextPickerKind.Agent or ContextPickerKind.Skills;

    public bool IsProject => !IsNone && Kind == ContextPickerKind.Project;

    public bool IsConnector => Kind == ContextPickerKind.Connectors;

    public bool IsStrategy => Kind == ContextPickerKind.Strategy;

    public bool IsAutopilot => IsStrategy && string.Equals(Name, RemoteProtocol.RunOptions.Autopilot, StringComparison.Ordinal);

    public bool IsParallel => IsStrategy && string.Equals(Name, RemoteProtocol.RunOptions.Parallel, StringComparison.Ordinal);

    public bool IsResearch => IsStrategy && string.Equals(Name, RemoteProtocol.RunOptions.Research, StringComparison.Ordinal);

    public bool IsChatStrategy => IsStrategy && Name == MobileStrategies.Id;

    /// <summary>
    /// The chosen agent or project wears the sheet's selection band, as a single choice does; skills,
    /// connectors, and strategies show only their check so the list stays calm.
    /// </summary>
    public bool IsHighlighted => IsSelected && Kind is ContextPickerKind.Agent or ContextPickerKind.Project;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHighlighted))]
    private bool _isSelected;
}

/// <summary>
/// What the next message carries: the chat's project, agent and skills, shown as chips as the desktop's
/// composer shows them, and its connectors, kept behind + as the desktop keeps them behind its Connectors
/// button. The + reaches all four through sheets instead of the desktop's anchored menus. Every change
/// goes through the same selection properties and chip collections the composer's own triggers use, so
/// the PC hears about it the same way.
/// </summary>
public sealed partial class MobileChatViewModel
{
    /// <summary>
    /// The composer's +: files and photos and, where the phone has a camera, a photo taken now; then the
    /// agent, project, skills and connectors (My Lumi's chat has none of those to choose).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isAddSheetOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isContextPickerOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContextPickerTitle))]
    [NotifyPropertyChangedFor(nameof(ContextPickerDescription))]
    [NotifyPropertyChangedFor(nameof(ContextPickerEmptyText))]
    private ContextPickerKind _contextPickerKind;

    /// <summary>Whether the project can change now; read when a sheet opens, as the rule depends on the chat's history.</summary>
    [ObservableProperty] private bool _canPickProject = true;

    public ObservableCollection<ContextOption> ContextOptions { get; } = [];

    /// <summary>Per-message execution strategies staged on the composer draft.</summary>
    public ObservableCollection<RunOptionBadge> RunOptions { get; } = [];

    public bool SupportsRunOptions => _sink.SupportsRunOptions && AgentOf(Model) is null;

    public bool HasRunOptions => RunOptions.Count > 0;

    /// <summary>Messages with a Strategy cannot steer mid-turn; the composer switches to Stop &amp; Send.</summary>
    public bool CanSteerWhileBusy => !HasRunOptions;

    public bool CanUseResearch => !_useByokOnly && !IsModelByok(Model);

    private bool _offersChatStrategy;
    private bool CanStartStrategy => SupportsRunOptions && !IsComposerEditing && !IsCompanion
        && _sink is IRemoteChatDetailsSink { SupportsWorkspace: true } && (!HasChat || _offersChatStrategy);

    private void SetAvailableStrategies(List<string>? ids)
    {
        var offered = ids?.Contains(MobileStrategies.Id) == true;
        if (_offersChatStrategy == offered)
            return;
        _offersChatStrategy = offered;
        OnPropertyChanged(nameof(ComposerRunOptions));
        if (IsContextPickerOpen && ContextPickerKind == ContextPickerKind.Strategy)
            RefreshContextOptions();
    }

    public IReadOnlyList<StrataComposerDraftOption> ComposerRunOptions
    {
        get
        {
            if (!SupportsRunOptions)
                return [];

            var canUseResearch = CanUseResearch;
            var researchSelected = RunOptions.Any(static badge => badge.IsResearch);
            List<StrataComposerDraftOption> options =
            [
                new(RemoteProtocol.RunOptions.Autopilot, Strings.Get("Autopilot"), Strings.Get("AutopilotDetail"),
                    static () => StrataIcons.Bolt, RunOptions.Any(static badge => badge.IsAutopilot)),
                new(RemoteProtocol.RunOptions.Parallel, Strings.Get("Parallel"), Strings.Get("ParallelDetail"),
                    static () => StrataIcons.Branch, RunOptions.Any(static badge => badge.IsParallel)),
                new(RemoteProtocol.RunOptions.Research, Strings.Get("Research"),
                    Strings.Get(canUseResearch ? "ResearchDetail" : "ResearchRequiresCopilot"),
                    static () => StrataIcons.Search, researchSelected, IsEnabled: canUseResearch || researchSelected),
            ];
            var selected = RunOptions.Any(static badge => badge.IsChatStrategy);
            if (CanStartStrategy || selected)
                options.Add(MobileStrategies.Option(selected));
            return options;
        }
    }

    public bool HasAgent => !string.IsNullOrWhiteSpace(AgentName);

    public bool HasProject => !string.IsNullOrWhiteSpace(ProjectName);

    /// <summary>
    /// Whether the composer shows chips: strategy, project, agent and skills, as the desktop's composer does.
    /// Connectors are tools the chat may use rather than what a message carries; the desktop keeps them
    /// behind its Connectors button, and the phone behind +.
    /// </summary>
    public bool HasComposerContext => HasRunOptions || HasAgent || HasProject || SkillChips.Count > 0;

    public string StrategySummary => RunOptions.Count == 0
        ? Strings.Get("None")
        : string.Join(", ", RunOptions.Select(static option => option.Label));

    public string AgentSummary => HasAgent ? AgentName! : Strings.Get("None");

    public string ProjectSummary => HasProject ? ProjectName! : Strings.Get("None");

    public string SkillsSummary => Summarize(SkillChips, "SkillsCount");

    public string ConnectorsSummary => Summarize(McpChips, "ConnectorsCount");

    public string ContextPickerTitle => ContextPickerKind switch
    {
        ContextPickerKind.Agent => Strings.Get("Agent"),
        ContextPickerKind.Project => Strings.Get("Project"),
        ContextPickerKind.Skills => Strings.Get("Skills"),
        ContextPickerKind.Strategy => Strings.Get("Strategy"),
        _ => Strings.Get("Connectors")
    };

    public string ContextPickerDescription => ContextPickerKind switch
    {
        ContextPickerKind.Agent => Strings.Get("AgentPickerDescription"),
        ContextPickerKind.Project => Strings.Get("ProjectPickerDescription"),
        ContextPickerKind.Skills => Strings.Get("SkillsPickerDescription"),
        ContextPickerKind.Strategy => Strings.Get("StrategyPickerDescription"),
        _ => Strings.Get("ConnectorsPickerDescription")
    };

    public bool IsContextPickerEmpty => ContextOptions.All(static option => option.IsNone);

    public string ContextPickerEmptyText => ContextPickerKind switch
    {
        ContextPickerKind.Agent => Strings.Get("NoAgentsOnPc"),
        ContextPickerKind.Project => Strings.Get("NoProjectsOnPc"),
        ContextPickerKind.Skills => Strings.Get("NoSkillsOnPc"),
        ContextPickerKind.Strategy => "",
        _ => Strings.Get("NoConnectorsEnabled")
    };

    private void InitializeComposerContext()
    {
        RunOptions.CollectionChanged += OnRunOptionsChanged;
        SkillChips.CollectionChanged += OnContextChipsChanged;
        McpChips.CollectionChanged += OnContextChipsChanged;
        AvailableAgents.CollectionChanged += OnContextCatalogChanged;
        AvailableProjects.CollectionChanged += OnContextCatalogChanged;
        AvailableSkills.CollectionChanged += OnContextCatalogChanged;
        AvailableMcps.CollectionChanged += OnContextCatalogChanged;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(AgentName) or nameof(AgentValue):
                OnPropertyChanged(nameof(HasAgent));
                OnPropertyChanged(nameof(AgentSummary));
                OnPropertyChanged(nameof(HasComposerContext));
                SyncContextSelection();
                break;
            case nameof(ProjectName) or nameof(ProjectValue):
                OnPropertyChanged(nameof(HasProject));
                OnPropertyChanged(nameof(ProjectSummary));
                OnPropertyChanged(nameof(HasComposerContext));
                SyncContextSelection();
                break;
            case nameof(Model):
                OnPropertyChanged(nameof(SupportsRunOptions));
                OnPropertyChanged(nameof(CanUseResearch));
                break;
            case nameof(CanUseResearch) or nameof(SupportsRunOptions) or nameof(IsComposerEditing) or nameof(HasChat):
                OnPropertyChanged(nameof(ComposerRunOptions));
                if (IsContextPickerOpen && ContextPickerKind == ContextPickerKind.Strategy)
                    RefreshContextOptions();
                break;
        }
        NotifyComposer(e.PropertyName);
        NotifyWorkspace(e.PropertyName);
    }

    private void OnRunOptionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasRunOptions));
        OnPropertyChanged(nameof(CanSteerWhileBusy));
        OnPropertyChanged(nameof(HasComposerContext));
        OnPropertyChanged(nameof(StrategySummary));
        OnPropertyChanged(nameof(ComposerRunOptions));
        SyncContextSelection();
    }

    private void OnContextChipsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasComposerContext));
        OnPropertyChanged(ReferenceEquals(sender, SkillChips) ? nameof(SkillsSummary) : nameof(ConnectorsSummary));
        SyncContextSelection();
    }

    private void OnContextCatalogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsContextPickerOpen)
            RefreshContextOptions();
    }

    [RelayCommand]
    private void OpenAddSheet()
    {
        OnPropertyChanged(nameof(CanTakePhoto));
        // My Lumi's + only attaches: its chat has no project, agent or connectors to choose, so without a
        // camera to offer beside the files it opens the picker straight away.
        if (IsCompanion && !CanTakePhoto)
        {
            PickAttachment();
            return;
        }

        CanPickProject = CanChangeProjectSelection;
        OnPropertyChanged(nameof(SupportsRunOptions));
        IsAddSheetOpen = true;
    }

    [RelayCommand]
    private void AttachFromAddSheet()
    {
        IsAddSheetOpen = false;
        PickAttachment();
    }

    /// <summary>The + sheet's camera row: a photo taken now, attached as a picked file is.</summary>
    [RelayCommand]
    private void TakePhoto()
    {
        IsAddSheetOpen = false;
        if (CanTakePhoto)
            PhotoCaptureRequested?.Invoke();
    }

    /// <summary>Opens the picker for one kind, from the + sheet or from the chip that names it.</summary>
    [RelayCommand]
    private void OpenContextPicker(string? kind)
    {
        if (!Enum.TryParse<ContextPickerKind>(kind, ignoreCase: true, out var parsed))
            return;
        if (parsed == ContextPickerKind.Strategy && !SupportsRunOptions)
            return;

        CanPickProject = CanChangeProjectSelection;
        ContextPickerKind = parsed;
        RefreshContextOptions();
        IsAddSheetOpen = false;
        IsContextPickerOpen = true;
    }

    /// <summary>Removes one staged Strategy chip straight from the composer.</summary>
    [RelayCommand]
    private void RemoveRunOption(string? id)
    {
        var canonical = RemoteProtocol.RunOptions.Canonicalize(id);
        if (canonical is null)
            return;

        var remaining = GetSelectedRunOptionIds()
            .Where(existing => !string.Equals(existing, canonical, StringComparison.Ordinal))
            .ToList();
        ApplyUserRunOptions(remaining);
    }

    /// <summary>Only Autopilot and Parallel can be combined.</summary>
    [RelayCommand]
    private void ToggleRunOption(string? id)
    {
        var canonical = RemoteProtocol.RunOptions.Canonicalize(id);
        if (canonical is null || !SupportsRunOptions)
            return;

        var current = GetSelectedRunOptionIds();
        var isSelected = current.Contains(canonical, StringComparer.Ordinal);
        List<string> next;
        if (isSelected)
        {
            next = current.Where(existing => !string.Equals(existing, canonical, StringComparison.Ordinal)).ToList();
        }
        else if (canonical == RemoteProtocol.RunOptions.Research && !CanUseResearch
                 || canonical == MobileStrategies.Id && !CanStartStrategy)
            return;
        else if (Exclusive(canonical) || current.Any(Exclusive))
        {
            next = [canonical];
        }
        else
        {
            next = [.. current, canonical];
        }

        ApplyUserRunOptions(next);

        static bool Exclusive(string id) => id is RemoteProtocol.RunOptions.Research or MobileStrategies.Id;
    }

    // The slash picker normally turns a command into a chip. Also handle a pasted command, without
    // ever sending an unsupported strategy as an ordinary message.
    private bool TryTakeStrategyCommand()
    {
        var draft = PromptText.TrimStart();
        var command = MobileStrategies.Command;
        var requested = draft.StartsWith(command, StringComparison.OrdinalIgnoreCase)
            && (draft.Length == command.Length || char.IsWhiteSpace(draft[command.Length]));
        if (!requested && !RunOptions.Any(static badge => badge.IsChatStrategy))
            return true;
        if (!CanStartStrategy)
        {
            ErrorText = AgentOf(Model) is null ? MobileStrategies.Unavailable : MobileStrategies.RequiresPause;
            return false;
        }
        if (requested)
        {
            ApplyUserRunOptions([MobileStrategies.Id]);
            PromptText = draft[command.Length..].TrimStart();
            return HasSendDraft;
        }
        return true;
    }

    private void ApplyUserRunOptions(IEnumerable<string> ids)
    {
        var normalized = RemoteProtocol.RunOptions.Normalize(ids);
        if (GetSelectedRunOptionIds().SequenceEqual(normalized, StringComparer.Ordinal))
            return;

        SyncRunOptions(normalized);
        if (_pendingRetry is { RestoresRunOptions: true } retry)
            _pendingRetry = retry with { RestoresRunOptions = false };
        ClearPendingRetryIfPayloadChanged();
        if (IsContextPickerOpen && ContextPickerKind == ContextPickerKind.Strategy)
            RefreshContextOptions();

        var formatted = RemoteProtocol.RunOptions.Format(normalized);
        if (ChatId == Guid.Empty && formatted.Length == 0)
        {
            _pendingConfiguration.RemoveScalar("runOptions");
            OnPropertyChanged(nameof(HasUnsentWork));
            return;
        }

        PushConfiguration("runOptions", formatted);
    }

    private string[] GetSelectedRunOptionIds() =>
        RunOptions.Select(static badge => badge.Id).ToArray();

    private void SyncRunOptions(IEnumerable<string>? ids)
    {
        var normalized = RemoteProtocol.RunOptions.Normalize(ids);
        if (GetSelectedRunOptionIds().SequenceEqual(normalized, StringComparer.Ordinal))
            return;

        RunOptions.Clear();
        foreach (var id in normalized)
        {
            if (RunOptionBadge.FromId(id) is { } badge)
                RunOptions.Add(badge);
        }
    }

    /// <summary>The agent a model runs on, as the PC names it ("agent:antigravity:gemini"); null for the PC's own accounts.</summary>
    internal static string? AgentOf(string? model) => model?.Split(':') is ["agent", var agent, ..] ? agent : null;

    private bool IsModelByok(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return false;
        if (model.StartsWith("byok:", StringComparison.OrdinalIgnoreCase))
            return true;
        return _modelRows.TryGetValue(model, out var row) && !string.IsNullOrWhiteSpace(row.Account);
    }

    /// <summary>
    /// An agent or project is one choice, so picking it closes the sheet; skills and connectors switch on
    /// and off where they are, as the desktop's pickers do.
    /// </summary>
    [RelayCommand]
    private void PickContextOption(ContextOption? option)
    {
        if (option is null || !option.IsEnabled)
            return;

        switch (option.Kind)
        {
            case ContextPickerKind.Agent:
                if (option.IsNone)
                    _ = RemoveAgent();
                else if (!option.IsSelected)
                    SetComposerAgent(option.Value, option.Name, option.Glyph);
                IsContextPickerOpen = false;
                break;
            case ContextPickerKind.Project:
                if (!CanChangeProjectSelection)
                    return;
                if (option.IsNone)
                    _ = RemoveProject();
                else if (!option.IsSelected)
                    SetComposerProject(option.Value, option.Name);
                IsContextPickerOpen = false;
                break;
            case ContextPickerKind.Skills:
                if (option.IsSelected)
                    _ = RemoveSkill(option.Name);
                else
                    AddPendingChip(SkillChips, AvailableSkills, option.Name, "✦");
                break;
            case ContextPickerKind.Connectors:
                if (option.IsSelected)
                    _ = RemoveMcp(option.Name);
                else
                    AddPendingChip(McpChips, AvailableMcps, option.Name, "⚙");
                break;
            case ContextPickerKind.Strategy:
                ToggleRunOption(option.Name);
                break;
        }

        SyncContextSelection();
    }

    private void RefreshContextOptions()
    {
        ContextOptions.Clear();
        switch (ContextPickerKind)
        {
            case ContextPickerKind.Agent:
                ContextOptions.Add(new ContextOption(
                    ContextPickerKind.Agent, "", Strings.Get("NoAgent"), null, null, Strings.Get("LumiOnItsOwn"), isNone: true));
                AddCatalog(AvailableAgents, ContextPickerKind.Agent, enabled: true);
                if (HasAgent && !ContextOptions.Any(option => !option.IsNone && IsContextOptionSelected(option)))
                    ContextOptions.Insert(1, new ContextOption(
                        ContextPickerKind.Agent, AgentName!, AgentName!, AgentValue, AgentGlyph, null));
                break;
            case ContextPickerKind.Project:
                ContextOptions.Add(new ContextOption(
                    ContextPickerKind.Project, "", Strings.Get("NoProject"), null, null, Strings.Get("ChatOfItsOwn"),
                    isNone: true, isEnabled: CanPickProject));
                AddCatalog(AvailableProjects, ContextPickerKind.Project, enabled: CanPickProject);
                if (HasProject && !ContextOptions.Any(option => !option.IsNone && IsContextOptionSelected(option)))
                    ContextOptions.Insert(1, new ContextOption(
                        ContextPickerKind.Project, ProjectName!, ProjectName!, ProjectValue, null, null,
                        isEnabled: CanPickProject));
                break;
            case ContextPickerKind.Skills:
                AddChipsMissingFromCatalog(SkillChips, AvailableSkills, ContextPickerKind.Skills);
                AddCatalog(AvailableSkills, ContextPickerKind.Skills, enabled: true);
                break;
            case ContextPickerKind.Connectors:
                AddChipsMissingFromCatalog(McpChips, AvailableMcps, ContextPickerKind.Connectors);
                AddCatalog(AvailableMcps, ContextPickerKind.Connectors, enabled: true);
                break;
            case ContextPickerKind.Strategy:
                foreach (var option in ComposerRunOptions)
                    ContextOptions.Add(new ContextOption(ContextPickerKind.Strategy, option.Id, option.Name,
                        option.Id, null, option.Description, isEnabled: option.IsEnabled));
                break;
        }

        SyncContextSelection();
        OnPropertyChanged(nameof(IsContextPickerEmpty));

        void AddCatalog(IEnumerable<StrataComposerChip> catalog, ContextPickerKind kind, bool enabled)
        {
            foreach (var chip in catalog)
            {
                ContextOptions.Add(new ContextOption(
                    kind, chip.Name, chip.Name, chip.Value, chip.Glyph, chip.SecondaryText, isEnabled: enabled));
            }
        }

        // A skill or connector the chat already uses stays listed even when the catalog doesn't offer it
        // (one a plugin brought, or one switched off since), so it can still be taken off.
        void AddChipsMissingFromCatalog(
            IEnumerable<StrataComposerChip> chips,
            IReadOnlyCollection<StrataComposerChip> catalog,
            ContextPickerKind kind)
        {
            foreach (var chip in chips)
            {
                if (!catalog.Any(known => SameName(known.Name, chip.Name)))
                    ContextOptions.Add(new ContextOption(kind, chip.Name, chip.Name, chip.Value, chip.Glyph, null));
            }
        }
    }

    private void SyncContextSelection()
    {
        foreach (var option in ContextOptions)
            option.IsSelected = IsContextOptionSelected(option);
    }

    private bool IsContextOptionSelected(ContextOption option) => option.Kind switch
    {
        ContextPickerKind.Agent => option.IsNone ? !HasAgent : Matches(option, AgentValue, AgentName),
        ContextPickerKind.Project => option.IsNone ? !HasProject : Matches(option, ProjectValue, ProjectName),
        ContextPickerKind.Skills => SkillChips.Any(chip => SameName(chip.Name, option.Name)),
        ContextPickerKind.Strategy => RunOptions.Any(badge => string.Equals(badge.Id, option.Name, StringComparison.Ordinal)),
        _ => McpChips.Any(chip => SameName(chip.Name, option.Name))
    };

    /// <summary>A selection matches by id when both sides know one, otherwise by name.</summary>
    private static bool Matches(ContextOption option, string? selectedValue, string? selectedName) =>
        !string.IsNullOrWhiteSpace(selectedValue) && option.Value is { } value
            ? string.Equals(value, selectedValue, StringComparison.OrdinalIgnoreCase)
            : !string.IsNullOrWhiteSpace(selectedName) && SameName(option.Name, selectedName);

    private static bool SameName(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Summarize(IReadOnlyList<StrataComposerChip> chips, string countKey) => chips.Count switch
    {
        0 => Strings.Get("None"),
        1 => chips[0].Name,
        _ => Strings.Get(countKey, chips.Count)
    };
}
