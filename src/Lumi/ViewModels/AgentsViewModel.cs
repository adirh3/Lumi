using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using StrataSearch;

namespace Lumi.ViewModels;

public partial class AgentsViewModel : ObservableObject, IDisposable
{
    private readonly DataStore _dataStore;
    private IReadOnlyList<CapabilityDescriptor> _externalSkills = [];
    private int _skillRefreshPending;

    public event Action? AgentsChanged;

    /// <summary>
    /// Raised to open the share sheet for a Lumi; the shell owns the sheet. The flag is true when the
    /// open editor holds edits that the shared (saved) version does not include.
    /// </summary>
    public event Action<LumiAgent, bool>? ShareRequested;

    /// <summary>Raised for one-click "Copy for chat"; the flag has the same meaning as for <see cref="ShareRequested"/>.</summary>
    public event Action<LumiAgent, bool>? CopyForChatRequested;

    /// <summary>Raised by "Start chat"; the shell opens a new chat with this Lumi.</summary>
    public event Action<LumiAgent>? ChatRequested;

    /// <summary>Raised with a skill's name when a skill of the open Lumi is opened; the shell switches to the Skills page.</summary>
    public event Action<string>? OpenSkillRequested;

    /// <summary>Raised when an MCP server of the open Lumi is opened; the shell switches to the MCP page.</summary>
    public event Action<Guid>? OpenMcpServerRequested;

    private string? _editorBaseline;
    private bool _restoringSelection;
    private bool _syncingEditor;
    private int _savedToastVersion;

    /// <summary>Raised to open the import sheet; the shell owns the sheet.</summary>
    public event Action? ImportRequested;

    [ObservableProperty] private LumiAgent? _selectedAgent;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editDescription = "";
    [ObservableProperty] private string _editSystemPrompt = "";
    [ObservableProperty] private string _editIconGlyph = "✦";
    [ObservableProperty] private string _searchQuery = "";

    /// <summary>The open Lumi differs from what is stored, including its skill, server and tool choices.</summary>
    [ObservableProperty] private bool _hasUnsavedChanges;

    /// <summary>The system prompt is shown rendered rather than as editable markdown.</summary>
    [ObservableProperty] private bool _isPreviewingPrompt;

    [ObservableProperty] private bool _isConfirmingDelete;
    [ObservableProperty] private bool _showSavedToast;

    /// <summary>0 sorts by name, 1 puts the newest first.</summary>
    [ObservableProperty] private int _sortIndex;

    [RelayCommand]
    private void ClearSearch() => SearchQuery = "";

    public ObservableCollection<LumiAgent> Agents { get; } = [];

    /// <summary>The overview gallery: the same filtered list as <see cref="Agents"/>, with what each one carries.</summary>
    public ObservableCollection<AgentCard> AgentCards { get; } = [];

    /// <summary>All skills available for assignment to agents.</summary>
    public ObservableCollection<SkillToggle> AvailableSkills { get; } = [];

    /// <summary>All MCP servers available for assignment to agents.</summary>
    public ObservableCollection<McpServerToggle> AvailableMcpServers { get; } = [];

    /// <summary>All tools available for assignment to agents.</summary>
    public ObservableCollection<ToolToggle> AvailableTools { get; } = [];

    /// <summary><see cref="AvailableTools"/> grouped by area, sharing the same toggles.</summary>
    public ObservableCollection<ToolGroup> ToolGroups { get; } = [];

     public AgentsViewModel(DataStore dataStore)
     {
         _dataStore = dataStore;
         External.Opened += OnExternalOpened;
         External.CopyRequested += CopyExternal;
         External.PropertyChanged += OnExternalPropertyChanged;
         _dataStore.SkillLibrary.Changed += OnSkillLibraryChanged;
         RefreshList();
     }

    public void Dispose() => _dataStore.SkillLibrary.Changed -= OnSkillLibraryChanged;

    // The library raises Changed on the writer's thread; coalesce bursts into one UI-thread refresh.
    private void OnSkillLibraryChanged()
    {
        if (Interlocked.Exchange(ref _skillRefreshPending, 1) == 0)
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _skillRefreshPending, 0);
                RefreshSkillChoices();
            });
    }

    /// <summary>
    /// Copilot and plugin skills an agent can carry next to the library's own. Rebuilds the skill
    /// choices only when the set of names changed, keeping the open editor's picks.
    /// </summary>
    public void UpdateExternalSkills(CapabilitySnapshot snapshot)
    {
        var external = snapshot.Skills.Where(static skill => !skill.Origin.IsLumi).ToList();
        var changed = external.Count != _externalSkills.Count
            || external.Zip(_externalSkills).Any(static pair => !string.Equals(pair.First.Name, pair.Second.Name, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(pair.First.Label, pair.Second.Label, StringComparison.Ordinal));
        _externalSkills = external;
        if (changed)
            RefreshSkillChoices();
    }

    private void RefreshSkillChoices()
    {
        var wasSyncing = _syncingEditor;
        _syncingEditor = true;
        try
        {
            RebuildSkillToggles(SelectedSkillNames());
        }
        finally
        {
            _syncingEditor = wasSyncing;
        }

        UpdateDirtyState();
        NotifySelectionCounts();
        OnPropertyChanged(nameof(HasAvailableSkills));
    }

    private List<string> SelectedSkillNames()
        => AvailableSkills.Where(static s => s.IsSelected).Select(static s => s.SkillName).ToList();

    /// <summary>Lumis (Copilot agents) from plugins and the GitHub Copilot folder: listed, usable, read-only.</summary>
    public ExternalCapabilitiesViewModel External { get; } = new(CapabilityKind.Agent);

    /// <summary>The front page shows: not a Lumi's editor, not a read-only one.</summary>
    public bool ShowOverview => !IsEditing && !External.IsViewing;

    public bool ShowYoursHeading => External.HasGroups && (HasResults || ShowCompactEmpty);
    public bool ShowCompactEmpty => !HasAnyAgents && External.HasAnyItems && !IsSearching;
    public bool ShowStats => HasAnyAgents || External.HasAnyItems;
    public bool HasExternal => External.HasAnyItems;
    public string ExternalCountText => External.TotalCountText;

    /// <summary>Every Lumi a chat can use, the user's and those from plugins and Copilot, for the Customize row.</summary>
    public string SectionCountText => (_dataStore.Data.Agents.Count + External.TotalCount).ToString(CultureInfo.CurrentCulture);

    [ObservableProperty] private string _savedToastText = Loc.Mg_Saved;

    /// <summary>Raised to open Customize → Discover.</summary>
    public event Action? DiscoverRequested;

    [RelayCommand]
    private void FindInDiscover() => DiscoverRequested?.Invoke();

    private void OnExternalOpened(ExternalCapabilityItem item)
    {
        IsConfirmingDelete = false;
        _restoringSelection = true;
        try
        {
            SelectedAgent = null;
        }
        finally
        {
            _restoringSelection = false;
        }

        IsEditing = false;
    }

    private void OnExternalPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ExternalCapabilitiesViewModel.IsViewing):
                OnPropertyChanged(nameof(ShowOverview));
                break;
            case nameof(ExternalCapabilitiesViewModel.HasGroups):
            case nameof(ExternalCapabilitiesViewModel.HasAnyItems):
            case nameof(ExternalCapabilitiesViewModel.TotalCountText):
                NotifyExternalOverview();
                break;
        }
    }

    private void NotifyExternalOverview()
    {
        OnPropertyChanged(nameof(ShowNoResults));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowYoursHeading));
        OnPropertyChanged(nameof(ShowCompactEmpty));
        OnPropertyChanged(nameof(ShowStats));
        OnPropertyChanged(nameof(HasExternal));
        OnPropertyChanged(nameof(ExternalCountText));
        OnPropertyChanged(nameof(SectionCountText));
    }

    /// <summary>Makes an editable Lumi from a read-only agent's persona and opens it.</summary>
    private void CopyExternal(ExternalCapabilityItem item)
    {
        if (ExternalCapabilityCopier.CopyAgent(_dataStore, item.Descriptor) is not { } agent)
            return;

        _ = _dataStore.SaveAsync();
        External.Close();
        if (!string.IsNullOrEmpty(SearchQuery))
            SearchQuery = "";
        RefreshList();
        SelectedAgent = agent;
        FlashSaved(Loc.External_CopiedToast);
        AgentsChanged?.Invoke();
    }

    public bool IsNewAgent => IsEditing && SelectedAgent is null;
    public bool ShowSaveBar => IsEditing && (HasUnsavedChanges || IsNewAgent) && !IsConfirmingDelete;
    public bool CanSave => !string.IsNullOrWhiteSpace(EditName);
    public string SaveButtonText => IsNewAgent ? Loc.Lumis_Create : Loc.Mg_SaveChanges;
    public string SaveBarText => !CanSave ? Loc.Mg_NameFirst : IsNewAgent ? Loc.Mg_NotSavedYet : Loc.Mg_Unsaved;
    public string DiscardButtonText => IsNewAgent ? Loc.Common_Cancel : Loc.Mg_Discard;
    public string DetailTitle => string.IsNullOrWhiteSpace(EditName) ? Loc.Lumis_NewTitle : EditName;
    public string DeleteConfirmText => string.Format(CultureInfo.CurrentCulture, Loc.Mg_DeleteConfirm, DetailTitle);
    public bool HasAnyAgents => _dataStore.Data.Agents.Count > 0;
    public bool HasResults => AgentCards.Count > 0;
    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchQuery);
    public bool ShowNoResults => IsSearching && !HasResults && !External.HasGroups;
    public bool ShowEmptyState => !HasAnyAgents && !External.HasAnyItems;
    public string NoResultsText => string.Format(CultureInfo.CurrentCulture, Loc.Mg_NoResults, SearchQuery.Trim());
    public string TotalCountText => _dataStore.Data.Agents.Count.ToString(CultureInfo.CurrentCulture);
    public string ChatsWithLumisText => _dataStore.Data.Chats.Count(chat => chat.AgentId is not null).ToString(CultureInfo.CurrentCulture);
    public bool IsSortedByName => SortIndex == 0;
    public bool IsSortedByRecent => SortIndex == 1;
    public bool HasPrompt => !string.IsNullOrWhiteSpace(EditSystemPrompt);

    /// <summary>Only feeds the markdown renderer while the preview is showing, so typing never re-renders it.</summary>
    public string PreviewPrompt => IsPreviewingPrompt ? EditSystemPrompt : "";

    /// <summary>A long rendered preview has been unfolded.</summary>
    [ObservableProperty] private bool _isPreviewExpanded;

    public bool IsPreviewLong => ManagementText.IsLongMarkdown(EditSystemPrompt);
    public bool IsPreviewClipped => IsPreviewLong && !IsPreviewExpanded;
    public string PreviewToggleText => IsPreviewExpanded ? Loc.Mg_ShowLess : Loc.Mg_ShowMore;

    [RelayCommand]
    private void TogglePreviewExpanded() => IsPreviewExpanded = !IsPreviewExpanded;

    partial void OnIsPreviewExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPreviewClipped));
        OnPropertyChanged(nameof(PreviewToggleText));
    }
    public bool IsBuiltInAgent => SelectedAgent?.IsBuiltIn == true;
    public bool IsLearningAgent => SelectedAgent?.IsLearningAgent == true;
    public string CreatedLabel => SelectedAgent is { } agent
        ? string.Format(CultureInfo.CurrentCulture, Loc.Mg_Created, ManagementText.Date(agent.CreatedAt))
        : "";
    public int SelectedAgentChatCount => SelectedAgent is { } agent
        ? _dataStore.Data.Chats.Count(chat => chat.AgentId == agent.Id)
        : 0;
    public string ChatCountLabel => SelectedAgentChatCount > 0
        ? ManagementText.Count(SelectedAgentChatCount, Loc.Lumis_ChatCountOne, Loc.Lumis_ChatCountMany)
        : Loc.Lumis_NoChats;
    public int SelectedSkillCount => AvailableSkills.Count(static skill => skill.IsSelected);
    public int SelectedServerCount => AvailableMcpServers.Count(static server => server.IsSelected);
    public int SelectedToolCount => AvailableTools.Count(static tool => tool.IsSelected);
    public string SkillsCountText => string.Format(CultureInfo.CurrentCulture, Loc.Lumis_SelectedOf, SelectedSkillCount, AvailableSkills.Count);
    public string ServersCountText => string.Format(CultureInfo.CurrentCulture, Loc.Lumis_SelectedOf, SelectedServerCount, AvailableMcpServers.Count);
    public string ToolsCountText => string.Format(CultureInfo.CurrentCulture, Loc.Lumis_SelectedOf, SelectedToolCount, AvailableTools.Count);
    public string SkillsChipText => ManagementText.Count(SelectedSkillCount, Loc.Lumis_CapSkillsOne, Loc.Lumis_CapSkillsMany);
    public string ServersChipText => ManagementText.Count(SelectedServerCount, Loc.Lumis_CapServersOne, Loc.Lumis_CapServersMany);
    public string ToolsChipText => SelectedToolCount == AvailableTools.Count
        ? Loc.Lumis_AllTools
        : SelectedToolCount == 0
            ? Loc.Lumis_NoTools
            : ManagementText.Count(SelectedToolCount, Loc.Lumis_ToolsOne, Loc.Lumis_ToolsMany);
    public bool HasAvailableSkills => AvailableSkills.Count > 0;
    public bool HasAvailableServers => AvailableMcpServers.Count > 0;
    public bool AllToolsSelected => AvailableTools.Count > 0 && SelectedToolCount == AvailableTools.Count;
    public string ToggleAllToolsText => AllToolsSelected ? Loc.Lumis_ClearAll : Loc.Lumis_SelectAll;

    /// <summary>"All tools", "No Lumi tools" or "5 tools", for a stored Lumi.</summary>
    internal static string DescribeTools(LumiAgent agent)
    {
        if (!agent.HasToolRestrictions)
            return Loc.Lumis_AllTools;

        var visible = KnownTools.Count(tool => IsToolGroupAvailable(tool.Group)
            && ToolDisplayHelper.ToRuntimeToolNames(agent.ToolNames).Contains(tool.Name));
        return visible == 0
            ? Loc.Lumis_NoTools
            : ManagementText.Count(visible, Loc.Lumis_ToolsOne, Loc.Lumis_ToolsMany);
    }

     public void RefreshFromStore()
     {
         // Rebuilding the list clears the sidebar's selection, and through its two-way binding the
         // open Lumi. Put it back quietly afterwards: the editor stays attached, stays open or closed
         // as it was, and keeps edits in progress, including skill, server and tool choices.
         var open = SelectedAgent;
         var hasUnsavedEdits = IsEditing && CaptureEditor() != _editorBaseline;
         var chosenSkills = SelectedSkillNames();
         var chosenServers = AvailableMcpServers.Where(static s => s.IsSelected).Select(static s => s.McpServerId).ToHashSet();
         var chosenTools = AvailableTools.Where(static t => t.IsSelected).Select(static t => t.ToolName).ToHashSet(StringComparer.Ordinal);
         RefreshList();

         var stored = open is null
             ? null
             : _dataStore.Data.Agents.FirstOrDefault(agent => agent.Id == open.Id);

         if (open is not null && stored is null)
         {
             SelectedAgent = null;
             IsEditing = false;
             RefreshAvailableSkills(null);
             RefreshAvailableMcpServers(null);
             RefreshAvailableTools(null);
             return;
         }

         if (stored is not null)
             RestoreSelection(stored);

         // The lists are rebuilt either way so newly added skills and servers can be chosen.
         RefreshAvailableSkills(stored);
         RefreshAvailableMcpServers(stored);
         RefreshAvailableTools(stored);

         if (hasUnsavedEdits)
         {
             RebuildSkillToggles(chosenSkills);
             foreach (var server in AvailableMcpServers)
                 server.IsSelected = chosenServers.Contains(server.McpServerId);
             foreach (var tool in AvailableTools)
                 tool.IsSelected = chosenTools.Contains(tool.ToolName);
             UpdateDirtyState();
             NotifyDetailFacts();
             return;
         }

         if (stored is not null)
             SyncEditorFromAgent(stored);
         _editorBaseline = CaptureEditor();
         UpdateDirtyState();
         NotifyDetailFacts();
     }

     private void RestoreSelection(LumiAgent agent)
     {
         _restoringSelection = true;
         try
         {
             SelectedAgent = agent;
         }
         finally
         {
             _restoringSelection = false;
         }
     }

    private void RefreshList()
    {
        Agents.Clear();
        var hasQuery = !string.IsNullOrWhiteSpace(SearchQuery);
        var items = hasQuery
            ? SearchPipeline.Rank(
                _dataStore.Data.Agents,
                SearchQuery,
                static agent =>
                [
                    SearchField.Primary(agent.Name, 3.4),
                    new SearchField(agent.DisplayDescription, 1.8),
                    SearchField.Content(agent.SystemPrompt, 0.95)
                ],
                static agent => new SearchSortMetadata(Text: agent.Name))
            : SortIndex == 1
                ? _dataStore.Data.Agents.OrderByDescending(agent => agent.CreatedAt).ToArray()
                : _dataStore.Data.Agents.OrderBy(agent => agent.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

        foreach (var agent in items)
            Agents.Add(agent);

        var chatCounts = _dataStore.Data.Chats
            .Where(static chat => chat.AgentId is not null)
            .GroupBy(static chat => chat.AgentId!.Value)
            .ToDictionary(static group => group.Key, static group => group.Count());
        AgentCards.Clear();
        foreach (var agent in Agents)
            AgentCards.Add(new AgentCard(agent, chatCounts.GetValueOrDefault(agent.Id), EditAgent, StartChatWith));

        // The sidebar follows the open Lumi one way; re-announcing it re-selects the row after a rebuild.
        OnPropertyChanged(nameof(SelectedAgent));
        OnPropertyChanged(nameof(HasAnyAgents));
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(ShowNoResults));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(NoResultsText));
        OnPropertyChanged(nameof(TotalCountText));
        OnPropertyChanged(nameof(ChatsWithLumisText));
        NotifyExternalOverview();
    }

    private void RefreshAvailableSkills(LumiAgent? agent) => RebuildSkillToggles(agent?.SkillNames ?? []);

    /// <summary>
    /// The library's readable skills by display name, then Copilot and plugin skills, then any chosen
    /// name that matches neither. Those stay listed and chosen so saving never drops them silently.
    /// </summary>
    private void RebuildSkillToggles(IEnumerable<string> selectedNames)
    {
        var selected = new HashSet<string>(
            selectedNames.Where(static name => !string.IsNullOrWhiteSpace(name)),
            StringComparer.OrdinalIgnoreCase);
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var toggle in AvailableSkills)
            toggle.PropertyChanged -= OnToggleChanged;
        AvailableSkills.Clear();

        var library = _dataStore.SkillLibrary.List()
            .Where(static skill => skill.State == SkillState.Ok)
            .OrderBy(static skill => skill.DisplayName, StringComparer.CurrentCultureIgnoreCase);
        foreach (var skill in library)
        {
            if (listed.Add(skill.Name))
                AddSkillToggle(new SkillToggle(skill.Name, skill.DisplayName, skill.IconGlyph, skill.DisplayDescription,
                    selected.Contains(skill.Name)));
        }

        var external = _externalSkills
            .Where(skill => (skill.IsUserInvocable && skill.IsEnabled) || selected.Contains(skill.Name))
            .OrderBy(static skill => skill.Label, StringComparer.CurrentCultureIgnoreCase);
        foreach (var skill in external)
        {
            if (listed.Add(skill.Name))
                AddSkillToggle(new SkillToggle(skill.Name, skill.Label, skill.Glyph ?? CopilotSdkCapabilityProvider.SkillGlyph,
                    skill.DisplayDescription ?? skill.Description ?? "", selected.Contains(skill.Name),
                    SkillToggleKind.External, skill.SourceLabel));
        }

        foreach (var name in selected.Where(listed.Add).Order(StringComparer.CurrentCultureIgnoreCase))
        {
            AddSkillToggle(new SkillToggle(name, name, SkillLibrary.DefaultIcon,
                string.Format(CultureInfo.CurrentCulture, Loc.Lumis_SkillMissingTooltip, name), isSelected: true,
                SkillToggleKind.Missing, Loc.Lumis_SkillMissing));
        }

        OnPropertyChanged(nameof(HasAvailableSkills));
    }

    private void AddSkillToggle(SkillToggle toggle)
    {
        toggle.PropertyChanged += OnToggleChanged;
        AvailableSkills.Add(toggle);
    }

    private void RefreshAvailableMcpServers(LumiAgent? agent)
    {
        AvailableMcpServers.Clear();
        foreach (var server in _dataStore.Data.McpServers.OrderBy(s => s.Name))
        {
            var isAssigned = agent?.McpServerIds.Contains(server.Id) == true;
            var toggle = new McpServerToggle(server.Id, server.Name, isAssigned, server.Description, server.IsEnabled);
            toggle.PropertyChanged += OnToggleChanged;
            AvailableMcpServers.Add(toggle);
        }

        OnPropertyChanged(nameof(HasAvailableServers));
    }

    private void OnToggleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SkillToggle.IsSelected))
            return;

        UpdateDirtyState();
        NotifySelectionCounts();
    }

    private static readonly (string Name, string DisplayNameKey, string Group, string DescriptionKey)[] KnownTools =
    [
        ("lumi_fetch", nameof(Loc.Lumis_ToolFetch), "Web", nameof(Loc.Lumis_ToolFetchDesc)),
        (ToolDisplayHelper.BrowserOpenToolName, nameof(Loc.Lumis_ToolBrowserOpen), "Browser", nameof(Loc.Lumis_ToolBrowserOpenDesc)),
        (ToolDisplayHelper.BrowserLookToolName, nameof(Loc.Lumis_ToolBrowserLook), "Browser", nameof(Loc.Lumis_ToolBrowserLookDesc)),
        (ToolDisplayHelper.BrowserFindToolName, nameof(Loc.Lumis_ToolBrowserFind), "Browser", nameof(Loc.Lumis_ToolBrowserFindDesc)),
        (ToolDisplayHelper.BrowserDoToolName, nameof(Loc.Lumis_ToolBrowserDo), "Browser", nameof(Loc.Lumis_ToolBrowserDoDesc)),
        (ToolDisplayHelper.BrowserJsToolName, nameof(Loc.Lumis_ToolBrowserJs), "Browser", nameof(Loc.Lumis_ToolBrowserJsDesc)),
        (ToolDisplayHelper.BrowserTabsToolName, nameof(Loc.Lumis_ToolBrowserTabs), "Browser", nameof(Loc.Lumis_ToolBrowserTabsDesc)),
        (ToolDisplayHelper.BrowserScreenshotToolName, nameof(Loc.Lumis_ToolBrowserScreenshot), "Browser", nameof(Loc.Lumis_ToolBrowserScreenshotDesc)),
        ("ui_list_windows", nameof(Loc.Lumis_ToolListWindows), "Desktop", nameof(Loc.Lumis_ToolListWindowsDesc)),
        ("ui_inspect", nameof(Loc.Lumis_ToolInspectWindow), "Desktop", nameof(Loc.Lumis_ToolInspectWindowDesc)),
        ("ui_do", nameof(Loc.Lumis_ToolAutomateWindow), "Desktop", nameof(Loc.Lumis_ToolAutomateWindowDesc)),
        ("ui_screenshot", nameof(Loc.Lumis_ToolScreenshotWindow), "Desktop", nameof(Loc.Lumis_ToolScreenshotWindowDesc)),
        ("ui_click_at", nameof(Loc.Lumis_ToolClickScreenshot), "Desktop", nameof(Loc.Lumis_ToolClickScreenshotDesc)),
        ("ui_find", nameof(Loc.Lumis_ToolFindElement), "Desktop", nameof(Loc.Lumis_ToolFindElementDesc)),
        ("ui_click", nameof(Loc.Lumis_ToolClickElement), "Desktop", nameof(Loc.Lumis_ToolClickElementDesc)),
        ("ui_type", nameof(Loc.Lumis_ToolTypeText), "Desktop", nameof(Loc.Lumis_ToolTypeTextDesc)),
        ("ui_press_keys", nameof(Loc.Lumis_ToolPressKeys), "Desktop", nameof(Loc.Lumis_ToolPressKeysDesc)),
        ("ui_read", nameof(Loc.Lumis_ToolReadElement), "Desktop", nameof(Loc.Lumis_ToolReadElementDesc)),
        ("announce_file", nameof(Loc.Lumis_ToolAnnounceFile), "Utility", nameof(Loc.Lumis_ToolAnnounceFileDesc)),
        ("skill", nameof(Loc.Lumis_ToolLoadSkill), "Utility", nameof(Loc.Lumis_ToolLoadSkillDesc)),
        ("ask_question", nameof(Loc.Lumis_ToolAskQuestion), "Utility", nameof(Loc.Lumis_ToolAskQuestionDesc)),
        ("ask_input", nameof(Loc.Lumis_ToolRequestInput), "Utility", nameof(Loc.Lumis_ToolRequestInputDesc)),
        ("recall_memory", nameof(Loc.Lumis_ToolRecallMemory), "Utility", nameof(Loc.Lumis_ToolRecallMemoryDesc)),
        ("manage_projects", nameof(Loc.Lumis_ToolManageProjects), "Utility", nameof(Loc.Lumis_ToolManageProjectsDesc)),
        ("manage_skills", nameof(Loc.Lumis_ToolManageSkills), "Utility", nameof(Loc.Lumis_ToolManageSkillsDesc)),
        ("manage_lumis", nameof(Loc.Lumis_ToolManageAgents), "Utility", nameof(Loc.Lumis_ToolManageAgentsDesc)),
        ("manage_mcps", nameof(Loc.Lumis_ToolManageConnectors), "Utility", nameof(Loc.Lumis_ToolManageConnectorsDesc)),
        ("manage_jobs", nameof(Loc.Lumis_ToolManageJobs), "Utility", nameof(Loc.Lumis_ToolManageJobsDesc)),
        ("manage_memories", nameof(Loc.Lumis_ToolManageMemories), "Utility", nameof(Loc.Lumis_ToolManageMemoriesDesc)),
        ("manage_current_chat", nameof(Loc.Lumis_ToolManageCurrentChat), "Utility", nameof(Loc.Lumis_ToolManageCurrentChatDesc)),
        ("manage_chats", nameof(Loc.Lumis_ToolManageChats), "Utility", nameof(Loc.Lumis_ToolManageChatsDesc)),
        ("search_chats", nameof(Loc.Lumis_ToolSearchChats), "Utility", nameof(Loc.Lumis_ToolSearchChatsDesc)),
        ("read_chat", nameof(Loc.Lumis_ToolReadChat), "Utility", nameof(Loc.Lumis_ToolReadChatDesc)),
    ];

    /// <summary>Friendly name for a Lumi tool id (legacy ids included); unknown ids are shown as written.</summary>
    internal static string GetToolDisplayName(string toolName)
    {
        var runtimeName = ToolDisplayHelper.ToRuntimeToolName(toolName);
        foreach (var (name, displayNameKey, _, _) in KnownTools)
        {
            if (string.Equals(name, runtimeName, StringComparison.Ordinal))
                return Loc.Get(displayNameKey);
        }

        return toolName;
    }

    private void RefreshAvailableTools(LumiAgent? agent)
    {
        AvailableTools.Clear();
        var toolNames = agent?.ToolNames ?? [];
        var runtimeToolNames = ToolDisplayHelper.ToRuntimeToolNames(toolNames);
        var hasRestrictions = agent?.HasToolRestrictions == true;
        foreach (var (name, displayNameKey, group, descriptionKey) in KnownTools)
        {
            // Use the same browser availability policy as session registration and Settings.
            if (!IsToolGroupAvailable(group))
                continue;
            var isAssigned = !hasRestrictions || runtimeToolNames.Contains(name);
            var toggle = new ToolToggle(name, Loc.Get(displayNameKey), group, Loc.Get(descriptionKey), isAssigned);
            toggle.PropertyChanged += OnToggleChanged;
            AvailableTools.Add(toggle);
        }

        ToolGroups.Clear();
        foreach (var group in AvailableTools.GroupBy(static tool => tool.Group))
            ToolGroups.Add(new ToolGroup(group.Key, DescribeToolGroup(group.Key), group.ToList()));
    }

    private static string DescribeToolGroup(string group) => group switch
    {
        "Web" => Loc.Lumis_ToolGroup_Web,
        "Browser" => Loc.Lumis_ToolGroup_Browser,
        "Desktop" => Loc.Lumis_ToolGroup_Desktop,
        "Utility" => Loc.Lumis_ToolGroup_Utility,
        _ => group
    };

    /// <summary>Whether a tool group is usable on this host.</summary>
    private static bool IsToolGroupAvailable(string group)
        => group switch
        {
            "Browser" => NativeBrowserLogic.IsEmbeddedBrowserAvailable,
            "Desktop" => OperatingSystem.IsWindows(),
            _ => true,
        };

    [RelayCommand]
    private void NewAgent()
    {
        SelectedAgent = null;
        _syncingEditor = true;
        try
        {
            EditName = "";
            EditDescription = "";
            EditSystemPrompt = "";
            EditIconGlyph = "✦";
            RefreshAvailableSkills(null);
            RefreshAvailableMcpServers(null);
            RefreshAvailableTools(null);
        }
        finally
        {
            _syncingEditor = false;
        }

        _editorBaseline = CaptureEditor();
        IsPreviewingPrompt = false;
        IsPreviewExpanded = false;
        IsConfirmingDelete = false;
        External.Close();
        IsEditing = true;
        UpdateDirtyState();
        NotifyDetailFacts();
    }

    [RelayCommand]
    private void EditAgent(LumiAgent agent)
    {
        SelectedAgent = agent;
    }

    /// <summary>Opens a Lumi by id, clearing a search that would hide it from the list.</summary>
    public void OpenById(Guid id)
    {
        if (_dataStore.Data.Agents.FirstOrDefault(agent => agent.Id == id) is not { } agent)
            return;

        if (!Agents.Contains(agent))
            SearchQuery = "";
        if (ReferenceEquals(SelectedAgent, agent))
        {
            IsEditing = true;
            return;
        }

        SelectedAgent = agent;
    }

    /// <summary>Back to the overview.</summary>
    [RelayCommand]
    private void CloseDetail()
    {
        IsConfirmingDelete = false;
        SelectedAgent = null;
        IsEditing = false;
        External.Close();
    }

     partial void OnSelectedAgentChanged(LumiAgent? value)
     {
         if (value is null || _restoringSelection) return;
         External.Close();
         _syncingEditor = true;
         try
         {
             SyncEditorFromAgent(value);
             RefreshAvailableSkills(value);
             RefreshAvailableMcpServers(value);
             RefreshAvailableTools(value);
         }
         finally
         {
             _syncingEditor = false;
         }

         _editorBaseline = CaptureEditor();
         IsPreviewingPrompt = !string.IsNullOrWhiteSpace(value.SystemPrompt);
         IsPreviewExpanded = false;
         IsConfirmingDelete = false;
         IsEditing = true;
         UpdateDirtyState();
         NotifyDetailFacts();
     }

    private string CaptureEditor()
        => string.Join(
            '\u001F',
            EditName,
            EditDescription,
            EditSystemPrompt,
            EditIconGlyph,
            string.Join(',', SelectedSkillNames().Order(StringComparer.OrdinalIgnoreCase)),
            string.Join(',', AvailableMcpServers.Where(static s => s.IsSelected).Select(static s => s.McpServerId)),
            string.Join(',', AvailableTools.Where(static t => t.IsSelected).Select(static t => t.ToolName)));

     private void SyncEditorFromAgent(LumiAgent agent)
     {
         var wasSyncing = _syncingEditor;
         _syncingEditor = true;
         try
         {
             EditName = agent.Name;
             EditDescription = agent.Description;
             EditSystemPrompt = agent.SystemPrompt;
             EditIconGlyph = agent.IconGlyph;
         }
         finally
         {
             _syncingEditor = wasSyncing;
         }
     }

    private void UpdateDirtyState()
    {
        if (_syncingEditor)
            return;

        HasUnsavedChanges = IsEditing && CaptureEditor() != _editorBaseline;
        NotifyEditorState();
    }

    private void NotifyEditorState()
    {
        OnPropertyChanged(nameof(IsNewAgent));
        OnPropertyChanged(nameof(ShowSaveBar));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveButtonText));
        OnPropertyChanged(nameof(SaveBarText));
        OnPropertyChanged(nameof(DiscardButtonText));
        OnPropertyChanged(nameof(DetailTitle));
        OnPropertyChanged(nameof(HasPrompt));
        OnPropertyChanged(nameof(IsPreviewLong));
        OnPropertyChanged(nameof(IsPreviewClipped));
        if (IsPreviewingPrompt)
            OnPropertyChanged(nameof(PreviewPrompt));
    }

    private void NotifySelectionCounts()
    {
        if (_syncingEditor)
            return;

        OnPropertyChanged(nameof(SelectedSkillCount));
        OnPropertyChanged(nameof(SelectedServerCount));
        OnPropertyChanged(nameof(SelectedToolCount));
        OnPropertyChanged(nameof(SkillsCountText));
        OnPropertyChanged(nameof(ServersCountText));
        OnPropertyChanged(nameof(ToolsCountText));
        OnPropertyChanged(nameof(SkillsChipText));
        OnPropertyChanged(nameof(ServersChipText));
        OnPropertyChanged(nameof(ToolsChipText));
        OnPropertyChanged(nameof(AllToolsSelected));
        OnPropertyChanged(nameof(ToggleAllToolsText));
    }

    /// <summary>Everything on the page that depends on which Lumi is open.</summary>
    private void NotifyDetailFacts()
    {
        NotifySelectionCounts();
        OnPropertyChanged(nameof(IsBuiltInAgent));
        OnPropertyChanged(nameof(IsLearningAgent));
        OnPropertyChanged(nameof(CreatedLabel));
        OnPropertyChanged(nameof(SelectedAgentChatCount));
        OnPropertyChanged(nameof(ChatCountLabel));
        OnPropertyChanged(nameof(HasAvailableSkills));
        OnPropertyChanged(nameof(HasAvailableServers));
    }

    partial void OnEditNameChanged(string value) => UpdateDirtyState();
    partial void OnEditDescriptionChanged(string value) => UpdateDirtyState();
    partial void OnEditSystemPromptChanged(string value) => UpdateDirtyState();
    partial void OnEditIconGlyphChanged(string value) => UpdateDirtyState();
    partial void OnIsEditingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOverview));
        UpdateDirtyState();
    }
    partial void OnHasUnsavedChangesChanged(bool value) => OnPropertyChanged(nameof(ShowSaveBar));
    partial void OnIsConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSaveBar));
        OnPropertyChanged(nameof(DeleteConfirmText));
    }

    partial void OnIsPreviewingPromptChanged(bool value) => OnPropertyChanged(nameof(PreviewPrompt));

    partial void OnSortIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsSortedByName));
        OnPropertyChanged(nameof(IsSortedByRecent));
        RefreshList();
    }

    [RelayCommand]
    private void SortByName() => SortIndex = 0;

    [RelayCommand]
    private void SortByRecent() => SortIndex = 1;

    [RelayCommand]
    private void ShowPreview() => IsPreviewingPrompt = true;

    [RelayCommand]
    private void ShowEditor() => IsPreviewingPrompt = false;

    [RelayCommand]
    private void ToggleAllTools()
    {
        var target = !AllToolsSelected;
        foreach (var tool in AvailableTools)
            tool.IsSelected = target;
    }

    [RelayCommand]
    private void StartChat()
    {
        if (SelectedAgent is { } agent)
            ChatRequested?.Invoke(agent);
    }

    private void StartChatWith(LumiAgent agent) => ChatRequested?.Invoke(agent);

    [RelayCommand]
    private void OpenSkill(SkillToggle? skill)
    {
        if (skill is { CanOpen: true })
            OpenSkillRequested?.Invoke(skill.SkillName);
    }

    [RelayCommand]
    private void OpenMcpServer(McpServerToggle? server)
    {
        if (server is not null)
            OpenMcpServerRequested?.Invoke(server.McpServerId);
    }

    [RelayCommand]
    private void RequestDelete()
    {
        if (SelectedAgent is not null)
            IsConfirmingDelete = true;
    }

    [RelayCommand]
    private void CancelDelete() => IsConfirmingDelete = false;

    [RelayCommand]
    private void ConfirmDelete()
    {
        IsConfirmingDelete = false;
        if (SelectedAgent is { } agent)
            DeleteAgent(agent);
    }

    /// <summary>Throws away edits: an existing Lumi goes back to what is stored, a new one is dropped.</summary>
    [RelayCommand]
    private void DiscardChanges()
    {
        if (SelectedAgent is not { } agent)
        {
            IsEditing = false;
            return;
        }

        _syncingEditor = true;
        try
        {
            SyncEditorFromAgent(agent);
            RefreshAvailableSkills(agent);
            RefreshAvailableMcpServers(agent);
            RefreshAvailableTools(agent);
        }
        finally
        {
            _syncingEditor = false;
        }

        _editorBaseline = CaptureEditor();
        UpdateDirtyState();
        NotifyDetailFacts();
    }

    private async void FlashSaved(string? text = null)
    {
        var version = ++_savedToastVersion;
        SavedToastText = text ?? Loc.Mg_Saved;
        ShowSavedToast = true;
        await Task.Delay(1800);
        if (version == _savedToastVersion)
            ShowSavedToast = false;
    }

    [RelayCommand]
    private void SaveAgent()
    {
        if (string.IsNullOrWhiteSpace(EditName)) return;

        var selectedSkillNames = SelectedSkillNames();

        var selectedMcpServerIds = AvailableMcpServers
            .Where(s => s.IsSelected)
            .Select(s => s.McpServerId)
            .ToList();

        // Empty list = all tools available; only store names when some are deselected.
        // Preserve tools unavailable on this host (Desktop off Windows; Browser on older macOS)
        // so editing an agent never erases its configuration for another supported host.
        var shownToolNames = KnownTools
            .Where(t => IsToolGroupAvailable(t.Group))
            .Select(t => t.Name)
            .ToHashSet();
        var preservedHidden = ToolDisplayHelper.ToRuntimeToolNames(SelectedAgent?.ToolNames ?? [])
            .Where(n => !shownToolNames.Contains(n))
            .ToList();

        // "[]" means "all tools, unrestricted". Collapsing to [] is only safe when no tool groups
        // are hidden on this platform, or the agent was already unrestricted. Otherwise — e.g. a
        // Windows agent that deliberately excluded the Desktop group, edited on Linux/macOS
        // where that group is hidden — collapsing would silently re-enable unavailable tools.
        var hasHiddenGroups = KnownTools.Any(t => !IsToolGroupAvailable(t.Group));
        var wasRestricted = SelectedAgent?.HasToolRestrictions == true;
        var canBeUnrestricted = !(hasHiddenGroups && wasRestricted);

        var allShownSelected = AvailableTools.All(t => t.IsSelected);
        var isUnrestricted = allShownSelected && preservedHidden.Count == 0 && canBeUnrestricted;
        var selectedToolNames = isUnrestricted
            ? []
            : AvailableTools.Where(t => t.IsSelected).Select(t => t.ToolName)
                .Concat(preservedHidden)
                .Distinct()
                .ToList();

        LumiAgent saved;
        if (SelectedAgent is not null)
        {
            SelectedAgent.Name = EditName.Trim();
            SelectedAgent.Description = EditDescription.Trim();
            SelectedAgent.SystemPrompt = EditSystemPrompt.Trim();
            SelectedAgent.IconGlyph = EditIconGlyph;
            SelectedAgent.SkillNames = selectedSkillNames;
            SelectedAgent.McpServerIds = selectedMcpServerIds;
            SelectedAgent.ToolNames = selectedToolNames;
            SelectedAgent.HasExplicitToolSelection = !isUnrestricted;
            saved = SelectedAgent;
        }
        else
        {
            var agent = new LumiAgent
            {
                Name = EditName.Trim(),
                Description = EditDescription.Trim(),
                SystemPrompt = EditSystemPrompt.Trim(),
                IconGlyph = EditIconGlyph,
                SkillNames = selectedSkillNames,
                McpServerIds = selectedMcpServerIds,
                ToolNames = selectedToolNames,
                HasExplicitToolSelection = !isUnrestricted
            };
            _dataStore.Data.Agents.Add(agent);
            saved = agent;
        }

        _ = _dataStore.SaveAsync();

        // Saving keeps the Lumi open: the page now shows what was stored.
        RefreshList();
        RestoreSelection(saved);
        _syncingEditor = true;
        try
        {
            SyncEditorFromAgent(saved);
            RefreshAvailableSkills(saved);
            RefreshAvailableMcpServers(saved);
            RefreshAvailableTools(saved);
        }
        finally
        {
            _syncingEditor = false;
        }

        _editorBaseline = CaptureEditor();
        IsEditing = true;
        UpdateDirtyState();
        NotifyDetailFacts();
        FlashSaved();
        AgentsChanged?.Invoke();
    }

    [RelayCommand]
    private void CancelEdit()
    {
        IsEditing = false;
    }

    [RelayCommand]
    private void DeleteAgent(LumiAgent agent)
    {
        var result = new LumiFeatureManager(_dataStore).ManageLumis("delete", identifier: agent.Id.ToString());
        if (!result.DataChanged)
            return;

        _ = _dataStore.SaveAsync();
        if (SelectedAgent == agent)
        {
            SelectedAgent = null;
            IsEditing = false;
        }
        RefreshList();
        AgentsChanged?.Invoke();
    }

    [RelayCommand]
    private void DeleteSelectedAgent()
    {
        if (SelectedAgent is not null)
            DeleteAgent(SelectedAgent);
    }

    [RelayCommand]
    private void ShareAgent(LumiAgent? agent)
    {
        agent ??= SelectedAgent;
        if (agent is null)
            return;

        var hasUnsavedEdits = IsEditing && ReferenceEquals(agent, SelectedAgent) && CaptureEditor() != _editorBaseline;
        ShareRequested?.Invoke(agent, hasUnsavedEdits);
    }

    [RelayCommand]
    private void CopyAgentForChat(LumiAgent? agent)
    {
        agent ??= SelectedAgent;
        if (agent is null)
            return;

        var hasUnsavedEdits = IsEditing && ReferenceEquals(agent, SelectedAgent) && CaptureEditor() != _editorBaseline;
        CopyForChatRequested?.Invoke(agent, hasUnsavedEdits);
    }

    [RelayCommand]
    private void Import() => ImportRequested?.Invoke();

    partial void OnSearchQueryChanged(string value)
    {
        External.ApplySearch(value);
        RefreshList();
    }
}

public enum SkillToggleKind
{
    Library,
    External,
    Missing,
}

/// <summary>Tracks a skill's selected state in the agent editor.</summary>
public partial class SkillToggle : ObservableObject
{
    /// <summary>The name stored in <see cref="LumiAgent.SkillNames"/>.</summary>
    public string SkillName { get; }

    /// <summary>The label shown in the picker.</summary>
    public string Name { get; }
    public string IconGlyph { get; }
    public string Description { get; }
    public SkillToggleKind Kind { get; }

    /// <summary>Where an external skill comes from, or the "not found" note for a missing one.</summary>
    public string SourceLabel { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasSourceLabel => !string.IsNullOrWhiteSpace(SourceLabel);
    public bool IsExternal => Kind == SkillToggleKind.External;
    public bool IsMissing => Kind == SkillToggleKind.Missing;

    /// <summary>Only the library's own skills open on the Skills page.</summary>
    public bool CanOpen => Kind == SkillToggleKind.Library;
    [ObservableProperty] private bool _isSelected;

    public SkillToggle(string skillName, string name, string iconGlyph, string description, bool isSelected,
        SkillToggleKind kind = SkillToggleKind.Library, string? sourceLabel = null)
    {
        SkillName = skillName;
        Name = name;
        IconGlyph = iconGlyph;
        Description = description;
        Kind = kind;
        SourceLabel = sourceLabel ?? "";
        _isSelected = isSelected;
    }
}

/// <summary>Tracks an MCP server's selected state in the agent editor.</summary>
public partial class McpServerToggle : ObservableObject
{
    public Guid McpServerId { get; }
    public string Name { get; }
    public string Description { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    /// <summary>Whether the server itself is switched on in the MCP page.</summary>
    public bool IsServerEnabled { get; }
    [ObservableProperty] private bool _isSelected;

    public McpServerToggle(Guid mcpServerId, string name, bool isSelected, string description = "", bool isServerEnabled = true)
    {
        McpServerId = mcpServerId;
        Name = name;
        Description = description;
        IsServerEnabled = isServerEnabled;
        _isSelected = isSelected;
    }
}

/// <summary>Tracks a tool's selected state in the agent editor.</summary>
public partial class ToolToggle : ObservableObject
{
    public string ToolName { get; }
    public string DisplayName { get; }
    public string Group { get; }
    public string Description { get; }
    [ObservableProperty] private bool _isSelected;

    public ToolToggle(string toolName, string displayName, string group, string description, bool isSelected)
    {
        ToolName = toolName;
        DisplayName = displayName;
        Group = group;
        Description = description;
        _isSelected = isSelected;
    }
}
