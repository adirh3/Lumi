using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.Services.Context;
using Lumi.Services.Discover;
using Lumi.Services.Sharing;
using Lumi.Services.Storage;
using Lumi.UI;
using StrataTheme.Controls;

namespace Lumi.ViewModels;

public partial class ChatGroup : ObservableObject, IChatGroup
{
    public string Label { get; set; } = "";
    public bool HasHeading { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(State))]
    private ChatFilterStatus? _status;

    public ChatListState? State => ChatStates.OfGroup((ChatFilterKind?)Status);

    public ObservableCollection<Chat> Chats { get; set; } = [];
    IEnumerable IChatGroup.Chats => Chats;
}

public sealed record DetachedChatWindowRequest(
    Chat? Chat,
    ChatWindowViewModel WindowVM,
    Action ReleaseSurface);

public partial class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Display-name cache for BYOK picker tokens, populated by <see cref="InjectByokModels"/>.
    /// Read by <see cref="ChatViewModel.FormatModelDisplay"/> which has no access to <c>UserSettings</c>.
    /// </summary>
    private static readonly ConcurrentDictionary<string, string> _byokDisplayCache = new(StringComparer.Ordinal);

    /// <summary>Snapshot of the display cache for read-only consumers (e.g. ChatViewModel).</summary>
    internal static IReadOnlyDictionary<string, string> ByokDisplayCache => _byokDisplayCache;

    private readonly DataStore _dataStore;
    private readonly CopilotService _copilotService;
    /// <summary>A dedicated BrowserService for Settings cookie import/clear (not tied to any chat).</summary>
    private readonly BrowserService _settingsBrowserService;
    /// <summary>OS credential store for BYOK API keys (CredentialStore mode).</summary>
    private readonly Lumi.Services.Byok.ISecureKeyStore _secureKeyStore;
    private readonly BackgroundJobService _backgroundJobService;
    private readonly bool _ownsBackgroundJobService;
    private readonly ChatSurfaceRegistry _chatSurfaceRegistry;
    private readonly ChatSessionStore _chatSessionStore;
    private readonly bool _ownsChatSessionStore;
    private readonly ChatOrchestrationService _chatOrchestrationService;
    private readonly bool _ownsChatSurfaceRegistry;
    private readonly HashSet<Chat> _runningStateSubscriptions = [];
    private readonly GlobalSearchService _globalSearchService;
    private readonly ContextCuratorService? _contextCuratorService;
    private bool _isDisposed;
    private bool _isRefreshingCopilotState;
    private bool _wasExternalOnly;
    private bool _isSyncingDefaultModelSelectionFromChat;
    private sealed record NewChatDraft(string? Prompt, Guid? ProjectId, ChatRunOptions RunOptions,
        string[] Attachments, StrataComposerChip[] Chats, (string Model, string? Effort)? Agent);
    private NewChatDraft? _parkedNewChat;

    private const int ChatPageSize = 50;
    private int _chatLoadLimit = ChatPageSize;
    [ObservableProperty] private bool _hasMoreChats;

    [ObservableProperty] private int _selectedNavIndex;
    [ObservableProperty] private bool _isDarkTheme = true;
    [ObservableProperty] private bool _isCompactDensity;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isConnecting;
    [ObservableProperty] private string _connectionStatus = Loc.Status_Disconnected;
    [ObservableProperty] private string _userName = "";
    [ObservableProperty] private bool _isOnboarded;
    [ObservableProperty] private Guid? _selectedProjectFilter;
    [ObservableProperty] private bool _isSidebarCollapsed;
    [ObservableProperty] private bool _isAgentDebugMapDismissed;

    public bool IsGlobalUpdateBannerVisible => SettingsVM.ShouldShowUpdateBanner
        && (SelectedNavIndex != 7 || SettingsVM.SelectedPageIndex != SettingsViewModel.AboutPageIndex);

    public bool IsAgentDebugMapVisible
    {
        get
        {
#if DEBUG
            return !IsAgentDebugMapDismissed;
#else
            return false;
#endif
        }
    }

    partial void OnIsAgentDebugMapDismissedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAgentDebugMapVisible));
    }

    public string AgentDebugCurrentPage => DescribeNavPage(SelectedNavIndex);

    /// <summary>
    /// Single source of truth for the nav-index → page mapping. Consumed by the debug overlay and
    /// by the UI responsiveness harness so the two can never silently drift apart.
    /// </summary>
    internal static string DescribeNavPage(int index) => index switch
    {
        0 => "0 Chat (#PageChat, #Composer, #Transcript)",
        1 => "1 Jobs (#PageJobs)",
        2 => "2 Projects (#PageProjects)",
        3 => "3 Skills (#PageSkills)",
        4 => "4 Agents (#PageAgents)",
        5 => "5 Memories (#PageMemories)",
        6 => "6 MCP Servers (#PageMcpServers)",
        7 => "7 Settings (#PageSettings)",
        8 => "8 Library (#PageLibrary)",
        9 => "9 Discover (#PageDiscover)",
        10 => "10 Sources (#PageSources)",
        _ => $"{index} Unknown"
    };

    public string AgentDebugMapText =>
        "Debug-only agent map\n" +
        "Nav: #NavChat=0, #NavLibrary=8, #NavJobs=1, #NavCustomize (last section), #NavSettings=7 (or Memories=5)\n" +
        "Customize: #CustomizeDiscoverTab=9, #CustomizeLumisTab=4, #CustomizeSkillsTab=3, #CustomizeMcpTab=6, #CustomizeSourcesTab=10, #CustomizeProjectsTab=2\n" +
        "Settings: #SettingsMemoriesItem=5, #SettingsAiFeaturesItem (AI Features) · Chat list project switcher: #ProjectSwitchButton, #ProjectSwitcherManageButton, #ProjectEditButton\n" +
        "Chat controls: #PageChat, #ChatShell, #Transcript, #Composer, #SearchInput\n" +
        "CLI: --skip-onboarding --debug-agent-harness opens fixture, --test-chat-stress checks tools, --test-mcp-native checks SDK MCP";

    partial void OnSelectedNavIndexChanged(int value)
    {
        // Settings reopens on the page used last; when that is Memories, its own page opens instead.
        if (value == 7 && SettingsVM is not null && SettingsTarget == MemoriesNavIndex)
        {
            SelectedNavIndex = MemoriesNavIndex;
            return;
        }

        if (value == MemoriesNavIndex && SettingsVM is not null)
        {
            // Memories shows no Settings search results, so opening it ends the search.
            if (SettingsVM.SelectedPageIndex != SettingsViewModel.MemoriesPageIndex)
                SettingsVM.SelectedPageIndex = SettingsViewModel.MemoriesPageIndex;
            SettingsVM.SearchQuery = "";
        }

        OnPropertyChanged(nameof(IsGlobalUpdateBannerVisible));
        OnPropertyChanged(nameof(AgentDebugCurrentPage));
        NotifyCustomizeState();
        if (IsCustomizeIndex(value))
        {
            LastCustomizeNavIndex = value;
            _ = RefreshExternalCapabilitiesAsync(force: false);
            if (value == DiscoverNavIndex)
                _ = DiscoverVM.EnsureLoadedAsync();

        }

        if (value == 1)
        {
            var jobId = _pendingJobSelection;
            _pendingJobSelection = null;
            JobsVM.SetPreferredChat(ChatVM.CurrentChat, jobId);
            JobsVM.RefreshFromStore();

        }
        else if (value == LibraryNavIndex)
        {
            _ = LibraryVM.EnsureLoadedAsync();
        }
        else if (value == 7 && SettingsVM is not null
                 && SettingsVM.SelectedPageIndex == SettingsViewModel.AiModelsPageIndex)
        {
            _ = SettingsVM.RefreshAuthStatusAsync();
        }

        QueueNavigationRecord();
    }

    /// <summary>Nav index of the Library page, the second place in the nav pill.</summary>
    public const int LibraryNavIndex = 8;

    /// <summary>Nav index of Customize → Discover. The other Customize sections keep their page indices.</summary>
    public const int DiscoverNavIndex = 9;
    public const int SourcesNavIndex = 10;

    /// <summary>
    /// Nav index of Settings → Memories. Memories is about the user rather than what Lumi can do, so it
    /// is a Settings page: it keeps the Settings sidebar and lights Settings in the pill.
    /// </summary>
    public const int MemoriesNavIndex = 5;

    /// <summary>
    /// Customize groups the pages that set up how Lumi works: agents, skills, connectors and projects,
    /// plus Discover. Projects are switched from the chat list and set up here, the way agents, skills
    /// and connectors are picked in a chat and set up here. The indices predate the group, so global
    /// search, the debug bridge and saved shortcuts keep addressing the same pages.
    /// </summary>
    public static bool IsCustomizeIndex(int index) => index is 2 or 3 or 4 or 6 or DiscoverNavIndex or SourcesNavIndex;

    /// <summary>The Customize section the nav button returns to.</summary>
    public int LastCustomizeNavIndex { get; set; } = 4;

    public bool IsCustomizeOpen => IsCustomizeIndex(SelectedNavIndex);
    public bool IsDiscoverSection => SelectedNavIndex == DiscoverNavIndex;
    public bool IsLumisSection => SelectedNavIndex == 4;
    public bool IsSkillsSection => SelectedNavIndex == 3;
    public bool IsMcpSection => SelectedNavIndex == 6;
    public bool IsSourcesSection => SelectedNavIndex == SourcesNavIndex;
    public bool IsProjectsSection => SelectedNavIndex == 2;

    /// <summary>What the Customize area lists as available everywhere: the same scope as a chat with no project.</summary>
    private static readonly CapabilityQuery CustomizeCapabilityQuery =
        new([Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)]);

    [RelayCommand]
    private void OpenCustomize() => SelectedNavIndex = CustomizeTarget;

    /// <summary>The Customize section the Customize place opens: the one used last.</summary>
    internal int CustomizeTarget => IsCustomizeIndex(LastCustomizeNavIndex) ? LastCustomizeNavIndex : 4;

    /// <summary>
    /// The page the Settings place opens: the Settings page used last, which may be Memories. A search
    /// typed in the Settings list shows its results on the Settings page, even from Memories.
    /// </summary>
    internal int SettingsTarget =>
        SettingsVM.SelectedPageIndex == SettingsViewModel.MemoriesPageIndex && !SettingsVM.IsSearching
            ? MemoriesNavIndex
            : 7;

    /// <summary>
    /// A Customize section row. Clicking the section already open takes it back to its overview, the
    /// way the "All …" row used to.
    /// </summary>
    [RelayCommand]
    private void OpenCustomizeSection(string indexText)
    {
        if (!int.TryParse(indexText, out var index) || !IsCustomizeIndex(index))
            return;

        if (SelectedNavIndex != index)
        {
            SelectedNavIndex = index;
            return;
        }

        switch (index)
        {
            case 2: ProjectsVM.CloseDetailCommand.Execute(null); break;
            case 3: SkillsVM.CloseDetailCommand.Execute(null); break;
            case 4: AgentsVM.CloseDetailCommand.Execute(null); break;
            case 6: McpServersVM.CloseDetailCommand.Execute(null); break;
            case SourcesNavIndex: SourcesVM.BackCommand.Execute(null); break;
            case DiscoverNavIndex: DiscoverVM.CloseDetailCommand.Execute(null); break;
        }
    }

    /// <summary>Settings reopens on the page used last, which may be Memories.</summary>
    [RelayCommand]
    private void OpenSettings()
    {
        if (SettingsVM.ShouldAutoNavigateToUpdateCenter)
            SettingsVM.OpenUpdateCenter();

        SelectedNavIndex = SettingsTarget;
    }

    /// <summary>
    /// Keeps the Settings list and the open page in step: picking Memories in the list opens its page,
    /// picking another Settings page while Memories is open returns to Settings, and a search typed in
    /// the list shows its results on the Settings page.
    /// </summary>
    private void SyncSettingsPageWithNav()
    {
        if (SelectedNavIndex is 7 or MemoriesNavIndex)
            SelectedNavIndex = SettingsTarget;
    }

    private void NotifyCustomizeState()
    {
        OnPropertyChanged(nameof(IsCustomizeOpen));
        OnPropertyChanged(nameof(IsDiscoverSection));
        OnPropertyChanged(nameof(IsLumisSection));
        OnPropertyChanged(nameof(IsSkillsSection));
        OnPropertyChanged(nameof(IsMcpSection));
        OnPropertyChanged(nameof(IsSourcesSection));
        OnPropertyChanged(nameof(IsProjectsSection));
    }

    /// <summary>
    /// Loads what plugins and the user's Copilot folder provide and hands it to the Skills, Lumis
    /// and MCP sections. Uses the chats' own capability catalog, so the pages list exactly what a
    /// new chat can use.
    /// </summary>
    private async Task RefreshExternalCapabilitiesAsync(bool force)
    {
        if (_isDisposed)
            return;

        try
        {
            await _chatSessionStore.CapabilityCatalog.LoadAsync(CustomizeCapabilityQuery, forceRefresh: force);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"[Customize] Capability refresh failed: {ex.Message}");
        }

        if (Dispatcher.UIThread.CheckAccess())
            ApplyExternalCapabilities();
        else
            Dispatcher.UIThread.Post(ApplyExternalCapabilities);
    }

    private CapabilitySnapshot? GetCustomizeCapabilities()
        => _isDisposed ? null : _chatSessionStore.CapabilityCatalog.GetSnapshot(CustomizeCapabilityQuery);

    private void ApplyExternalCapabilities()
    {
        if (GetCustomizeCapabilities() is not { } snapshot)
            return;

        SkillsVM.External.Update(snapshot);
        AgentsVM.External.Update(snapshot);
        McpServersVM.External.Update(snapshot);
        DiscoverVM.NotifyCapabilitiesChanged();
    }

    private void OnPluginsChanged()
        => Dispatcher.UIThread.Post(() =>
        {
            _ = RefreshExternalCapabilitiesAsync(force: true);
            _ = SetupsVM.RefreshAsync();
            _ = DiscoverVM.RefreshInstalledPluginsAsync();
        });

    private void OnMarketplacesRefreshed(IReadOnlyList<Microsoft.Copilot.Rpc.MarketplaceRefreshEntry> results)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed)
                _ = DiscoverVM.ApplyMarketplaceRefreshAsync(results);
        });

    partial void OnIsConnectedChanged(bool value) => DiscoverVM?.NotifyConnectionChanged(value);

    /// <summary>
    /// A connection starts a new capability generation. Customize reloads only after that reset, or
    /// the reset would discard its result and leave the sections without plugin and Copilot items.
    /// </summary>
    private void RefreshCapabilitiesAfterConnection()
    {
        _chatSessionStore.RefreshCapabilitiesAfterConnectionChange();
        if (IsCustomizeOpen)
            _ = RefreshExternalCapabilitiesAsync(force: false);
    }

    /// <summary>Opens a Customize section with a plugin's parts unfolded in its sidebar.</summary>
    private void ShowPluginParts(string pluginName, CapabilityKind kind)
    {
        var (index, external) = kind switch
        {
            CapabilityKind.Agent => (4, AgentsVM.External),
            CapabilityKind.McpServer => (6, McpServersVM.External),
            _ => (3, SkillsVM.External),
        };

        SelectedNavIndex = index;
        external.Reveal(pluginName);
    }

    private void ManageInDiscover(string pluginName)
    {
        SelectedNavIndex = DiscoverNavIndex;
        _ = DiscoverVM.OpenInstalledPluginAsync(pluginName);
    }

    /// <summary>A setup's "Try it": a new chat with the prompt ready to review. Nothing is sent.</summary>
    private void StartSetupDraft(string prompt)
    {
        OpenNewChat(restoreDraftProject: false);
        ChatVM.PromptText = prompt;
    }

    /// <summary>A setup that is there but turned off: its plugin in Discover, or the Connectors section.</summary>
    private void ManageSetup(SetupSuggestionItem setup)
    {
        if (setup.Installation is { } plugin)
            ManageInDiscover(plugin.Name);
        else
            SelectedNavIndex = 6;
    }

    /// <summary>Nav index of the Jobs (automations) page.</summary>
    private const int JobsNavIndex = 1;

    [RelayCommand]
    private void OpenLibrary() => SelectedNavIndex = LibraryNavIndex;

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    /// <summary>State-aware tooltip for the sidebar collapse/expand toggle.</summary>
    public string SidebarToggleTooltip =>
        Loc.AdaptKeyboardHint(IsSidebarCollapsed ? Loc.Sidebar_ExpandTooltip : Loc.Sidebar_CollapseTooltip);

    /// <summary>
    /// Whether the collapsed icon rail (quick nav shortcuts shown in place of the hidden sidebar)
    /// should be visible. Only when onboarded and collapsed.
    /// </summary>
    public bool ShowSidebarRail => IsOnboarded && IsSidebarCollapsed;

    partial void OnIsSidebarCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(SidebarToggleTooltip));
        OnPropertyChanged(nameof(ShowSidebarRail));
        // Persistence is handled by the primary window's view (see MainWindow.PersistSidebarCollapsed)
        // so secondary windows don't clobber the saved layout preference.
    }

    partial void OnIsOnboardedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSidebarRail));
        OnPropertyChanged(nameof(ShowHub));
        SetupsVM.IsWelcome = !value;
    }

    [ObservableProperty] private Guid? _activeChatId;

    // Sub-ViewModels
    private ChatViewModel _chatVM = null!;
    public ChatViewModel ChatVM
    {
        get => _chatVM;
        private set => SetProperty(ref _chatVM, value);
    }
    public BackgroundJobsViewModel JobsVM { get; }
    public SourcesViewModel SourcesVM { get; }
    public SkillsViewModel SkillsVM { get; }
    public AgentsViewModel AgentsVM { get; }
    public ProjectsViewModel ProjectsVM { get; }
    public MemoriesViewModel MemoriesVM { get; }
    public McpServersViewModel McpServersVM { get; }

    /// <summary>Customize → Discover: plugins and MCP servers to add.</summary>
    public DiscoverViewModel DiscoverVM { get; }

    /// <summary>Well-known setups (such as Microsoft 365) and the one suggested now.</summary>
    public SetupSuggestionsViewModel SetupsVM { get; }

    /// <summary>The share sheet for prompts, skills, Lumis and MCP servers (one per window).</summary>
    public ShareSheetViewModel ShareVM { get; }

    /// <summary>The import sheet: SKILL.md, Lumi packs and MCP configs, with a receipt before anything is added.</summary>
    public ImportSheetViewModel ImportVM { get; }

    /// <summary>"Copied for chat" confirmations and the offer to preview a Lumi code found on the clipboard.</summary>
    public CapabilityNoticeViewModel NoticeVM { get; }

    public ChatTagsViewModel ChatTagsVM { get; }
    public LibraryViewModel LibraryVM { get; }
    public SettingsViewModel SettingsVM { get; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloseAcpApprovalCommand))]
    private AcpApprovalViewModel? _acpApproval;
    public IRelayCommand? CloseAcpApprovalCommand => AcpApproval?.DenyCommand;

    /// <summary>My Lumi: the companion's row above the chat list, its setup, and turning it on or off.</summary>
    public MyLumiViewModel MyLumi { get; }

    /// <summary>The welcome. Each replay from Settings swaps in a fresh one.</summary>
    public OnboardingViewModel OnboardingVM
    {
        get => _onboardingVM;
        private set => SetProperty(ref _onboardingVM, value);
    }

    private OnboardingViewModel _onboardingVM;

    public SearchOverlayViewModel SearchOverlayVM { get; }
    public GitHubLoginViewModel LoginVM { get; }

    /// <summary>The browser service used for Settings cookie import/clear.</summary>
    public BrowserService SettingsBrowserService => _settingsBrowserService;

    /// <summary>The application data store.</summary>
    public DataStore DataStore => _dataStore;

    public BackgroundJobService BackgroundJobService => _backgroundJobService;
    public ChatSurfaceRegistry ChatSurfaceRegistry => _chatSurfaceRegistry;

    // Grouped chat list for sidebar
    public ObservableCollection<ChatGroup> ChatGroups { get; } = [];

    // Project list for filter
    public ObservableCollection<Project> Projects { get; } = [];

    public MainViewModel(
        DataStore dataStore,
        CopilotService copilotService,
        UpdateService updateService,
        bool forceOnboarding = false,
        BackgroundJobService? backgroundJobService = null,
        bool startBackgroundJobs = true,
        ChatSurfaceRegistry? chatSurfaceRegistry = null,
        ChatSessionStore? chatSessionStore = null,
        GlobalSearchService? globalSearchService = null,
        ProjectGitSyncService? projectGitSyncService = null,
        Lumi.Services.Byok.ISecureKeyStore? secureKeyStore = null
#if DEBUG
        , bool openAgentDebugHarness = false,
        bool skipOnboarding = false
#endif
        , bool initializeCopilotOnStartup = false
        , ContextCuratorService? contextCuratorService = null
        )
    {
        _dataStore = dataStore;
        _copilotService = copilotService;
        _contextCuratorService = contextCuratorService;
        _secureKeyStore = secureKeyStore ?? Lumi.Services.Byok.SecureKeyStoreFactory.Instance;
        _settingsBrowserService = new BrowserService();
        _chatSurfaceRegistry = chatSurfaceRegistry ?? new ChatSurfaceRegistry();
        _ownsChatSurfaceRegistry = chatSurfaceRegistry is null;
        _globalSearchService = globalSearchService ?? new GlobalSearchService(() => _dataStore.Data, _dataStore);
        _chatSessionStore = chatSessionStore ?? new ChatSessionStore(dataStore, copilotService, _chatSurfaceRegistry, _globalSearchService, _secureKeyStore);
        _ownsChatSessionStore = chatSessionStore is null;

        // Backs the manage_chats tool ("Lumi as a manager"): create/list/status/send/edit across chats.
        // The backend is owned by the (possibly shared) session store for the store's whole lifetime,
        // so every window observes the same instance. Only the primary window handles deletion.
        _chatOrchestrationService = _chatSessionStore.OrchestrationService;
        _chatOrchestrationService.ChatsChanged += OnOrchestrationChatsChanged;
        _chatOrchestrationService.DeleteLocalChat ??= DeleteChatKeepingWorktreeAsync;

        var settings = _dataStore.Data.Settings;
        _isDarkTheme = settings.IsDarkTheme;
        _isCompactDensity = settings.IsCompactDensity;
        _isSidebarCollapsed = settings.SidebarCollapsed;
        _chatListGroupByStatus = settings.ChatListGroupByStatus;
        _userName = settings.UserName ?? "";
#if DEBUG
        _isOnboarded = !forceOnboarding && (settings.IsOnboarded || skipOnboarding);
#else
        _isOnboarded = settings.IsOnboarded && !forceOnboarding;
#endif

        // Shared GitHub login ViewModel
        LoginVM = new GitHubLoginViewModel(copilotService, dataStore);

        _chatVM = AcquireDraftChatSurface(SelectedProjectFilter);
        _chatVM.AddDisplayHost();
        _attentionInbox = new AttentionInboxViewModel(_chatSurfaceRegistry, _chatSessionStore.ChatEvents);
        _attentionInbox.Changed += RefreshUnreadState;
        RefreshUnreadState();
        if (backgroundJobService is null)
        {
            _backgroundJobService = new BackgroundJobService(dataStore, _chatSurfaceRegistry, _chatSessionStore);
        }
        else
        {
            _backgroundJobService = backgroundJobService;
        }
        _ownsBackgroundJobService = backgroundJobService is null;
        _chatSessionStore.BackgroundJobs = _backgroundJobService;
        _backgroundJobService.Sources.Decide = copilotService.DecideAsync;
        JobsVM = new BackgroundJobsViewModel(dataStore, _backgroundJobService);
        SourcesVM = new SourcesViewModel(dataStore, _backgroundJobService.Sources);
        JobsVM.ManageSourcesRequested += () => SelectedNavIndex = SourcesNavIndex;
        SourcesVM.DraftRequested += StartSetupDraft;
        SourcesVM.JobRequested += id => ShowAutomations(id);
        SourcesVM.NewJobRequested += account =>
        {
            ShowAutomations();
            JobsVM.NewSourceJob(account);
        };
        ChatTagsVM = new ChatTagsViewModel(dataStore);
        _dataStore.ChatTagCatalogChanged += OnFilterTagsChanged;
        SkillsVM = new SkillsViewModel(dataStore);
        AgentsVM = new AgentsViewModel(dataStore);
        ProjectsVM = new ProjectsViewModel(dataStore, projectGitSyncService, copilotService.GetSandboxHostSupportAsync);
        MemoriesVM = new MemoriesViewModel(dataStore, contextCuratorService);
        if (_contextCuratorService is not null)
            _contextCuratorService.Changed += OnContextCuratorChanged;
        McpServersVM = new McpServersViewModel(dataStore);
        var pluginCatalog = Program.IsMemoryCheck
            ? new PluginCatalogService(() => null, copilotService.NotifyPluginsChanged)
            : new PluginCatalogService(copilotService);
        SetupsVM = new SetupSuggestionsViewModel(dataStore, copilotService, pluginCatalog, GetCustomizeCapabilities)
        {
            IsWelcome = !_isOnboarded,
        };
        DiscoverVM = new DiscoverViewModel(
            dataStore,
            pluginCatalog,
            new McpRegistryClient(),
            GetCustomizeCapabilities)
        {
            Setups = SetupsVM,
        };
        SetupsVM.TryRequested += StartSetupDraft;
        SetupsVM.ManageRequested += ManageSetup;
        ShareVM = new ShareSheetViewModel(dataStore);
        ImportVM = new ImportSheetViewModel(dataStore);
        NoticeVM = new CapabilityNoticeViewModel(
            dataStore,
            ClipboardHelper.GetTextForNoticeAsync,
            () => IsOnboarded && !ImportVM.IsOpen && !ShareVM.IsOpen);
        LibraryVM = new LibraryViewModel(
            dataStore,
            async chatId => await OpenChatByIdAsync(chatId));
        SettingsVM = new SettingsViewModel(dataStore, copilotService, _settingsBrowserService, updateService, _secureKeyStore, agentRuntimes: _chatSessionStore.AgentRuntimes)
        {
            ProgrammaticAccess = _chatSessionStore.ProgrammaticAccess
        };
        Hub = new(new Lumi.Services.Remote.DesktopHubDeviceStore(dataStore, _secureKeyStore, () => SettingsVM.RemoteInstanceId));
        ConnectHub();
        _chatSessionStore.SettingsWindows.Add(SettingsVM);
        SettingsVM.LoginVM = LoginVM;
        MyLumi = new MyLumiViewModel(
            dataStore,
            OpenChatByIdAsync,
            () => ChatVM,
            action => _chatSessionStore.ApplyToSurfaces(action),
            RefreshChatList,
            () => OpenNewChat(restoreDraftProject: false),
            () =>
            {
                _backgroundJobService.Reschedule();
                RefreshFeatureManagementUi(preserveJobsEditor: true);
                _backgroundJobService.NotifyJobsChanged();
            });
        SettingsVM.MyLumi = MyLumi;
        // Available even when already onboarded, for the --onboarding flag; someone who has been
        // through it before can leave it early.
        _onboardingVM = CreateOnboardingViewModel(isReplay: settings.IsOnboarded);
        SearchOverlayVM = new SearchOverlayViewModel(
            _globalSearchService,
            () => SelectedNavIndex);

        _dataStore.ChatContentChanged += OnDataStoreChatContentChanged;
        _dataStore.ChatsContentReset += OnDataStoreChatsContentReset;

        // Sync settings changes back to MainViewModel
        SettingsVM.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(SettingsViewModel.IsUpdateAvailable)
                or nameof(SettingsViewModel.IsUpdateDownloading)
                or nameof(SettingsViewModel.IsUpdateReadyToRestart)
                or nameof(SettingsViewModel.ShouldShowUpdateBanner)
                or nameof(SettingsViewModel.SelectedPageIndex))
            {
                OnPropertyChanged(nameof(IsGlobalUpdateBannerVisible));
            }

            if (args.PropertyName is nameof(SettingsViewModel.SelectedPageIndex) or nameof(SettingsViewModel.IsSearching))
                SyncSettingsPageWithNav();

            // My Lumi talks on the default model until one is chosen for it.
            if (args.PropertyName is nameof(SettingsViewModel.PreferredModel) or nameof(SettingsViewModel.DefaultModel))
            {
                SettingsVM.NotifyMyLumiModelChanged();
                MyLumi.ApplyModel();
            }

            if (args.PropertyName == nameof(SettingsViewModel.IsDarkTheme))
                IsDarkTheme = SettingsVM.IsDarkTheme;
            else if (args.PropertyName == nameof(SettingsViewModel.IsCompactDensity))
                IsCompactDensity = SettingsVM.IsCompactDensity;
            else if ((args.PropertyName == nameof(SettingsViewModel.PreferredModel)
                      || args.PropertyName == nameof(SettingsViewModel.ReasoningEffort)
                      || args.PropertyName == nameof(SettingsViewModel.ContextWindowTier))
                     && !_isSyncingDefaultModelSelectionFromChat
                     && !string.IsNullOrWhiteSpace(SettingsVM.PreferredModel)
                     && !AgentRuntimeRegistry.IsAgentModel(ChatVM.SelectedModel)
                     && ChatVM.CurrentChat is null)
                ChatVM.RestoreDefaultModelSelection();
            else if (args.PropertyName == nameof(SettingsViewModel.SendWithEnter))
                _chatSessionStore.ApplyToSurfaces(surface => surface.SendWithEnter = SettingsVM.SendWithEnter);
            else if (args.PropertyName == nameof(SettingsViewModel.ShowAnimations))
                _chatSessionStore.ApplyToSurfaces(static surface => surface.NotifyAnimationsChanged());
            else if (args.PropertyName == nameof(SettingsViewModel.ResponseDetail))
                _chatSessionStore.ApplyToSurfaces(surface => surface.InvalidateResponseDetailSession());
            else if (args.PropertyName is nameof(SettingsViewModel.ShowTimestamps)
                     or nameof(SettingsViewModel.ShowToolCalls)
                     or nameof(SettingsViewModel.ShowReasoning)
                     or nameof(SettingsViewModel.ExpandReasoningWhileStreaming))
                _chatSessionStore.ApplyToSurfaces(surface => surface.RebuildTranscriptAndHistory());
            else if (args.PropertyName == nameof(SettingsViewModel.SuggestFollowUps))
                _chatSessionStore.ApplyToSurfaces(surface => surface.ApplySuggestFollowUpsSetting());
            else if (args.PropertyName == nameof(SettingsViewModel.IsAuthenticated))
            {
                if (SettingsVM.IsAuthenticated)
                    _ = RefreshCopilotStateAsync(refreshAuthStatus: false);
                else if (!_isRefreshingCopilotState && !IsConnecting)
                {
                    IsConnected = _copilotService.IsExternalOnly && _copilotService.IsConnected;
                    ConnectionStatus = IsConnected ? Loc.Status_Connected : Loc.Status_Disconnected;
                }
            }
            else if (args.PropertyName == nameof(SettingsViewModel.UserName))
                UserName = SettingsVM.UserName;
            else if (args.PropertyName == nameof(SettingsViewModel.UseBYOKOnly))
            {
                InjectByokModels();
                _chatSessionStore.ApplyToSurfaces(static surface => surface.OnUseByokOnlyChanged());
            }
            else if (args.PropertyName == nameof(SettingsViewModel.EnableDailyBriefs))
            {
                MemoriesVM.RefreshFromStore();
                ProjectsVM.RefreshBriefFacts();
                if (SettingsVM.EnableDailyBriefs)
                    _contextCuratorService?.RequestCheck();
            }
        };

        SkillsVM.SkillsChanged += () =>
        {
            _chatSessionStore.ApplyToSurfaces(surface =>
            {
                surface.InvalidateSystemPromptSession();
                surface.RefreshComposerCatalogs();
            });
            RefreshFeatureManagementUi();
        };
        AgentsVM.AgentsChanged += () =>
        {
            _chatSessionStore.ApplyToSurfaces(surface =>
            {
                surface.InvalidateAgentSession();
                surface.RefreshComposerCatalogs();
            });
            RefreshFeatureManagementUi();
        };

        JobsVM.JobsChanged += () =>
        {
            _backgroundJobService.Reschedule();
            RefreshFeatureManagementUi(refreshJobs: false);
        };
        JobsVM.OpenChatRequested += jobChatId => _ = OpenChatByIdAsync(jobChatId);
        JobsVM.OpenBrowserRequested += OpenJobTargetInBrowserAsync;
        _backgroundJobService.JobsChanged += OnBackgroundJobServiceJobsChanged;
        _backgroundJobService.Sources.Catalog.Changed += OnBackgroundJobServiceJobsChanged;
        _copilotService.ModelCatalogChanged += OnModelCatalogChanged;

        SettingsVM.AmbientPresenceChanged += ApplyAmbientPresenceSetting;
        SettingsVM.PresenceAnimationChanged += ApplyPresenceAnimationSetting;
        SettingsVM.PresenceBrightnessChanged += ApplyPresenceBrightnessSetting;
        SettingsVM.ReplayWelcomeRequested += ReplayWelcome;
        SettingsVM.WhatsNewRequested += OpenWhatsNew;
        WhatsNewVM.Closed += OnWhatsNewClosed;
        WhatsNewVM.ActionRequested += destination => OpenWhatsNewDestination(destination);
        SettingsVM.SettingsChanged += () =>
        {
            RefreshChatList();
        };
        SettingsVM.ApprovalPolicyChanged += () =>
        {
            _chatSessionStore.ApplyToSurfaces(surface => surface.OnApprovalPolicyChanged());
            ProjectsVM.RefreshApprovals();
        };
        SettingsVM.DefaultAgentChanged += () => _chatSessionStore.ApplyToSurfaces(static surface => surface.OnDefaultModelChanged());
        SettingsVM.SystemPromptSettingsChanged += () =>
        {
            _chatSessionStore.ApplyToSurfaces(surface => surface.InvalidateSystemPromptSession());
        };
        SettingsVM.PersonalSkillDirectoriesChanged += () =>
        {
            _chatSessionStore.ApplyPersonalSkillDirectoriesChange();
            _ = RefreshExternalCapabilitiesAsync(force: true);
        };
        SettingsVM.McpDiscoveryRefreshRequested += () =>
        {
            _chatSessionStore.ApplyToSurfaces(surface => surface.InvalidateMcpSession());
        };
        SettingsVM.ByokConfigurationChanged += () =>
        {
            _chatSessionStore.ApplyToSurfaces(static surface => surface.OnByokConfigurationChanged());
            InjectByokModels();
            RefreshChatList();
            // Only a switch into or out of running on external accounts alone needs a reconnect pass.
            var isExternalOnly = _copilotService.IsExternalOnly;
            if (isExternalOnly != _wasExternalOnly && !_isRefreshingCopilotState)
                _ = RefreshCopilotStateAsync(refreshAuthStatus: false);
            _wasExternalOnly = isExternalOnly;
        };

        AttachChatViewModel(ChatVM);

        // Feature-management changes can originate from any chat surface (the visible chat,
        // a chat still running after the user navigated away, a background-job chat, or a
        // detached window). Subscribe at the store level so the main window's collections
        // refresh no matter which surface executed the change.
        _chatSessionStore.SurfaceFeatureManagementStateChanged += OnChatFeatureManagementStateChanged;
        _chatSessionStore.SurfaceApprovalsRemembered += OnChatApprovalsRemembered;
        _chatSessionStore.SurfaceChatChanged += OnSurfaceChatChanged;

        ProjectsVM.ProjectsChanged += () =>
        {
            _chatSessionStore.ApplyToSurfaces(surface =>
            {
                surface.InvalidateProjectSession();
                surface.RefreshCapabilities();
            });
            RefreshFeatureManagementUi();
        };
        ProjectsVM.ApprovalPolicyChanged += () =>
        {
            _chatSessionStore.ApplyToSurfaces(surface => surface.OnApprovalPolicyChanged());
            SettingsVM.RefreshApprovalRules();
        };
        ProjectsVM.AddApprovalRuleRequested += projectId =>
        {
            SettingsVM.SelectedPageIndex = SettingsViewModel.PermissionsPageIndex;
            SelectedNavIndex = 7;
            SettingsVM.StartAddApprovalRuleFor(projectId);
        };

        McpServersVM.McpConfigChanged += () =>
        {
            _chatSessionStore.ApplyMcpConfigurationChange();
            RefreshFeatureManagementUi();
        };

        DiscoverVM.McpServersChanged += () =>
        {
            _chatSessionStore.ApplyMcpConfigurationChange();
            RefreshFeatureManagementUi();
        };
        DiscoverVM.OpenMcpServerRequested += (id, needsSetup) =>
        {
            SelectedNavIndex = 6;
            if (needsSetup)
                McpServersVM.OpenForSetup(id);
            else
                McpServersVM.OpenById(id);
        };
        DiscoverVM.ShowPluginPartsRequested += ShowPluginParts;
        SkillsVM.DiscoverRequested += () => SelectedNavIndex = DiscoverNavIndex;
        AgentsVM.DiscoverRequested += () => SelectedNavIndex = DiscoverNavIndex;
        McpServersVM.DiscoverRequested += () =>
        {
            SelectedNavIndex = DiscoverNavIndex;
            DiscoverVM.ShowServersCommand.Execute(null);
        };
        SkillsVM.External.ManageInDiscoverRequested += ManageInDiscover;
        AgentsVM.External.ManageInDiscoverRequested += ManageInDiscover;
        McpServersVM.External.ManageInDiscoverRequested += ManageInDiscover;
        _copilotService.PluginsChanged += OnPluginsChanged;
        _copilotService.MarketplacesRefreshed += OnMarketplacesRefreshed;

        SkillsVM.ShareRequested += ShareVM.OpenFor;
        AgentsVM.ShareRequested += ShareVM.OpenFor;
        McpServersVM.ShareRequested += ShareVM.OpenFor;
        SkillsVM.ImportRequested += ImportVM.Open;
        AgentsVM.ImportRequested += ImportVM.Open;
        McpServersVM.ImportRequested += ImportVM.Open;
        ImportVM.Imported += OnCapabilitiesImported;
        ImportVM.OpenItemRequested += OpenImportedCapability;
        ImportVM.ChatWithLumiRequested += StartChatWithImportedLumi;
        ImportVM.PromptUseRequested += StartChatWithSharedPrompt;
        AgentsVM.ChatRequested += agent => StartChatWithImportedLumi(agent.Id);
        ProjectsVM.NewChatRequested += StartChatInProject;
        SkillsVM.OpenAgentRequested += OpenLumiPage;
        McpServersVM.OpenAgentRequested += OpenLumiPage;
        AgentsVM.OpenSkillRequested += id =>
        {
            SelectedNavIndex = 3;
            SkillsVM.OpenById(id);
        };
        AgentsVM.OpenMcpServerRequested += id =>
        {
            SelectedNavIndex = 6;
            McpServersVM.OpenById(id);
        };
        MemoriesVM.OpenProjectRequested += id =>
        {
            SelectedNavIndex = 2;
            ProjectsVM.OpenById(id);
        };
        ProjectsVM.OpenBriefRequested += id =>
        {
            SelectedNavIndex = MemoriesNavIndex;
            MemoriesVM.OpenBrief(id);
        };
        MemoriesVM.BriefsChanged += ProjectsVM.RefreshBriefFacts;
        SkillsVM.CopyForChatRequested += (skill, unsaved) => _ = CopyForChatAsync(ShareVM.QuickCopyForChatAsync(skill, unsaved));
        AgentsVM.CopyForChatRequested += (agent, unsaved) => _ = CopyForChatAsync(ShareVM.QuickCopyForChatAsync(agent, unsaved));
        McpServersVM.CopyForChatRequested += (server, unsaved) => _ = CopyForChatAsync(ShareVM.QuickCopyForChatAsync(server, unsaved));
        NoticeVM.PreviewRequested += text => ImportVM.OpenWithText(text, Loc.Import_FromClipboard);
        LoadProjects();
        SubscribeChatRunningState();
        RefreshChatList();
        if (_ownsBackgroundJobService && startBackgroundJobs)
            _backgroundJobService.Start();

#if DEBUG
        if (openAgentDebugHarness)
            OpenAgentDebugHarness();
#endif

        InitializeNavigationHistory();
        if (initializeCopilotOnStartup)
        {
            // Keep saved model choices ready for the first frame; only defer connecting.
            InjectByokModels();
            Dispatcher.UIThread.Post(() =>
            {
                if (!_isDisposed)
                    _ = InitializeAsync();
            }, DispatcherPriority.Background);
        }
    }

    private void PrepareChatSurface(ChatViewModel surface)
    {
        surface.SendWithEnter = _dataStore.Data.Settings.SendWithEnter;
        surface.ActiveProjectFilterId = SelectedProjectFilter;
        if (_chatVM is not null)
            surface.CopyModelCatalogFrom(_chatVM);
    }

    private ChatViewModel AcquireDraftChatSurface(Guid? projectId)
        => _chatSessionStore.AcquireDraft(projectId, PrepareChatSurface);

    /// <summary>Lifecycle and attention events of every chat surface this window's store creates.</summary>
    internal ChatEventHub ChatEvents => _chatSessionStore.ChatEvents;

    internal void ApplyAmbientPresenceSetting(bool enabled)
        => _chatSessionStore.ApplyToSurfaces(surface => surface.ShowAmbientPresence = enabled);

    internal void ApplyPresenceAnimationSetting(bool enabled)
        => _chatSessionStore.ApplyToSurfaces(surface => surface.AnimatePresenceWhileWorking = enabled);

    internal void ApplyPresenceBrightnessSetting(double brightness)
        => _chatSessionStore.ApplyToSurfaces(surface => surface.PresenceBrightness = brightness);

    internal Task<ChatViewModel> AcquireChatSurfaceAsync(Chat chat)
        => _chatSessionStore.AcquireChatAsync(chat, PrepareChatSurface);

    // A device's view or command keeps the existing surface out of the idle LRU, without selecting or loading a chat.
    internal void RetainChatSurface(ChatViewModel surface) => _chatSessionStore.Retain(surface);
    internal void ReleaseChatSurface(ChatViewModel surface) => _chatSessionStore.Release(surface);

    internal async Task GreetMyLumiFromPhoneAsync(Chat chat)
    {
        var surface = await AcquireChatSurfaceAsync(chat);
        try { await MyLumi.GreetAsync(surface, chat); }
        finally { _chatSessionStore.Release(surface); }
    }

    private void AttachChatViewModel(ChatViewModel chatVm)
    {
        // Only the chat this window shows offers its setup suggestion: a detached chat window has none,
        // so its buttons can't act on this window.
        chatVm.SetupSuggestions = SetupsVM;
        chatVm.DefaultModelSelectionChanged += OnChatDefaultModelSelectionChanged;
        chatVm.ChatUpdated += OnChatUpdated;
        chatVm.ChatTitleChanged += OnChatTitleChanged;
        chatVm.PropertyChanged += OnChatViewModelPropertyChanged;
        chatVm.ComposerProjectFilterRequested += OnComposerProjectFilterRequested;
        chatVm.OpenChatRequested += OnChatOpenChatRequested;
        chatVm.RevealChatRequested += OnChatRevealChatRequested;
        chatVm.OpenAutomationsRequested += OnChatOpenAutomationsRequested;
        chatVm.ForkChatRequested += OnChatForkRequested;
        chatVm.SharePromptRequested += OnChatSharePromptRequested;
        chatVm.PromptImportRequested += OnChatPromptImportRequested;
        chatVm.McpRepairRequested += StartMcpRepairChatAsync;
        chatVm.ConnectorsPageRequested += ShowConnectorsPage;
        chatVm.SkillsPageRequested += ShowSkillsPage;
        chatVm.ManageApprovalsRequested += ShowPermissionsPage;
        chatVm.ManageSandboxRequested += ShowProjectSandbox;
        chatVm.CompanionProfileEditRequested += OnCompanionProfileEditRequested;
        chatVm.CompanionSettingsRequested += ShowMyLumiSettings;
    }

    private void DetachChatViewModel(ChatViewModel chatVm)
    {
        // A cached chat must not keep this window (through its suggestions) alive after it closes.
        if (ReferenceEquals(chatVm.SetupSuggestions, SetupsVM))
            chatVm.SetupSuggestions = null;
        chatVm.DefaultModelSelectionChanged -= OnChatDefaultModelSelectionChanged;
        chatVm.ChatUpdated -= OnChatUpdated;
        chatVm.ChatTitleChanged -= OnChatTitleChanged;
        chatVm.PropertyChanged -= OnChatViewModelPropertyChanged;
        chatVm.ComposerProjectFilterRequested -= OnComposerProjectFilterRequested;
        chatVm.OpenChatRequested -= OnChatOpenChatRequested;
        chatVm.RevealChatRequested -= OnChatRevealChatRequested;
        chatVm.OpenAutomationsRequested -= OnChatOpenAutomationsRequested;
        chatVm.ForkChatRequested -= OnChatForkRequested;
        chatVm.SharePromptRequested -= OnChatSharePromptRequested;
        chatVm.PromptImportRequested -= OnChatPromptImportRequested;
        chatVm.McpRepairRequested -= StartMcpRepairChatAsync;
        chatVm.ConnectorsPageRequested -= ShowConnectorsPage;
        chatVm.SkillsPageRequested -= ShowSkillsPage;
        chatVm.ManageApprovalsRequested -= ShowPermissionsPage;
        chatVm.ManageSandboxRequested -= ShowProjectSandbox;
        chatVm.CompanionProfileEditRequested -= OnCompanionProfileEditRequested;
        chatVm.CompanionSettingsRequested -= ShowMyLumiSettings;
    }

    private void OnCompanionProfileEditRequested() => MyLumi.EditProfileCommand.Execute(null);

    /// <summary>My Lumi's settings: its group on Settings → Profile.</summary>
    public void ShowMyLumiSettings()
    {
        SelectedNavIndex = 7;
        SettingsVM.ShowSetting(0, "MyLumiGroup");
    }

    /// <summary>The approval picker's "Sandbox settings": the chat's project, at its sandbox.</summary>
    private void ShowProjectSandbox(Guid projectId)
    {
        SelectedNavIndex = 2;
        ProjectsVM.OpenSandbox(projectId);
    }

    private void OnChatOpenChatRequested(Guid chatId) => _ = OpenChatByIdAsync(chatId);

    private void OnChatRevealChatRequested(Guid chatId)
    {
        var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
        if (chat is not null)
            _ = RevealChatAsync(chat);
    }

    private void OnChatOpenAutomationsRequested(Guid? jobId) => ShowAutomations(jobId);

    /// <summary>The job the Jobs page selects when it next opens, named by a job's wake.</summary>
    private Guid? _pendingJobSelection;

    /// <summary>Shows the Jobs page, where the user's automations live, on <paramref name="jobId"/> when given.</summary>
    public void ShowAutomations(Guid? jobId = null)
    {
        if (SelectedNavIndex != JobsNavIndex)
        {
            _pendingJobSelection = jobId;
            SelectedNavIndex = JobsNavIndex;
            return;
        }

        // Already open (asked from a detached chat window): only another named job changes what it
        // shows, and edits in progress are kept.
        if (jobId is null || JobsVM.SelectedJob?.Id == jobId)
            return;

        JobsVM.SetPreferredChat(ChatVM.CurrentChat, jobId);
        JobsVM.RefreshFromStore(preserveEditorBuffer: true);
    }

    /// <summary>
    /// From a chat's connector list: Discover's connectors, searching for what the user typed, or the
    /// Connectors section of Customize.
    /// </summary>
    public void ShowConnectorsPage(ConnectorsPageRequest request)
    {
        if (!request.Discover)
        {
            SelectedNavIndex = 6;
            return;
        }

        SelectedNavIndex = DiscoverNavIndex;
        DiscoverVM.ShowServersCommand.Execute(null);
        DiscoverVM.SearchQuery = request.Query ?? string.Empty;
    }

    /// <summary>Opens the Skills section of Customize, from a chat's Skills picker.</summary>
    public void ShowSkillsPage() => SelectedNavIndex = 3;

    /// <summary>Opens Settings → Permissions, from a chat's approval mode picker.</summary>
    public void ShowPermissionsPage()
    {
        SettingsVM.SelectedPageIndex = SettingsViewModel.PermissionsPageIndex;
        SelectedNavIndex = 7;
    }

    private void OnChatForkRequested(Chat chat, Guid throughMessageId)
        => _ = ForkChatAsync(chat, throughMessageId);

    private void OnChatSharePromptRequested(PromptShareSource source, Func<PromptShareSource, CancellationToken, Task<SharedPrompt>> prepare)
        => _ = ShareVM.OpenForPromptAsync(source, prepare);

    private void OnChatPromptImportRequested(string text)
    {
        NoticeVM.HideOffer();
        ImportVM.OpenWithText(text, Loc.Import_FromClipboard);
    }

    private void ShowChatSurface(ChatViewModel surface)
    {
        var previous = ChatVM;
        surface.ActiveProjectFilterId = SelectedProjectFilter;
        KeepOpenedResult(surface.CurrentChat);
        if (ReferenceEquals(previous, surface))
        {
            // Already this window's surface, so it already holds this window's display host.
            _chatSessionStore.Release(surface);
            if (surface.CurrentChat is { } chat)
                chat.HasUnreadMessages = false;
            ActiveChatId = surface.CurrentChat?.Id;
            return;
        }

        // The new-chat draft survives its surface, including a project picked independently of the sidebar.
        if (previous.CurrentChat is null && surface.CurrentChat is not null)
        {
            var prompt = previous.PromptText is { Length: > 0 } text ? text : null;
            var projectId = previous.ActiveProjectFilterId is null ? previous.GetCurrentProject()?.Id : null;
            var runOptions = previous.DraftRunOptions;
            // Picking an agent for this one draft doesn't change the account default.
            var agent = previous.DraftAgentPick;
            var hasDraft = prompt is not null || projectId.HasValue || runOptions != ChatRunOptions.None || agent is not null
                || previous.PendingAttachments.Count > 0 || previous.ReferencedChatChips.Count > 0;
            _parkedNewChat = hasDraft
                ? new(prompt, projectId, runOptions, [.. previous.PendingAttachments],
                    previous.ReferencedChatChips.OfType<StrataComposerChip>().ToArray(), agent)
                : null;
        }

        DetachChatViewModel(previous);
        ChatVM = surface;
        AttachChatViewModel(surface);
        // Display hosts are counted, so hand this window's host over to the new surface — the old one may
        // still be on screen in another window.
        if (!_isLocalChatCovered)
        {
            surface.AddDisplayHost();
            previous.RemoveDisplayHost();
        }
        ActiveChatId = surface.CurrentChat?.Id;
        surface.RefreshComposerCatalogs();
        // Cached surfaces are reused without re-running LoadChatAsync, so re-establish the browser panel
        // here (after ActiveChatId is set) to keep the toggle button working after switching chats.
        surface.RestoreBrowserPanelForActiveChat();
        _chatSessionStore.Release(previous);
    }

    private void OnChatDefaultModelSelectionChanged(string model, string? reasoningEffort, string? contextWindowTier)
    {
        SettingsVM.NotifyDefaultModelChanged();
        if (SettingsVM.PreferredModel == model
            && SettingsVM.ReasoningEffort == (reasoningEffort ?? string.Empty)
            && SettingsVM.ContextWindowTier == (contextWindowTier ?? SettingsVM.ContextWindowTier))
            return;

        _isSyncingDefaultModelSelectionFromChat = true;
        try
        {
            SettingsVM.SyncDefaultModelSelectionFromChat(model, reasoningEffort, contextWindowTier);
        }
        finally
        {
            _isSyncingDefaultModelSelectionFromChat = false;
        }
    }

    public void SyncDefaultModelSelectionFromChatSurface(string model, string? reasoningEffort, string? contextWindowTier)
        => OnChatDefaultModelSelectionChanged(model, reasoningEffort, contextWindowTier);

    private void OnSurfaceChatChanged(Chat chat)
    {
        // A draft in another window just became a chat. Observe its first turn without waiting for a save.
        if (chat != ChatVM.CurrentChat && !_runningStateSubscriptions.Contains(chat))
            RefreshLoadedChatList();
    }

    private void OnChatUpdated() => RefreshChatList();

    private void OnChatViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, ChatVM))
            return;

        if (args.PropertyName == nameof(ChatViewModel.CurrentChat))
            ActiveChatId = ChatVM.CurrentChat?.Id;
        else if (args.PropertyName == nameof(ChatViewModel.IsBusy))
            RefreshProjectRunningState();
    }

    private void OnChatFeatureManagementStateChanged()
    {
        _backgroundJobService.Reschedule();
        RefreshFeatureManagementUi(preserveJobsEditor: true);
    }

    /// <summary>"Always in a project" reaches its other open chats, and both lists show the new approval.</summary>
    private void OnChatApprovalsRemembered()
    {
        _chatSessionStore.ApplyToSurfaces(surface => surface.OnApprovalPolicyChanged());
        SettingsVM.RefreshApprovalRules();
        ProjectsVM.RefreshApprovals();
    }

    internal async Task ApplyFeatureChangeAsync(
        FeatureChangeResult result,
        string resource,
        IReadOnlySet<Guid>? affectedProjectChatIds = null)
    {
        if (result.SyncSkillFiles)
            _dataStore.SyncSkillFiles();

        if (result.RenamedMcpOldName is { } oldName && result.RenamedMcpNewName is { } newName)
        {
            foreach (var chat in _dataStore.Data.Chats.Where(chat => chat.ActiveMcpServerNames.Contains(oldName)))
            {
                for (var index = 0; index < chat.ActiveMcpServerNames.Count; index++)
                {
                    if (string.Equals(chat.ActiveMcpServerNames[index], oldName, StringComparison.Ordinal))
                        chat.ActiveMcpServerNames[index] = newName;
                }
                _dataStore.MarkChatChanged(chat);
            }

            _chatSessionStore.ApplyToSurfaces(surface =>
            {
                if (!surface.ActiveMcpServerNames.Contains(oldName, StringComparer.Ordinal))
                    return;

                surface.RemoveMcpByName(oldName);
                surface.RegisterMcpByName(newName);
            });
        }

        if (result.DeletedMcpName is { } deletedName)
        {
            foreach (var chat in _dataStore.Data.Chats.Where(chat => chat.ActiveMcpServerNames.Contains(deletedName)))
            {
                chat.ActiveMcpServerNames.RemoveAll(name =>
                    string.Equals(name, deletedName, StringComparison.Ordinal));
                _dataStore.MarkChatChanged(chat);
            }

            _chatSessionStore.ApplyToSurfaces(surface => surface.RemoveMcpByName(deletedName));
        }

        McpProxyRuntime.Shared.RetireUserRegistrationsExcept(_dataStore.Data.McpServers
            .Where(server => server.IsEnabled
                             && !string.Equals(server.ServerType, "remote", StringComparison.OrdinalIgnoreCase))
            .Select(server => server.Id));

        _chatSessionStore.ApplyToSurfaces(surface =>
        {
            switch (resource)
            {
                case RemoteProtocol.Resources.Projects:
                    if (surface.CurrentChat is { } projectChat
                        && affectedProjectChatIds?.Contains(projectChat.Id) == true)
                    {
                        surface.OnCurrentChatProjectChangedExternally();
                    }
                    break;
                case RemoteProtocol.Resources.Lumis:
                    surface.InvalidateAgentSession();
                    break;
                case RemoteProtocol.Resources.Mcps:
                    surface.InvalidateMcpSession();
                    break;
                case RemoteProtocol.Resources.Skills:
                case RemoteProtocol.Resources.Memories:
                    surface.InvalidateSystemPromptSession();
                    break;
            }

            surface.RefreshComposerCatalogs();
        });

        await _dataStore.SaveAsync();
        _backgroundJobService.Reschedule();
        RefreshFeatureManagementUi(preserveJobsEditor: true);
    }

    private bool IsOutsideProjectFilter(Guid? projectId) =>
        SelectedProjectFilter is { } filter && filter != projectId;

    private void OnComposerProjectFilterRequested(Guid? projectId)
    {
        if (!IsOutsideProjectFilter(projectId))
        {
            // The composer can move an open chat from outside the filter into the selected project.
            if (ChatVM.CurrentChat is not null)
                RefreshLoadedChatList();
            return;
        }

        if (!projectId.HasValue)
        {
            ClearProjectFilterCommand.Execute(null);
            return;
        }

        var project = _dataStore.Data.Projects.FirstOrDefault(p => p.Id == projectId.Value);
        if (project is not null)
            SelectProjectFilterCommand.Execute(project);
    }

    private async Task InitializeAsync()
    {
        await RefreshCopilotStateAsync(refreshAuthStatus: true);
        await RefreshExternalCapabilitiesAsync(force: false);
        if (IsOnboarded)
            await SetupsVM.CheckAtStartupAsync();
        else
            await SetupsVM.RefreshAsync();
    }

    private void OnDataStoreChatContentChanged(ChatContentChange change)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnDataStoreChatContentChanged(change));
            return;
        }

        LibraryVM.MarkDirty();
        if (!_dataStore.Data.Chats.Any(chat => chat.Id == change.ChatId))
            RefreshChatList();
        else if (MyLumi?.Chat?.Id == change.ChatId)
            MyLumi.Refresh();
    }

    private void OnDataStoreChatsContentReset() => LibraryVM.MarkDirty();

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _attentionInbox.Changed -= RefreshUnreadState;
        _attentionInbox.Dispose();
        SetupsVM.TryRequested -= StartSetupDraft;
        SetupsVM.ManageRequested -= ManageSetup;
        SetupsVM.Dispose();
        ShareVM.CloseCommand.Execute(null);
        _dataStore.ChatContentChanged -= OnDataStoreChatContentChanged;
        _dataStore.ChatsContentReset -= OnDataStoreChatsContentReset;
        _backgroundJobService.JobsChanged -= OnBackgroundJobServiceJobsChanged;
        _backgroundJobService.Sources.Catalog.Changed -= OnBackgroundJobServiceJobsChanged;
        if (_contextCuratorService is not null)
            _contextCuratorService.Changed -= OnContextCuratorChanged;
        _copilotService.ModelCatalogChanged -= OnModelCatalogChanged;
        _copilotService.PluginsChanged -= OnPluginsChanged;
        _copilotService.MarketplacesRefreshed -= OnMarketplacesRefreshed;
        _chatSessionStore.SurfaceFeatureManagementStateChanged -= OnChatFeatureManagementStateChanged;
        _chatSessionStore.SurfaceApprovalsRemembered -= OnChatApprovalsRemembered;
        _chatSessionStore.SurfaceChatChanged -= OnSurfaceChatChanged;
        _chatOrchestrationService.ChatsChanged -= OnOrchestrationChatsChanged;
        if (_chatOrchestrationService.DeleteLocalChat == DeleteChatKeepingWorktreeAsync)
            _chatOrchestrationService.DeleteLocalChat = null;
        if (_ownsBackgroundJobService)
            _backgroundJobService.Dispose();
        LoginVM.CancelSignIn();
        DetachChatViewModel(ChatVM);
        if (!_isLocalChatCovered)
            ChatVM.RemoveDisplayHost();
        DisposeHub();
        _chatSessionStore.Release(ChatVM);
        if (_ownsChatSessionStore)
            _chatSessionStore.Dispose();
        UnsubscribeChatRunningState();
        foreach (var repairChat in _mcpRepairChats.Keys)
            repairChat.PropertyChanged -= OnMcpRepairChatChanged;
        _mcpRepairChats.Clear();
        if (_ownsChatSurfaceRegistry)
            _chatSurfaceRegistry.Dispose();
        _dataStore.ChatTagCatalogChanged -= OnFilterTagsChanged;
        ChatTagsVM.Dispose();
        _chatSessionStore.SettingsWindows.Remove(SettingsVM);
        SettingsVM.Dispose();
        MyLumi?.Dispose();
        _ = _settingsBrowserService.DisposeAsync();
    }

    private async Task RefreshCopilotStateAsync(bool refreshAuthStatus)
    {
        if (_isRefreshingCopilotState)
            return;

        try
        {
            _isRefreshingCopilotState = true;
            IsConnecting = true;
            ConnectionStatus = Loc.Status_Connecting;

            if (!_copilotService.IsConnected)
                await _copilotService.ConnectAsync();

            if (refreshAuthStatus)
                await SettingsVM.RefreshAuthStatusAsync();

            _wasExternalOnly = _copilotService.IsExternalOnly;
            if (_wasExternalOnly)
            {
                if (_isDisposed)
                    return;
                InjectByokModels();
                if (!AgentRuntimeRegistry.IsAgentModel(ChatVM.SelectedModel)
                    && (ChatVM.CurrentChat is null || ChatVM.CurrentChat.Messages.Count == 0))
                    ChatVM.RestoreDefaultModelSelection();
                IsConnected = true;
                ConnectionStatus = Loc.Status_Connected;
                RefreshCapabilitiesAfterConnection();
                return;
            }

            var catalog = await _copilotService.GetModelCatalogAsync();

            if (_isDisposed)
                return;

            IsConnected = true;
            ConnectionStatus = Loc.Status_Connected;

            ApplyModelCatalog(catalog, resetSurfaceSelections: true);

            // Refresh account quota in background
            _ = ChatVM.RefreshQuotaAsync();

            // The runtime is now available, so start one new capability generation and refresh every
            // surface against it.
            RefreshCapabilitiesAfterConnection();
        }
        catch (Exception ex)
        {
            ConnectionStatus = string.Format(Loc.Status_ConnectionFailed, ex.Message);
            IsConnected = false;
            // Even when GitHub's catalog is unavailable, BYOK picks must remain in the picker.
            InjectByokModels();
        }
        finally
        {
            IsConnecting = false;
            _isRefreshingCopilotState = false;
        }
    }

    /// <summary>
    /// Pushes a model catalog into every chat surface and Settings.
    /// </summary>
    /// <param name="resetSurfaceSelections">
    /// True on (re)connect to apply the default to surfaces without a saved chat selection.
    /// </param>
    private void ApplyModelCatalog(
        ModelCatalogSnapshot catalog,
        bool resetSurfaceSelections)
    {
        var models = catalog.Models.ToList();
        var contextWindowCatalog = catalog.ContextWindows;
        var longContextModelIds = contextWindowCatalog.LongContextModelIds;
        var modelIds = models
            .Select(m => m.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Concat(ByokConfigHelper.GetValidModels(_dataStore.Data.Settings)
                .Select(ByokConfigHelper.BuildModelToken))
            .ToList();
        // An agent draft is deliberately absent from this catalog and says nothing about
        // whether the user has a valid default for Copilot and their own endpoints.
        var selected = AgentRuntimeRegistry.IsAgentModel(ChatVM.SelectedModel)
            ? SettingsVM.PreferredModel : ChatVM.SelectedModel;
        var isCleanState = string.IsNullOrWhiteSpace(selected)
            || !modelIds.Contains(selected);
        if (isCleanState)
            selected = ResolveFallbackModel(modelIds);

        _chatSessionStore.ApplyToSurfaces(surface =>
        {
            surface.UpdateModelCapabilities(models, longContextModelIds, contextWindowCatalog.Limits,
                defaultAutoTier: catalog.DefaultAutoTier, accounts: catalog.Accounts, defaultAccountId: catalog.DefaultAccountId);
            surface.ApplyAvailableModels(modelIds, selected, resetSurfaceSelections);
        });

        SettingsVM.UpdateModelCapabilities(models, longContextModelIds, defaultAutoTier: catalog.DefaultAutoTier,
            accounts: catalog.Accounts, defaultAccountId: catalog.DefaultAccountId);
        SettingsVM.UpdateAvailableModels(modelIds);
        if (isCleanState && selected is not null && !CopilotAccountSelection.IsQualified(SettingsVM.PreferredModel)
            && (_dataStore.Data.Settings.CopilotPrimaryAccount is null || string.IsNullOrWhiteSpace(SettingsVM.PreferredModel)))
            SettingsVM.PreferredModel = selected;

        InjectByokModels();
    }

    /// <summary>
    /// Applies a catalog the Copilot service refreshed on demand (e.g. when the user opened the model
    /// picker) after a new model appeared. Only fires when the catalog actually changed, so this
    /// never disturbs the UI on a no-op refresh.
    /// </summary>
    private void OnModelCatalogChanged(ModelCatalogSnapshot snapshot)
    {
        var connectionGeneration = _copilotService.ConnectionGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed || _isRefreshingCopilotState || !_copilotService.IsConnected
                || connectionGeneration != _copilotService.ConnectionGeneration)
                return;

            ApplyModelCatalog(snapshot, resetSurfaceSelections: false);

            // An initial catalog timeout can leave the UI disconnected while the CLI still works.
            // A successful refresh recovers that state without reconnecting or resetting chat choices.
            if (!IsConnected)
            {
                IsConnected = true;
                ConnectionStatus = Loc.Status_Connected;
                RefreshCapabilitiesAfterConnection();
            }
        });
    }

    /// <summary>
    /// Re-injects BYOK picker tokens into all chat surfaces and the Settings picker, then clears
    /// stale selections that point to deleted/invalid entries.
    /// </summary>
    private void InjectByokModels()
    {
        var settings = _dataStore.Data.Settings;
        var useByokOnly = settings.UseBYOKOnly;
        var validModels = ByokConfigHelper.GetValidModels(settings);
        var tokens = validModels
            .Select(ByokConfigHelper.BuildModelToken)
            .ToList();
        var byokModelCatalog = validModels
            .Select(model =>
            {
                var supportedEfforts = model.SupportsReasoningEffort
                    ? (model.SupportedReasoningEfforts ?? [])
                        .Where(static effort => !string.IsNullOrWhiteSpace(effort))
                        .Select(static effort => effort.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList()
                    : [];
                var defaultEffort = supportedEfforts.FirstOrDefault(effort =>
                    string.Equals(effort, model.DefaultReasoningEffort?.Trim(), StringComparison.OrdinalIgnoreCase));

                var info = new ModelInfo
                {
                    Id = ByokConfigHelper.BuildModelToken(model),
                    Name = model.DisplayName,
                    SupportedReasoningEfforts = supportedEfforts,
                    DefaultReasoningEffort = defaultEffort,
                };
                if (model.DefaultContextWindowTokens is > 0 || model.SupportsVision == true)
                    info.Capabilities = new Microsoft.Copilot.Rpc.ModelCapabilities
                    {
                        Supports = model.SupportsVision == true
                            ? new Microsoft.Copilot.Rpc.ModelCapabilitiesSupports { Vision = true }
                            : null,
                        Limits = model.DefaultContextWindowTokens is > 0
                            ? new Microsoft.Copilot.Rpc.ModelCapabilitiesLimits
                            {
                                MaxContextWindowTokens = model.DefaultContextWindowTokens.Value
                            }
                            : null
                    };
                return info;
            })
            .ToList();
        var byokLongContextModelIds = validModels
            .Where(static model => model.LongContextWindowTokens is > 0)
            .Select(ByokConfigHelper.BuildModelToken)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byokContextWindowLimits = validModels
            .Where(static model => model.DefaultContextWindowTokens is > 0 || model.LongContextWindowTokens is > 0)
            .ToDictionary(
                ByokConfigHelper.BuildModelToken,
                static model => new ModelContextWindowLimits(
                    model.DefaultContextWindowTokens is > 0 ? model.DefaultContextWindowTokens.Value : 0,
                    model.LongContextWindowTokens is > 0 ? model.LongContextWindowTokens.Value : null),
                StringComparer.OrdinalIgnoreCase);

        // Rebuild the display cache (idempotent — adds, replaces, and prunes missing entries).
        var newCacheEntries = validModels.ToDictionary(
            ByokConfigHelper.BuildModelToken,
            model => ModelOptionCatalog.GetByokDisplayName(model,
                settings.ByokEndpoints.FirstOrDefault(endpoint => endpoint.Id == model.EndpointId)),
            StringComparer.Ordinal);
        // Replace cache contents: remove stale entries that are no longer valid.
        foreach (var existing in _byokDisplayCache.Keys.ToList())
        {
            if (!newCacheEntries.ContainsKey(existing))
                _byokDisplayCache.TryRemove(existing, out _);
        }
        foreach (var kv in newCacheEntries)
            _byokDisplayCache[kv.Key] = kv.Value;

        // 1. Chat surfaces — refresh BYOK tokens. Copilot (non-BYOK) models are ALWAYS kept
        //    visible in the picker, even when UseBYOKOnly is enabled. The send guard blocks
        //    non-BYOK requests at send time rather than hiding the models or overwriting the
        //    user's selection.
        _chatSessionStore.ApplyToSurfaces(surface =>
        {
            // Drop stale BYOK tokens (no longer in the valid set). Non-BYOK entries are always kept.
            for (var i = surface.AvailableModels.Count - 1; i >= 0; i--)
            {
                var model = surface.AvailableModels[i];
                if (ByokConfigHelper.IsByokModel(model) && !tokens.Contains(model))
                    surface.AvailableModels.RemoveAt(i);
            }

            foreach (var t in tokens)
                if (!surface.AvailableModels.Contains(t))
                    surface.AvailableModels.Add(t);

            surface.UpdateModelCapabilities(
                byokModelCatalog,
                longContextModelIds: byokLongContextModelIds,
                contextWindowLimits: byokContextWindowLimits,
                merge: true);

            // Only fix stale/invalid selections — never overwrite a valid non-BYOK pick.
            // BYOK Only blocks at send time; the user keeps their current model visible.
            var currentSelection = surface.SelectedModel;
            if (ByokConfigHelper.IsByokModel(currentSelection) && !tokens.Contains(currentSelection!))
            {
                // Stale BYOK token (deleted model/endpoint) → fall back.
                surface.SelectedModel = useByokOnly
                    ? ResolveByokFallbackModel(tokens)
                    : ResolveFallbackModel(surface.AvailableModels);
            }
            else if (string.IsNullOrWhiteSpace(currentSelection) && useByokOnly && tokens.Count > 0)
            {
                // No selection at all under BYOK Only → pick the first BYOK model as a working default.
                surface.SelectedModel = ResolveByokFallbackModel(tokens);
            }
        });

        // 2. Settings VM — always show all models (Copilot + BYOK). BYOK Only blocks at send
        //    time; it does not hide Copilot models from the picker or force a BYOK selection.
        var combined = SettingsVM.AvailableModels
            .Where(m => !ByokConfigHelper.IsByokModel(m))
            .Concat(tokens)
            .ToList();

        // Only fix a stale/invalid PreferredModel — don't force a non-BYOK selection to BYOK.
        if (ByokConfigHelper.IsByokModel(SettingsVM.PreferredModel)
            && !tokens.Contains(SettingsVM.PreferredModel!))
        {
            SettingsVM.PreferredModel = ResolveFallbackModel(combined) ?? "";
        }
        SettingsVM.UpdateAvailableModels(combined);
        SettingsVM.UpdateModelCapabilities(byokModelCatalog, byokLongContextModelIds, merge: true);

        // 3. Clean up stale LastModelUsed references in chat history.
        CleanupStaleByokLastModels(tokens);
    }

    /// <summary>
    /// Resets each chat's <c>LastModelUsed</c> to <c>null</c> when it points to a BYOK token that
    /// is no longer valid. The chat falls back to the current <c>PreferredModel</c> on next open.
    /// </summary>
    private void CleanupStaleByokLastModels(IReadOnlyList<string> validTokens)
    {
        var validSet = new HashSet<string>(validTokens, StringComparer.Ordinal);
        var changed = false;
        foreach (var chat in _dataStore.Data.Chats)
        {
            if (!string.IsNullOrWhiteSpace(chat.LastModelUsed)
                && ByokConfigHelper.IsByokModel(chat.LastModelUsed)
                && !validSet.Contains(chat.LastModelUsed))
            {
                chat.LastModelUsed = null;
                _dataStore.MarkChatChanged(chat);
                changed = true;
            }
        }
        if (changed)
            _ = _dataStore.SaveAsync();
    }

    /// <summary>
    /// Picks a sensible non-BYOK fallback from <paramref name="availableModels"/>. Never returns a
    /// stale BYOK token — the BYOK layer must fail loudly rather than silently fall back to
    /// Copilot.
    /// </summary>
    private static string? ResolveFallbackModel(IReadOnlyList<string> availableModels)
    {
        var nonByok = availableModels.Where(m => !ByokConfigHelper.IsByokModel(m)).ToList();
        var ambient = nonByok.Where(model => !CopilotAccountSelection.IsQualified(model)).ToArray();
        return ambient.Length > 0
            ? ChatViewModel.PickBestModel(ambient)
            : nonByok.FirstOrDefault();
    }

    private static string? ResolveByokFallbackModel(IReadOnlyList<string> byokTokens)
        => byokTokens.FirstOrDefault();

    private void LoadProjects()
    {
        Projects.Clear();
        foreach (var p in _dataStore.Data.Projects.OrderBy(p => p.Name))
            Projects.Add(p);
    }

    /// <summary>
    /// An import can add skills, a Lumi and MCP servers in one step; refresh every chat surface the
    /// same way the individual editors do when they save one of those.
    /// </summary>
    private void OnCapabilitiesImported(ImportOutcome outcome)
    {
        _chatSessionStore.ApplyToSurfaces(surface =>
        {
            if (outcome.AddedSkills.Count > 0)
                surface.InvalidateSystemPromptSession();
            if (outcome.AddedLumi is not null)
                surface.InvalidateAgentSession();
            surface.RefreshComposerCatalogs();
        });

        if (outcome.AddedMcpServers.Count > 0)
            _chatSessionStore.ApplyMcpConfigurationChange();

        // An offer for what is on the clipboard is stale now: it was just imported, or passed over.
        NoticeVM.HideOffer();
        RefreshFeatureManagementUi();
    }

    private void OpenImportedCapability(SharedCapabilityKind kind, Guid id)
    {
        switch (kind)
        {
            case SharedCapabilityKind.Skill when _dataStore.Data.Skills.FirstOrDefault(skill => skill.Id == id) is { } skill:
                SelectedNavIndex = 3;
                if (!SkillsVM.Skills.Contains(skill))
                    SkillsVM.SearchQuery = "";
                SkillsVM.SelectedSkill = skill;
                break;

            case SharedCapabilityKind.McpServer when _dataStore.Data.McpServers.FirstOrDefault(server => server.Id == id) is { } server:
                SelectedNavIndex = 6;
                if (!McpServersVM.Servers.Contains(server))
                    McpServersVM.SearchQuery = "";
                McpServersVM.SelectedServer = server;
                break;
        }
    }

    private async Task CopyForChatAsync(Task<CapabilityPack?> copy)
    {
        if (await copy is not { } pack)
            return;

        NoticeVM.ShowCopied(CapabilityCardViewModel.ForPack(pack, ""));
    }

    private void StartChatWithImportedLumi(Guid agentId)
    {
        if (_dataStore.Data.Agents.FirstOrDefault(agent => agent.Id == agentId) is not { } agent)
            return;

        OpenNewChat(restoreDraftProject: false);
        ChatVM.SelectedSdkAgentName = null;
        ChatVM.SetActiveAgent(agent);
    }

    private void StartChatWithSharedPrompt(PromptUseRequest request)
    {
        ClearMainChatSurface(restoreDraftProject: false);
        ChatVM.PromptText = request.Text;
        foreach (var path in request.Attachments)
            ChatVM.AddAttachment(path);
        SelectedNavIndex = 0;
        NoticeVM.HideOffer();
    }

    /// <summary>"Fix with Lumi" chats this window opened, with the chat and connector each one repairs.</summary>
    private readonly Dictionary<Chat, (Guid? SourceChatId, string ConnectorName)> _mcpRepairChats = [];

    /// <summary>
    /// Opens a new chat that asks Lumi to fix a connector and sends the request, with the full report
    /// attached. A repair of the same connector that is still running is opened instead of a second one.
    /// </summary>
    internal async Task StartMcpRepairChatAsync(McpRepairRequest request)
    {
        var running = _mcpRepairChats.FirstOrDefault(pair =>
            pair.Key.IsRunning
            && pair.Value.SourceChatId == request.SourceChatId
            && string.Equals(pair.Value.ConnectorName, request.ConnectorName, StringComparison.OrdinalIgnoreCase)
            && _dataStore.Data.Chats.Contains(pair.Key)).Key;
        if (running is not null)
        {
            await LoadChatAndShowAsync(running);
            return;
        }

        var chat = request.Chat;
        var reportDirectory = Path.Combine(DataStore.AppDirectory, "diagnostics", chat.Id.ToString("N"));
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, request.ReportFileName);
        await File.WriteAllTextAsync(reportPath, request.ReportContent);

        _dataStore.Data.Chats.Add(chat);
        _dataStore.MarkChatChanged(chat);
        await _dataStore.SaveChatAsync(chat);
        await _dataStore.SaveAsync();
        RefreshChatList();
        ProjectsVM.RefreshSelectedProjectChats();

        if (!await LoadChatAndShowAsync(chat) || ChatVM.CurrentChat?.Id != chat.Id)
            throw new InvalidOperationException(Loc.Connector_RepairStartFailed);

        _mcpRepairChats[chat] = (request.SourceChatId, request.ConnectorName);
        chat.PropertyChanged += OnMcpRepairChatChanged;

        var repairSurface = ChatVM;
        repairSurface.AddAttachment(reportPath);
        repairSurface.SetComposerDraft(request.Message);
        await repairSurface.SendMessageCommand.ExecuteAsync(null);
    }

    /// <summary>When a repair turn ends, the original chat reconnects the connector with its next message.</summary>
    private void OnMcpRepairChatChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isDisposed
            || e.PropertyName != nameof(Chat.IsRunning)
            || sender is not Chat { IsRunning: false } chat
            || !_mcpRepairChats.TryGetValue(chat, out var repair)
            || repair.SourceChatId is not Guid sourceChatId)
            return;

        _chatSessionStore.ApplyToSurfaces(surface => surface.RetryMcpConnectorAfterRepair(sourceChatId, repair.ConnectorName));
    }

    private void OpenLumiPage(Guid agentId)
    {
        SelectedNavIndex = 4;
        AgentsVM.OpenById(agentId);
    }

    /// <summary>"New chat" on a project: the draft joins it without narrowing All projects.</summary>
    private void StartChatInProject(Project project)
    {
        OpenNewChat(restoreDraftProject: true);
        SetStarterProject(project.Id);
    }

    private void SetStarterProject(Guid projectId)
    {
        if (IsOutsideProjectFilter(projectId))
            SelectedProjectFilter = projectId;
        else if (ChatVM.GetCurrentProject()?.Id != projectId)
            SetDraftChatProjectContext(projectId);
    }

    private void RefreshFeatureManagementUi(bool refreshJobs = true, bool preserveJobsEditor = false)
    {
        LoadProjects();
        if (refreshJobs)
            JobsVM.RefreshFromStore(preserveJobsEditor);
        SourcesVM.Refresh();
        ProjectsVM.RefreshFromStore();
        SkillsVM.RefreshFromStore();
        AgentsVM.RefreshFromStore();
        MemoriesVM.RefreshFromStore();
        McpServersVM.RefreshFromStore();
        DiscoverVM.RefreshAddedServers();
        if (IsCustomizeOpen)
            ApplyExternalCapabilities();

        if (SelectedProjectFilter.HasValue
            && !_dataStore.Data.Projects.Any(project => project.Id == SelectedProjectFilter.Value))
            SelectedProjectFilter = null;

        RefreshChatList();
        RefreshProjectRunningState();
        _chatSessionStore.ApplyToSurfaces(static surface => surface.RefreshWorkspaceJobs());
        NotifyRunningJobs();
    }

    private void SubscribeChatRunningState()
    {
        var currentChats = _dataStore.Data.Chats.ToHashSet();
        foreach (var chat in _runningStateSubscriptions.Where(chat => !currentChats.Contains(chat)).ToList())
        {
            chat.PropertyChanged -= OnChatRunningChanged;
            _runningStateSubscriptions.Remove(chat);
        }

        foreach (var chat in _dataStore.Data.Chats)
        {
            if (_runningStateSubscriptions.Add(chat))
                chat.PropertyChanged += OnChatRunningChanged;
        }
        RefreshChatPauseCommands();
    }

    private void UnsubscribeChatRunningState()
    {
        foreach (var chat in _runningStateSubscriptions)
            chat.PropertyChanged -= OnChatRunningChanged;

        _runningStateSubscriptions.Clear();
    }


    private void OnBackgroundJobServiceJobsChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed)
                RefreshFeatureManagementUi(preserveJobsEditor: true);
        });
    }

    /// <summary>
    /// The daily context curator started or finished a review, or changed a brief or memories: the Memories page
    /// shows the new state.
    /// </summary>
    private void OnContextCuratorChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed)
                return;
            MemoriesVM.RefreshFromStore();
            ProjectsVM.RefreshBriefFacts();
        });
    }

    /// <summary>
    /// Refreshes sidebar rows and project state after managed chat changes without resetting pagination.
    /// </summary>
    private void OnOrchestrationChatsChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed)
                return;
            RefreshLoadedChatList();
            ProjectsVM.RefreshSelectedProjectChats();
            RefreshProjectRunningState();
        });
    }

    private void OnChatRunningChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isDisposed)
            return;

        if (e.PropertyName == nameof(Chat.IsArchived))
        {
            QueueChatFilterRefresh();
            return;
        }

        if (e.PropertyName is nameof(Chat.ListState) or nameof(Chat.TagId))
        {
            if (e.PropertyName == nameof(Chat.TagId) ? ChatFilter.HasTags
                : ChatFilter.Status.HasValue || ChatListGroupByStatus)
                QueueChatFilterRefresh();
            ChatFilterCountsChanged?.Invoke();
            return;
        }

        // A family folded, unfolded, gained or lost a sub-chat, possibly from another window: lay the list out again.
        if (e.PropertyName is nameof(Chat.IsSubChatsFolded) or nameof(Chat.ParentChatId))
        {
            RebuildChatGroups();
            // Phones lay families out themselves, from the rows they are sent.
            if (e.PropertyName is nameof(Chat.ParentChatId) && sender is Chat moved)
                ChatActivityOrReadStateChanged?.Invoke(moved.Id);
            return;
        }

        if (e.PropertyName is nameof(Chat.IsRunning) or nameof(Chat.IsPaused))
            RefreshProjectRunningState();
        else if (e.PropertyName is nameof(Chat.HasUnreadMessages) or nameof(Chat.Title))
            RefreshUnreadState();
        else if (e.PropertyName is not (nameof(Chat.IsSessionActive)
            or nameof(Chat.IsPaused) or nameof(Chat.IsPausePending)
            // What a chat waits on the user for shows on paired phones' chat lists too.
            or nameof(Chat.IsAwaitingInput) or nameof(Chat.IsAwaitingApproval) or nameof(Chat.ReplyAwaitsInput)))
            return;

        if (e.PropertyName is nameof(Chat.IsRunning) or nameof(Chat.IsSessionActive) or nameof(Chat.IsPaused))
            RefreshChatPauseCommands();
        if (sender is Chat chat)
        {
            if (_dataStore.FindChat(chat.ParentChatId) is { IsSubChatsExpanded: false } foldedParent)
                foldedParent.CollapsedSubChatState = FoldedSubChatState(_dataStore.GetSubChats(foldedParent.Id));
            ChatActivityOrReadStateChanged?.Invoke(chat.Id);
        }
    }

    private static ChatListState FoldedSubChatState(IEnumerable<Chat> subChats) =>
        Lumi.UI.ChatStates.OfFolded(subChats.Select(static subChat => subChat.ListState));

    /// <summary>A chat's row changed in place: its activity or read state, or the family it belongs to.</summary>
    public event Action<Guid>? ChatActivityOrReadStateChanged;

    /// <summary>Recalculates IsRunning for all projects based on current chat states.</summary>
    public void RefreshProjectRunningState()
    {
        var chats = _dataStore.Data.Chats;
        foreach (var project in Projects)
            project.IsRunning = chats.Any(c => c.ProjectId == project.Id && c.ShowRunningIndicator);

        ProjectRunningStateChanged?.Invoke();
    }

    /// <summary>Fired when any project's IsRunning state may have changed.</summary>
    public event Action? ProjectRunningStateChanged;

    public event Action<Guid, string>? ChatTitleChanged;
    public event Action<DetachedChatWindowRequest>? OpenChatWindowRequested;
    public event Func<Chat, bool>? DetachedChatFocusRequested;
    public event Action<Guid?>? ChatSelectionSyncRequested;
    public event Action<Guid>? ChatDeleted;

    public void RefreshChatList()
    {
        _chatLoadLimit = ChatPageSize;
        _archivedChatLoadLimit = ChatPageSize;
        RefreshLoadedChatList();
    }

    private void RefreshLoadedChatList()
    {
        SubscribeChatRunningState();
        RebuildChatGroups();
        RefreshUnreadState();
    }

    public void LoadMoreChats()
    {
        if (!HasMoreChats) return;
        _chatLoadLimit += ChatPageSize;
        RebuildChatGroups();
    }

    private ChatFamilies SidebarFamilies(Guid? projectId, bool archived = false) =>
        new(_dataStore.Data.Chats.Where(chat => !chat.IsCompanion
            && chat.IsArchived == archived
            && (projectId is null || chat.ProjectId == projectId)).ToList());

    internal static IEnumerable<Chat> OrderedParents(
        ChatFamilies families, ChatListFilter filter, bool groupByStatus, Guid? retained = null)
    {
        if (filter == default && !groupByStatus)
            return families.Roots.OrderByDescending(PinRank).ThenByDescending(families.LatestActivity);

        return families.Roots.Select(root => (Root: root, Status: FamilyStatus(families, root, filter, retained)))
            .Where(family => family.Status is not null)
            .OrderByDescending(family => PinRank(family.Root))
            .ThenBy(family => groupByStatus && !family.Root.IsPinned ? family.Status : null)
            .ThenByDescending(family => families.LatestActivity(family.Root))
            .Select(family => family.Root);

        // The phone also receives My Lumi, ahead of every pinned family.
        static int PinRank(Chat chat) => chat.IsCompanion ? 2 : chat.IsPinned ? 1 : 0;
    }

    private void RebuildChatGroups()
    {
        MyLumi?.Refresh();
        var families = SidebarFamilies(SelectedProjectFilter);
        var orderedParents = OrderedParents(families, ChatFilter, ChatListGroupByStatus, _retainedStatusMatch)
            .Take(_chatLoadLimit + 1).ToList();
        HasMoreChats = orderedParents.Count > _chatLoadLimit;
        if (HasMoreChats)
            orderedParents.RemoveAt(_chatLoadLimit);

        var archivedFamilies = SidebarFamilies(SelectedProjectFilter, archived: true);
        var matchingArchivedParents = OrderedParents(archivedFamilies, ChatFilter,
            ChatListGroupByStatus, _retainedStatusMatch).Take(_archivedChatLoadLimit + 1).ToList();
        HasArchivedChats = matchingArchivedParents.Count > 0;
        HasMoreArchivedChats = IsArchiveExpanded && matchingArchivedParents.Count > _archivedChatLoadLimit;
        var archivedParents = IsArchiveExpanded
            ? matchingArchivedParents.Take(_archivedChatLoadLimit).ToList()
            : [];

        // A project's name is already in the heading when the list is scoped to it.
        var showProjects = !SelectedProjectFilter.HasValue;
        foreach (var parent in orderedParents.Concat(archivedParents))
        {
            ChatTagsVM.ResolveTag(parent);
            var name = showProjects ? GetProjectName(parent.ProjectId) : null;
            parent.ProjectBadgeText = name;
            parent.ShowProjectBadge = name is not null;
            parent.IsLastSubChat = false;

            var children = (parent.IsArchived ? archivedFamilies : families).SubChatsOf(parent);
            if (children.Count > 0)
            {
                parent.SubChatCount = children.Count;
                parent.CollapsedSubChatState = parent.IsSubChatsExpanded ? ChatListState.Idle : FoldedSubChatState(children);

                for (var i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    ChatTagsVM.ResolveTag(child);
                    child.ProjectBadgeText = null;
                    child.ShowProjectBadge = false;
                    child.SubChatCount = 0;
                    child.CollapsedSubChatState = ChatListState.Idle;
                    child.IsLastSubChat = i == children.Count - 1;
                }
            }
            else
            {
                parent.SubChatCount = 0;
                parent.CollapsedSubChatState = ChatListState.Idle;
            }
        }

        var rowsChanged = SynchronizeChatGroups(ChatGroups, families, orderedParents);
        rowsChanged |= SynchronizeChatGroups(ArchivedChatGroups, archivedFamilies, archivedParents);
        UpdateActiveSubChatParent();
        OnPropertyChanged(nameof(ShowChatFilterEmpty));
        ChatFilterCountsChanged?.Invoke();
        // Retained groups can change their rows without an outer collection notification.
        if (rowsChanged)
            ChatSelectionSyncRequested?.Invoke(ActiveChatId);
    }

    private bool SynchronizeChatGroups(ObservableCollection<ChatGroup> target, ChatFamilies families,
        IReadOnlyList<Chat> orderedParents)
    {
        var groups = new List<ChatGroup>(5);
        var rowsChanged = false;
        foreach (var (label, status, items) in GroupFamilies(families, orderedParents, ChatFilter, _retainedStatusMatch))
        {
            if (items.Count == 0)
                continue;

            var group = target.FirstOrDefault(candidate => candidate.Label == label)
                ?? new ChatGroup { Label = label, HasHeading = !items[0].IsPinned };
            group.Status = status;
            rowsChanged |= SynchronizeCollection(group.Chats, items);
            groups.Add(group);
        }
        return SynchronizeCollection(target, groups) || rowsChanged;
    }

    // A preview uses the same family ordering and folds, without setting any presentation state on a chat.
    private IEnumerable<(string Label, ChatFilterStatus? Status, List<Chat> Chats)> GroupFamilies(
        ChatFamilies families, IEnumerable<Chat> orderedParents, ChatListFilter filter, Guid? retained = null)
    {
        var now = DateTimeOffset.Now;
        var today = now.Date;
        var yesterday = today.AddDays(-1);
        var weekAgo = today.AddDays(-7);

        var groups = new List<Chat>[] { [], [], [], [], [] };

        foreach (var parent in orderedParents)
        {
            var index = 0;
            if (!parent.IsPinned)
            {
                if (ChatListGroupByStatus)
                    index = 1 + (int)FamilyStatus(families, parent, filter, retained)!.Value;
                else
                {
                    var date = families.LatestActivity(parent).Date;
                    index = date == today ? 1 : date == yesterday ? 2 : date < yesterday && date >= weekAgo ? 3 : 4;
                }
            }

            var bucket = groups[index];
            bucket.Add(parent);
            if (!parent.IsSubChatsFolded)
                bucket.AddRange(families.SubChatsOf(parent));
        }

        yield return (Loc.ChatGroup_Pinned, null, groups[0]);
        if (ChatListGroupByStatus)
        {
            foreach (var status in Enum.GetValues<ChatFilterStatus>())
                yield return (ChatListFilter.Label(status), status, groups[1 + (int)status]);
        }
        else
        {
            yield return (Loc.ChatGroup_Today, null, groups[1]);
            yield return (Loc.ChatGroup_Yesterday, null, groups[2]);
            yield return (Loc.ChatGroup_Previous7Days, null, groups[3]);
            yield return (Loc.ChatGroup_Older, null, groups[4]);
        }
    }

    private static bool SynchronizeCollection<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
        where T : class
    {
        if (target.SequenceEqual(desired))
            return false;

        var retained = desired.ToHashSet();
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!retained.Contains(target[i]))
                target.RemoveAt(i);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i]))
                continue;

            var existingIndex = target.IndexOf(desired[i]);
            if (existingIndex >= 0)
                target.Move(existingIndex, i);
            else
                target.Insert(i, desired[i]);
        }
        return true;
    }

    private void OnChatTitleChanged(Guid chatId, string newTitle)
    {
        // Update in-place without rebuilding the entire list
        ChatTitleChanged?.Invoke(chatId, newTitle);
    }

    private void SetDraftChatProjectContext(Guid? projectId)
    {
        ChatSessionStore.SetDraftProjectContext(ChatVM, projectId);
    }

    private void ApplyFilterToCurrentChat()
    {
        ChatVM.ActiveProjectFilterId = SelectedProjectFilter;
        if (ChatVM.CurrentChat is null)
            SetDraftChatProjectContext(SelectedProjectFilter);
    }

    /// <summary>
    /// An empty chat owned by an integration or belonging to a family is already a distinct
    /// conversation. New Chat must not reuse it as the user's private draft.
    /// </summary>
    private bool IsDraftOpen => ChatVM.CurrentChat is not { } chat
        || chat is { LocalApiKeyId: null, ParentChatId: null, Messages.Count: 0 }
            && _dataStore.GetSubChats(chat.Id).Count == 0;

    private async Task<bool> LoadChatAndShowAsync(Chat chat)
    {
        RevealArchivedChat(chat);
        // An opened sub-chat shows under its parent, so a folded family unfolds.
        if (_dataStore.FindChat(chat.ParentChatId) is { } parent)
            parent.IsSubChatsFolded = false;

        if (TryFocusDetachedChat(chat))
        {
            ChatVM.ActiveProjectFilterId = SelectedProjectFilter;
            return true;
        }

        var visibleSurface = ChatVM;
        var shouldBridgeLoading = visibleSurface.CurrentChat?.Id != chat.Id;
        if (shouldBridgeLoading)
            visibleSurface.IsLoadingChat = true;

        try
        {
            var surface = await AcquireChatSurfaceAsync(chat);

            // Cached chat surfaces can be acquired synchronously. Yield one render turn before swapping
            // the transcript so selection and other composition animations are committed to the render
            // thread instead of waiting behind a potentially expensive cached transcript realization.
            if (shouldBridgeLoading)
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);

            if (shouldBridgeLoading && !ReferenceEquals(visibleSurface, surface))
                visibleSurface.IsLoadingChat = false;

            ShowChatSurface(surface);
            if (ChatVM.CurrentChat?.Id != chat.Id)
                return false;
        }
        catch (Exception ex) when (DataStore.IsDamage(ex))
        {
            // The next start repairs the database; until then this chat stays closed instead of crashing Lumi.
            if (shouldBridgeLoading)
                visibleSurface.IsLoadingChat = false;
            NotificationService.Show(Loc.Recovery_UnreadableChatTitle, Loc.Recovery_UnreadableChatBody);
            ChatSelectionSyncRequested?.Invoke(ActiveChatId);
            return false;
        }
        catch
        {
            if (shouldBridgeLoading)
                visibleSurface.IsLoadingChat = false;
            throw;
        }

        SelectedNavIndex = 0;
        return true;
    }

    private bool TryFocusDetachedChat(Chat chat)
    {
        var handlers = DetachedChatFocusRequested;
        if (handlers is null)
            return false;

        foreach (Func<Chat, bool> handler in handlers.GetInvocationList())
        {
            if (handler(chat))
            {
                chat.HasUnreadMessages = false;
                SelectedNavIndex = 0;
                ChatSelectionSyncRequested?.Invoke(ActiveChatId);
                return true;
            }
        }

        return false;
    }

    private void ClearMainChatSurface(bool restoreDraftProject = true)
    {
        var projectId = SelectedProjectFilter;
        if (projectId is null && restoreDraftProject && _parkedNewChat?.ProjectId is { } parkedProjectId
            && _dataStore.Data.Projects.Any(project => project.Id == parkedProjectId))
            projectId = parkedProjectId;

        var surface = AcquireDraftChatSurface(projectId);
        if (_parkedNewChat is { } draft)
        {
            surface.PromptText = draft.Prompt;
            surface.SetDraftRunOptions(draft.RunOptions);
            // A fresh shared prompt or starter must never take the parked draft's files or chats.
            if (restoreDraftProject)
            {
                foreach (var path in draft.Attachments)
                    surface.AddAttachment(path);
                foreach (var chip in draft.Chats)
                    surface.ReferencedChatChips.Add(chip);
                if (draft.Agent is { } agent)
                    surface.ApplyModelSelection(agent.Model, agent.Effort);
            }
            _parkedNewChat = null;
        }
        ShowChatSurface(surface);
    }

    /// <summary>
    /// Follows a chat link from an answer: reveals the chat in this window (or focuses the window it is
    /// open in) and, for a message link, lands on that message. False when the chat no longer exists.
    /// </summary>
    public async Task<bool> OpenChatLinkAsync(Guid chatId, Guid? messageId)
    {
        var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
        if (chat is null || !await RevealChatAsync(chat))
            return false;

        if (messageId is { } id && _chatSurfaceRegistry.TryGetOwner(chatId, out var surface))
            surface.RequestMessageJump(id);
        return true;
    }

    public async Task<bool> OpenChatByIdAsync(Guid chatId)
    {
        var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
        if (chat is null)
            return false;

        try
        {
            return await LoadChatAndShowAsync(chat);
        }

        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task OpenJobTargetInBrowserAsync(Guid chatId, string url)
    {
        if (!await OpenChatByIdAsync(chatId) || !_chatSurfaceRegistry.TryGetOwner(chatId, out var surface))
            throw new InvalidOperationException(Loc.Get("Jobs_LinkedChatMissing"));

        var browser = surface.GetOrCreateBrowserService(chatId);
        surface.HasUsedBrowser = true;
        surface.RequestShowBrowser();
        await browser.ManageTabsAsync("new", url: url);
    }

    private async Task<bool> ApplyChatNavigationEntryAsync(ChatNavigationState entry)
    {
        var filterChanged = SelectedProjectFilter != entry.ProjectFilterId;
        var listChanged = ChatFilter != entry.Filter;
        SetChatFilter(entry.Filter);
        SelectedProjectFilter = entry.ProjectFilterId;
        if ((filterChanged || listChanged) && ActiveChatId == entry.ChatId)
        {
            if (filterChanged)
                ApplyFilterToCurrentChat();
            SelectedNavIndex = 0;
            return true;
        }

        if (entry.ChatId is not Guid chatId)
        {
            ClearMainChatSurface();
            SelectedNavIndex = 0;
            return true;
        }

        var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
        if (chat is null)
            return false;

        return await LoadChatAndShowAsync(chat);
    }

    [RelayCommand]
    private void NewChat()
    {
        // The button can be invoked without a pointer press, or after a reply arrived during the click.
        if (IsChatPageUncovered)
            ChatVM.CurrentChat?.AcknowledgeUnreadReply();
        OpenNewChat(restoreDraftProject: true);
    }

    private void OpenNewChat(bool restoreDraftProject)
    {
        if (restoreDraftProject && ChatVM.CurrentChat is null)
        {
            SelectedNavIndex = 0;
            return;
        }

        // Reuse an empty chat unless there's a separate draft to come back to.
        if (_parkedNewChat is null
            && ChatVM.CurrentChat is not null
            && IsDraftOpen
            && !ChatVM.OwnsAnyLiveChat())
        {
            // Still update the project assignment if a filter is active
            SetDraftChatProjectContext(SelectedProjectFilter);
            SelectedNavIndex = 0;
            return;
        }

        ClearMainChatSurface(restoreDraftProject);
        SelectedNavIndex = 0;
    }

    [RelayCommand]
    private void OpenNewWindow()
    {
        if (Avalonia.Application.Current is App app)
            app.OpenNewWindow();
    }

    [RelayCommand]
    private void OpenAgentDebugHarness()
    {
#if DEBUG
        if (Program.OpenAttentionFixture)
        {
            _ = OpenAttentionFixtureAsync();
            return;
        }
        if (Program.OpenInteractiveControlsFixture)
        {
            var fixtures = InteractiveControlsFixture.Create(_dataStore);
            ChatVM.LoadDebugTranscriptFixture(fixtures.First(chat => chat.Title == "UI Lab - Forms"));
            RefreshChatList();
        }
        else
            ChatVM.LoadDebugTranscriptFixture();
        SelectedNavIndex = 0;
#endif
    }

    [RelayCommand]
    private void OpenBackgroundShellHarness()
    {
#if DEBUG
        ChatVM.LoadDebugBackgroundShellFixture();
        SelectedNavIndex = 0;
#endif
    }

    [RelayCommand]
    private void DismissAgentDebugMap()
    {
        IsAgentDebugMapDismissed = true;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenChat(Chat chat)
    {
        try
        {
            await LoadChatAndShowAsync(chat);
        }
        catch (OperationCanceledException)
        {
            // A newer chat selection superseded this open request.
        }
    }

    [RelayCommand]
    private async Task DeleteChat(Chat chat)
    {
        if (IsDeleteFamilyReserved(chat))
            return;

        // If the chat (or any sub-chat deleted with it) has a worktree not shared with chats
        // outside this family, ask whether to clean up the worktree too.
        if (NeedsWorktreeDeleteConfirmation(chat))
        {
            _pendingDeleteChat = chat;
            _pendingDeleteSubChatCount = _dataStore.GetSubChats(chat.Id).Count;
            WorktreeDeleteMessage = FormatWorktreeDeleteMessage(chat);
            IsWorktreeDeleteDialogOpen = true;
            return;
        }

        if (NeedsSubChatDeleteConfirmation(chat))
        {
            _pendingDeleteChat = chat;
            _pendingDeleteSubChatCount = _dataStore.GetSubChats(chat.Id).Count;
            SubChatDeleteMessage = FormatSubChatDeleteMessage(chat);
            IsSubChatDeleteDialogOpen = true;
            return;
        }

        await PerformDeleteChatAsync(chat);
    }

    /// <summary>
    /// The family changed while its delete confirmation was open (a sub-chat started or left elsewhere): asks again,
    /// naming it as it is now, so a delete never takes more sub-chats than its confirmation named.
    /// </summary>
    private async Task<bool> AskAgainIfFamilyChangedAsync(Chat chat)
    {
        if (_dataStore.GetSubChats(chat.Id).Count == _pendingDeleteSubChatCount)
            return false;

        IsWorktreeDeleteDialogOpen = false;
        IsSubChatDeleteDialogOpen = false;
        await DeleteChat(chat);
        return true;
    }

    /// <summary>The chats deleting <paramref name="chat"/> removes: it and its sub-chats.</summary>
    private List<Chat> CollectDeleteFamily(Chat chat) => [chat, .. _dataStore.GetSubChats(chat.Id)];

    internal bool IsDeleteFamilyReserved(Chat chat)
        => CollectDeleteFamily(chat).Any(member => IsChatFirstTurnReserved(member.Id));

    /// <summary>Deleting a parent deletes its sub-chats too, which only a confirmation that names them may do.</summary>
    internal bool NeedsSubChatDeleteConfirmation(Chat chat) => _dataStore.GetSubChats(chat.Id).Count > 0;

    internal string FormatSubChatDeleteMessage(Chat chat)
    {
        var count = _dataStore.GetSubChats(chat.Id).Count;
        var title = string.IsNullOrWhiteSpace(chat.Title) ? Loc.Sidebar_NewChat : chat.Title;
        return count == 1
            ? string.Format(Loc.Culture, Loc.Dialog_DeleteSubChatsMessageSingle, title)
            : string.Format(Loc.Culture, Loc.Dialog_DeleteSubChatsMessagePlural, title, count);
    }

    internal string FormatWorktreeDeleteMessage(Chat chat)
        => _dataStore.GetSubChats(chat.Id).Count switch
        {
            0 => Loc.Dialog_DeleteWorktreeMessage,
            1 => Loc.Dialog_DeleteWorktreeWithSubChatsSingle,
            var count => string.Format(Loc.Culture, Loc.Dialog_DeleteWorktreeWithSubChatsPlural, count)
        };

    /// <summary>
    /// Deleting the chat can also remove the one worktree only its family uses, which the confirmation asks about
    /// ("the git worktree"). A family working in several keeps them: the question would not say what it removes.
    /// </summary>
    internal bool NeedsWorktreeDeleteConfirmation(Chat chat)
    {
        var family = CollectDeleteFamily(chat);
        var familyIds = family.Select(static member => member.Id).ToHashSet();
        return family
            .Select(static member => member.WorktreePath)
            .Where(worktree => worktree is { Length: > 0 }
                && Directory.Exists(worktree)
                && !IsWorktreeSharedOutsideSet(worktree, familyIds))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() == 1;
    }

    private bool IsWorktreeSharedOutsideSet(string worktreePath, HashSet<Guid> excludedChatIds)
        => _dataStore.Data.Chats.Any(other =>
            !excludedChatIds.Contains(other.Id)
            && string.Equals(other.WorktreePath, worktreePath, StringComparison.OrdinalIgnoreCase));

    // ── Delete confirmation dialogs (worktree & sub-chats) ──

    private Chat? _pendingDeleteChat;
    /// <summary>How many sub-chats the open delete confirmation named.</summary>
    private int _pendingDeleteSubChatCount;
    [ObservableProperty] private bool _isWorktreeDeleteDialogOpen;
    [ObservableProperty] private string _worktreeDeleteMessage = Loc.Dialog_DeleteWorktreeMessage;
    [ObservableProperty] private bool _isSubChatDeleteDialogOpen;
    [ObservableProperty] private string _subChatDeleteMessage = "";

    [RelayCommand]
    private async Task ConfirmDeleteWithWorktree()
    {
        if (_pendingDeleteChat is not null)
        {
            var chat = _pendingDeleteChat;
            if (IsDeleteFamilyReserved(chat) || await AskAgainIfFamilyChangedAsync(chat))
                return;

            _pendingDeleteChat = null;
            IsWorktreeDeleteDialogOpen = false;
            await DeleteChatWithWorktreeAsync(chat);
        }
    }

    internal async Task DeleteChatWithWorktreeAsync(Chat chat)
    {
        var worktreesToCheck = CollectDeleteFamily(chat)
            .Where(static member => member.WorktreePath is { Length: > 0 })
            .Select(member => (WorktreePath: member.WorktreePath!, ProjectDir: GetProjectDirForChat(member)))
            .DistinctBy(static entry => entry.WorktreePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!await PerformDeleteChatAsync(chat, awaitMcpProxyRelease: true))
            return;

        // Another window may have forked one of the chats while confirmation was open; only remove
        // worktrees that no remaining chat still references.
        foreach (var (wt, projectDir) in worktreesToCheck)
        {
            if (projectDir is not null && !IsWorktreeSharedOutsideSet(wt, []))
                await GitService.RemoveWorktreeAsync(projectDir, wt);
        }
    }

    [RelayCommand]
    private async Task ConfirmDeleteWithoutWorktree()
    {
        if (_pendingDeleteChat is not null)
        {
            var chat = _pendingDeleteChat;
            if (IsDeleteFamilyReserved(chat) || await AskAgainIfFamilyChangedAsync(chat))
                return;

            _pendingDeleteChat = null;
            IsWorktreeDeleteDialogOpen = false;
            await PerformDeleteChatAsync(chat);
        }
    }

    [RelayCommand]
    private void CancelDeleteWorktreeDialog()
    {
        _pendingDeleteChat = null;
        IsWorktreeDeleteDialogOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmDeleteSubChats()
    {
        if (_pendingDeleteChat is not null)
        {
            var chat = _pendingDeleteChat;
            if (IsDeleteFamilyReserved(chat) || await AskAgainIfFamilyChangedAsync(chat))
                return;

            _pendingDeleteChat = null;
            IsSubChatDeleteDialogOpen = false;
            await PerformDeleteChatAsync(chat);
        }
    }

    [RelayCommand]
    private void CancelDeleteSubChatsDialog()
    {
        _pendingDeleteChat = null;
        IsSubChatDeleteDialogOpen = false;
    }

    internal async Task<bool> DeleteChatKeepingWorktreeAsync(Chat chat)
    {
        if (!_dataStore.Data.Chats.Contains(chat) || IsDeleteFamilyReserved(chat))
            return false;

        return await PerformDeleteChatAsync(chat);
    }

    internal bool IsChatFirstTurnReserved(Guid chatId) =>
        _chatSessionStore
            .SnapshotSurfaces()
            .Any(surface => surface.IsExternalSendReserved(chatId));

    private async Task<bool> PerformDeleteChatAsync(Chat chat, bool awaitMcpProxyRelease = false)
    {
        if (!_dataStore.Data.Chats.Contains(chat))
            return false;

        var family = CollectDeleteFamily(chat);
        if (family.Any(member => IsChatFirstTurnReserved(member.Id)))
            return false;

        var familyIds = family.Select(static member => member.Id).ToHashSet();
        var deletedActiveChat = ChatVM.CurrentChat is { } current && familyIds.Contains(current.Id);
        var proxyReleaseTasks = awaitMcpProxyRelease
            ? family.Select(member => _chatSessionStore.BeginMcpProxyCleanupAsync(member.Id)).ToArray()
            : [];

        _chatSessionStore.ApplyToSurfaces(surface =>
        {
            if (surface.CurrentChat is { } surfaceChat && familyIds.Contains(surfaceChat.Id))
                surface.ClearChat();
        });

        foreach (var member in family)
            _chatSessionStore.CleanupChat(member.Id);

        if (proxyReleaseTasks.Length > 0)
            await Task.WhenAll(proxyReleaseTasks);

        if (deletedActiveChat)
            ClearMainChatSurface();

        var removedJobs = 0;
        foreach (var member in family)
        {
            _dataStore.Data.Chats.Remove(member);
            removedJobs += _dataStore.RemoveBackgroundJobsForChat(member.Id);
            _navigationHistory.RemoveChat(member.Id);
            _dataStore.MarkChatDeleted(member.Id);
            await _dataStore.DeleteChatFileAsync(member.Id);
        }

        _chatSessionStore.ApplyToSurfaces(surface => surface.DisableDeletedSenders(familyIds));
        _backgroundJobService.Reschedule();
        await _dataStore.SaveAsync();
        if (removedJobs > 0)
        {
            JobsVM.RefreshFromStore(preserveEditorBuffer: true);
            _chatSessionStore.ApplyToSurfaces(static surface => surface.RefreshWorkspaceJobs());
            NotifyRunningJobs();
            _backgroundJobService.NotifyJobsChanged();
        }
        RefreshChatList();
        foreach (var member in family)
            ChatDeleted?.Invoke(member.Id);

        return true;
    }

    private string? GetProjectDirForChat(Chat chat)
    {
        if (chat.ProjectId.HasValue)
        {
            var project = _dataStore.Data.Projects.FirstOrDefault(p => p.Id == chat.ProjectId.Value);
            if (project?.WorkingDirectory is { Length: > 0 } dir)
                return dir;
        }
        return null;
    }

    [RelayCommand]
    private void ToggleChatPin(Chat? chat)
    {
        if (chat is null || chat.IsSubChat) return;

        chat.IsPinned = !chat.IsPinned;
        _dataStore.MarkChatChanged(chat);
        _ = _dataStore.SaveAsync();
        RefreshChatList();
        ProjectsVM.RefreshSelectedProjectChats();
    }

    /// <summary>
    /// Creates a sub-chat nested under <paramref name="parent"/> (see <see cref="AddSubChatAsync"/>) and opens it
    /// with the parent pre-attached as a chat reference.
    /// </summary>
    [RelayCommand]
    private async Task CreateSubChat(Chat? parent) => await CreateSubChatAsync(parent);

    public async Task<Chat?> CreateSubChatAsync(Chat? target)
    {
        if (await AddSubChatAsync(target) is not { } subChat
            || _dataStore.FindChat(subChat.ParentChatId) is not { } rootParent)
            return null;

        if (await LoadChatAndShowAsync(subChat))
        {
            var parentReference = new ChatReference
            {
                ChatId = rootParent.Id,
                Title = string.IsNullOrWhiteSpace(rootParent.Title) ? Loc.Sidebar_NewChat : rootParent.Title
            };
            ChatVM.SetComposerDraft("", referencedChats: [parentReference]);
        }

        return subChat;
    }

    /// <summary>
    /// Adds a sub-chat to <paramref name="target"/>'s family, capped at one level deep (calling this on an existing
    /// sub-chat adds a sibling under the same root parent). It inherits the parent's project, agent, model and
    /// checkout/worktree. Opens nothing: the desktop opens what it creates, a phone opens it on the phone.
    /// </summary>
    internal async Task<Chat?> AddSubChatAsync(Chat? target)
    {
        if (target is null || target.IsCompanion || !_dataStore.Data.Chats.Contains(target))
            return null;

        // A sub-chat adds one beside it, under its parent. One whose parent is gone (its family is being deleted)
        // adds none, rather than becoming a parent itself.
        var rootParent = target.ParentChatId is { } parentId ? _dataStore.FindChat(parentId) : target;
        if (rootParent is null || rootParent.IsCompanion)
            return null;

        var now = DateTimeOffset.Now;
        var model = !string.IsNullOrWhiteSpace(rootParent.LastModelUsed) ? rootParent.LastModelUsed : _dataStore.Data.Settings.NewChatModel;
        var subChat = new Chat
        {
            Title = Loc.Sidebar_NewSubChat,
            CreatedAt = now,
            UpdatedAt = now,
            ParentChatId = rootParent.Id,
            IsArchived = rootParent.IsArchived,
            ProjectId = rootParent.ProjectId,
            AgentId = rootParent.AgentId,
            SdkAgentName = rootParent.SdkAgentName,
            LastModelUsed = model,
            // An agent's model has efforts of its own.
            LastReasoningEffortUsed = !string.IsNullOrWhiteSpace(rootParent.LastReasoningEffortUsed)
                ? rootParent.LastReasoningEffortUsed
                : AgentRuntimeRegistry.IsAgentModel(model) ? null : _dataStore.Data.Settings.ReasoningEffort,
            LastContextWindowTierUsed = !string.IsNullOrWhiteSpace(rootParent.LastContextWindowTierUsed)
                ? rootParent.LastContextWindowTierUsed
                : _dataStore.Data.Settings.ContextWindowTier
        };

        if (rootParent.WorktreePath is { Length: > 0 } parentWorktree && Directory.Exists(parentWorktree))
            _dataStore.TrySetChatWorktreePath(subChat, parentWorktree);

        _dataStore.Data.Chats.Add(subChat);
        _dataStore.MarkChatChanged(subChat);
        await _dataStore.SaveChatAsync(subChat);
        await _dataStore.SaveAsync();
        RefreshChatList();
        ProjectsVM.RefreshSelectedProjectChats();
        // Phones list it under its parent, whose count grew, before its first message.
        ChatActivityOrReadStateChanged?.Invoke(subChat.Id);
        return subChat;
    }

    [RelayCommand]
    private Task PromoteSubChat(Chat? chat) => chat is null ? Task.CompletedTask : MoveSubChatToTopLevelAsync(chat);

    /// <summary>Moves a sub-chat out of its family to the top level, as Move to Top Level does.</summary>
    internal Task MoveSubChatToTopLevelAsync(Chat chat)
    {
        if (chat.ParentChatId is null)
            return Task.CompletedTask;

        _chatSessionStore.DetachSubChat(chat);
        return _dataStore.SaveAsync();
    }

    [RelayCommand]
    private void ToggleSubChatsExpanded(Chat? parent)
    {
        if (parent is not null)
            SetSubChatsExpanded(parent, !parent.IsSubChatsExpanded);
    }

    /// <summary>Raised when the user unfolds a parent's sub-chats, so the sidebar can bring them in.</summary>
    public event Action<Chat>? SubChatsExpanded;

    /// <summary>
    /// Folds a parent's sub-chats away in the sidebar, or brings them back. Every window lays its list out
    /// again as the parent's flag changes (<see cref="OnChatRunningChanged"/>).
    /// </summary>
    internal void SetSubChatsExpanded(Chat parent, bool expanded)
    {
        if (!parent.HasSubChats || parent.IsSubChatsExpanded == expanded)
            return;

        parent.IsSubChatsFolded = !expanded;
        if (expanded)
            SubChatsExpanded?.Invoke(parent);
    }

    /// <summary>
    /// A click on the chat that is already open folds or unfolds its sub-chats, as a tree's rows do.
    /// False when the click should do what it always does.
    /// </summary>
    internal bool TryToggleOpenParent(Chat chat)
    {
        if (!chat.HasSubChats || ActiveChatId != chat.Id || SelectedNavIndex != 0)
            return false;

        SetSubChatsExpanded(chat, !chat.IsSubChatsExpanded);
        return true;
    }

    private Chat? _activeSubChatParent;

    /// <summary>Marks the parent of the open sub-chat, so its pill can say where the open chat is while folded.</summary>
    private void UpdateActiveSubChatParent()
    {
        var parent = _dataStore.FindChat(_dataStore.FindChat(ActiveChatId)?.ParentChatId);
        if (ReferenceEquals(parent, _activeSubChatParent))
            return;

        if (_activeSubChatParent is not null)
            _activeSubChatParent.HoldsActiveSubChat = false;
        _activeSubChatParent = parent;
        if (parent is not null)
            parent.HoldsActiveSubChat = true;
    }

    [ObservableProperty] private Chat? _renamingChat;
    [ObservableProperty] private string _renamingTitle = "";

    /// <summary>
    /// Duplicates <paramref name="chat"/> into an independent chat and opens it.
    /// </summary>
    /// <param name="throughMessageId">
    /// The message the fork was requested from. An assistant message is kept (the branch ends on
    /// that answer); a user message is turned into a composer draft instead, so the branch never
    /// ends on an unanswered question. Null forks the whole transcript.
    /// </param>
    /// <remarks>
    /// The fork prefers a real server-side Copilot session fork, so it continues with the model's
    /// actual working memory; when that is unavailable it carries no session, which makes the
    /// copied transcript replay into its first send instead — see <see cref="ChatForkFactory"/>.
    /// The source chat is never modified either way.
    /// </remarks>
    public async Task<Chat?> ForkChatAsync(Chat? chat, Guid? throughMessageId = null)
    {
        if (chat is null) return null;

        // Every entry point funnels through here — sidebar menu, Ctrl+Shift+D, and the transcript's
        // fork request — and only the menu bindings get AsyncRelayCommand's own re-entrancy guard.
        // Without this, holding Ctrl+Shift+D would spawn a duplicate (and a server-side session
        // fork) per key repeat, and whichever finished first would clear the shared busy indicator.
        if (_isDuplicateInFlight) return null;
        _isDuplicateInFlight = true;

        // Duplicating does disk and (briefly) network work before it can navigate. It is normally
        // fast enough to feel instant, so the busy state is deliberately delayed rather than shown
        // up front — an indicator that flashes for 200ms reads as a glitch, while a silent
        // multi-second wait reads as a freeze. The scope clears the state however this exits.
        using var busy = BeginDuplicatingChat();

        Chat? fork = null;
        try
        {
            // Only the newest exchange of a chat is kept in memory; a fork copies the whole stored
            // transcript (or all of it up to the message forked from).
            var sourceMessages = await _dataStore.ReadChatMessagesAsync(chat);

            var plan = ChatForkFactory.CreateFork(chat, sourceMessages, throughMessageId);
            fork = plan.Chat;

            // Prefer a real server-side session fork: the copy then inherits the model's actual
            // working memory, cut at the same point as the copied transcript. When that is not
            // possible the fork keeps a null session id, which is exactly what makes its first send
            // replay the copied transcript instead — see ChatForkFactory.
            var forkedSessionId = await ForkSourceSessionAsync(
                chat,
                plan.SessionForkCutUserTurns,
                fork.Title);
            if (!string.IsNullOrWhiteSpace(forkedSessionId))
            {
                fork.RuntimeSessionId = forkedSessionId;
                if (_chatSessionStore.RuntimeFor(chat).Capabilities.AcceptsAccountModels && !_dataStore.Data.Settings.UseBYOKOnly
                    && (chat.CopilotCreditUsage is not null || !ByokConfigHelper.IsByokModel(chat.LastModelUsed)))
                    fork.CopilotCreditUsage = new(forkedSessionId, InheritedNanoAiu: null);
            }

            ChatForkFactory.ReconcileTag(fork, _dataStore.Data.ChatTags);
            _dataStore.Data.Chats.Add(fork);
            _dataStore.MarkChatChanged(fork);
            // Every message of the copy is new, so its first save encodes the whole transcript: off
            // the UI thread, as nothing shows or changes the copy yet.
            await Task.Run(() => _dataStore.SaveChatAsync(fork));
            await _dataStore.SaveAsync();
            // The copy opens like any stored chat: its newest exchange now, older ones on demand.
            _dataStore.TryReleaseChatMessages(fork);

            RefreshChatList();
            ProjectsVM.RefreshSelectedProjectChats();

            var opened = await LoadChatAndShowAsync(fork);
            SelectedNavIndex = 0;

            // Forking from a user turn means "ask this differently", so the prompt comes back as an
            // editable draft. Set after navigation, and only if the fork is what actually opened —
            // otherwise the draft would land in whichever chat is on screen.
            if (opened && (plan.ComposerPrefill is { Length: > 0 } || plan.ComposerComments is { Count: > 0 }))
                ChatVM.SetComposerDraft(plan.ComposerPrefill ?? "", plan.ComposerReply, plan.ComposerReferencedChats,
                    plan.ComposerRunOptions, plan.ComposerComments);

            return fork;
        }
        catch (Exception ex)
        {
            // A half-created duplicate must not linger in the sidebar: it would look real until the
            // next restart and then vanish. The source chat is never touched, so dropping the copy
            // returns the app to exactly its pre-duplicate state.
            if (fork is not null)
                _dataStore.Data.Chats.Remove(fork);
            RefreshChatList();
            ProjectsVM.RefreshSelectedProjectChats();

            System.Diagnostics.Debug.WriteLine($"[Lumi] Duplicating chat '{chat.Title}' failed: {ex}");
            return null;
        }
        finally
        {
            _isDuplicateInFlight = false;
        }
    }

    /// <summary>
    /// Guards against overlapping duplicates from any entry point. Not a lock: every caller runs on
    /// the UI thread, so a plain flag is enough and a second request is simply ignored.
    /// </summary>
    private bool _isDuplicateInFlight;

    /// <summary>
    /// Forks the source chat's Copilot session so the duplicate inherits the model's real working
    /// memory. Returns null when that is not possible, which leaves the duplicate on the
    /// transcript-replay path.
    /// </summary>
    /// <remarks>
    /// Any surface that already holds the session lends its live handle: that skips a redundant
    /// resume and, more importantly, keeps the "one holder per server session" invariant that
    /// <see cref="CopilotService.ReleaseSessionAsync"/> depends on. Only when nobody holds it is a
    /// short-lived bare handle resumed instead — which is what lets a chat be duplicated from the
    /// sidebar, without opening it first, and still inherit memory. A session that is mid-recovery
    /// is left strictly alone: resuming a second handle for it would destroy the session the
    /// recovering surface is about to re-adopt, so the duplicate falls back to replay instead.
    /// </remarks>
    private async Task<string?> ForkSourceSessionAsync(
        Chat source,
        int? sessionForkCutUserTurns,
        string? name)
    {
        if (source.RuntimeSessionId is not { Length: > 0 } sessionId
            || _chatSessionStore.RuntimeFor(source).Service is not { Capabilities.CanFork: true } service)
            return null;

        // The copy's turns map onto the session's by position — at a cut here, or when the copy is
        // edited later — which only holds when every message of the chat could be read; otherwise the
        // copy replays the transcript it has.
        if (_dataStore.IsMissingLegacyMessages(source))
            return null;

        IAgentSession? live = null;
        foreach (var surface in _chatSessionStore.SnapshotSurfaces())
        {
            // Not short-circuited on the first live handle: a "recovering" holder must win however
            // the surfaces happen to be ordered, because borrowing while another surface is
            // mid-recovery is the one outcome that destroys its session.
            switch (surface.GetForkSessionHold(service, sessionId, out var held))
            {
                case ChatViewModel.ForkSessionHold.Recovering:
                    return null;
                case ChatViewModel.ForkSessionHold.Live:
                    live ??= held;
                    break;
            }
        }

        return await ChatViewModel.ForkSessionAtTurnAsync(
            service, sessionId, live, sessionForkCutUserTurns, name);
    }

    /// <summary>
    /// True while a duplicate is being prepared AND it has taken long enough to be worth showing.
    /// Drives the chat surface's "Duplicating chat…" indicator.
    /// </summary>
    [ObservableProperty]
    private bool _isDuplicatingChat;

    /// <summary>
    /// How long a duplicate may run before the UI admits it is working. Below this the operation
    /// reads as instant, and an indicator that appears at all would only be a blink.
    /// </summary>
    private static readonly TimeSpan DuplicateBusyDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>
    /// How long the indicator stays up once shown, even if the duplicate finishes sooner. Measured
    /// duplicates land around 400-700ms, so without a floor the indicator would appear for a few
    /// dozen milliseconds and read as a flicker rather than as progress.
    /// </summary>
    private static readonly TimeSpan DuplicateBusyMinVisible = TimeSpan.FromMilliseconds(450);

    /// <summary>
    /// Starts a duplicate operation's busy state. The indicator is armed on a timer rather than set
    /// immediately, so fast duplicates never flash it; disposing clears it, honouring the minimum
    /// visible time when it did appear.
    /// </summary>
    private IDisposable BeginDuplicatingChat() => new DuplicateBusyScope(this);

    /// <summary>
    /// Owns one duplicate operation's busy indicator: raises it only if the operation is still
    /// running after <see cref="DuplicateBusyDelay"/>, keeps it up for at least
    /// <see cref="DuplicateBusyMinVisible"/> once raised, and always clears it on disposal.
    /// </summary>
    /// <remarks>
    /// Both timers hop back through <see cref="Dispatcher.UIThread"/> because the scope is disposed
    /// from whatever context the duplicate finished on, while the flag drives bindings.
    /// </remarks>
    private sealed class DuplicateBusyScope : IDisposable
    {
        private readonly MainViewModel _owner;
        private bool _finished;
        private DateTime _shownAtUtc;

        public DuplicateBusyScope(MainViewModel owner)
        {
            _owner = owner;
            _ = ArmAsync();
        }

        private async Task ArmAsync()
        {
            await Task.Delay(DuplicateBusyDelay).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (_finished) return;
                _shownAtUtc = DateTime.UtcNow;
                _owner.IsDuplicatingChat = true;
            });
        }

        public void Dispose()
        {
            if (_finished) return;
            _finished = true;

            var remaining = _shownAtUtc == default
                ? TimeSpan.Zero
                : DuplicateBusyMinVisible - (DateTime.UtcNow - _shownAtUtc);

            if (remaining <= TimeSpan.Zero)
            {
                _owner.IsDuplicatingChat = false;
                return;
            }

            _ = Task.Delay(remaining).ContinueWith(
                _ => Dispatcher.UIThread.Post(() => _owner.IsDuplicatingChat = false),
                TaskScheduler.Default);
        }
    }

    /// <summary>Duplicates a chat from the sidebar.</summary>
    [RelayCommand]
    private async Task DuplicateChat(Chat? chat) => await ForkChatAsync(chat);

    /// <summary>Duplicates the chat currently shown in the main surface (Ctrl+Shift+D).</summary>
    [RelayCommand]
    private async Task DuplicateCurrentChat() => await ForkChatAsync(ChatVM.CurrentChat);

    [RelayCommand]
    private void StartRenameChat(Chat? chat)
    {
        if (chat is null) return;
        RenamingChat = chat;
        RenamingTitle = chat.Title;
    }

    [RelayCommand]
    private void CommitRenameChat()
    {
        if (RenamingChat is null) return;
        RenameChat(RenamingChat, RenamingTitle);
        RenamingChat = null;
        RenamingTitle = "";
    }

    internal void RenameChat(Chat chat, string? title)
    {
        var newTitle = title?.Trim();
        if (!string.IsNullOrEmpty(newTitle))
        {
            chat.Title = newTitle;
            _dataStore.MarkChatChanged(chat);
            _ = _dataStore.SaveAsync();
            RefreshChatList();
        }
    }

    [RelayCommand]
    private void CancelRenameChat()
    {
        RenamingChat = null;
        RenamingTitle = "";
    }

    [RelayCommand]
    private void SetNav(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx))
        {
            if (idx == 7)
            {
                OpenSettings();
                return;
            }

            SelectedNavIndex = idx;
        }
    }

    [RelayCommand]
    private void OpenUpdateCenter()
    {
        SettingsVM.OpenUpdateCenter();
        SelectedNavIndex = 7;
    }

    [RelayCommand]
    private void ClearProjectFilter()
    {
        SelectedProjectFilter = null;
        ChatVM.ActiveProjectFilterId = null;

        // Also clear draft/new-chat project context immediately, even if
        // SelectedProjectFilter was already null (no PropertyChanged event).
        if (IsDraftOpen)
            SetDraftChatProjectContext(null);
    }

    [RelayCommand]
    private void SelectProjectFilter(Project project)
    {
        SelectedProjectFilter = project.Id;
        ChatVM.ActiveProjectFilterId = project.Id;
    }

    // The switcher only switches; its actions open Customize → Projects, where projects are set up.

    /// <summary>The switcher's "New project": the Projects section opens straight into an empty editor.</summary>
    [RelayCommand]
    private void NewProjectFromSwitcher()
    {
        SelectedNavIndex = 2;
        ProjectsVM.NewProjectCommand.Execute(null);
    }

    /// <summary>The gear on a project in the switcher's list: opens that project, wherever the list is narrowed.</summary>
    [RelayCommand]
    private void EditProject(Project project)
    {
        SelectedNavIndex = 2;
        ProjectsVM.OpenById(project.Id);
    }

    /// <summary>The switcher's "Manage projects": every project at a glance.</summary>
    [RelayCommand]
    private void ManageProjects()
    {
        SelectedNavIndex = 2;
        ProjectsVM.CloseDetailCommand.Execute(null);
    }

    /// <summary>How many background jobs are running right now; lights the dot on Jobs.</summary>
    public int RunningJobCount => _dataStore.SnapshotBackgroundJobs().Count(static job => job.IsRunning);

    public bool HasRunningJobs => RunningJobCount > 0;

    public string JobsNavTip => Loc.AdaptKeyboardHint(RunningJobCount is var running and > 0
        ? string.Format(Loc.Culture, Loc.NavTip_JobsRunning, running)
        : Loc.NavTip_Jobs);

    private void NotifyRunningJobs()
    {
        OnPropertyChanged(nameof(RunningJobCount));
        OnPropertyChanged(nameof(HasRunningJobs));
        OnPropertyChanged(nameof(JobsNavTip));
    }

    [RelayCommand]
    private void AssignChatToProject(object? parameter)
    {
        if (parameter is object[] args && args.Length == 2 && args[0] is Chat chat && args[1] is Project project)
            MoveChatToProject(chat, project.Id);
    }

    [RelayCommand]
    private void RemoveChatFromProject(Chat? chat)
    {
        if (chat is not null)
            MoveChatToProject(chat, null);
    }

    private void MoveChatToProject(Chat chat, Guid? projectId)
    {
        if (chat.ProjectId == projectId || !_chatSessionStore.TryMoveChatToProject(chat, projectId))
            return;

        _ = _dataStore.SaveAsync();
        RefreshChatList();
    }

    /// <summary>
    /// A chat moved to another project in place, as a phone's send does to the chat its own send holds: its
    /// family follows it (see <see cref="ChatSessionStore.KeepFamilyTogether"/>).
    /// </summary>
    internal void KeepChatFamilyTogether(Chat chat) => _chatSessionStore.KeepFamilyTogether(chat);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenChatFromProject(Chat chat)
    {
        try
        {
            await LoadChatAndShowAsync(chat);
        }
        catch (OperationCanceledException)
        {
            // A newer chat selection superseded this open request.
        }
    }

    [RelayCommand]
    private async Task OpenChatInNewWindow(Chat? chat)
    {
        var targetChat = chat ?? ChatVM.CurrentChat;
        var request = targetChat is null
            ? CreateDetachedWindowRequest(AcquireDraftChatSurface(SelectedProjectFilter), null)
            : await CreateDetachedChatWindowRequestAsync(targetChat);

        if (request is not null)
            RaiseOpenChatWindowRequest(request);

        SelectedNavIndex = 0;
    }

    private async Task<DetachedChatWindowRequest?> CreateDetachedChatWindowRequestAsync(Chat targetChat)
    {
        if (TryFocusDetachedChat(targetChat))
        {
            if (ChatVM.CurrentChat?.Id == targetChat.Id)
                ClearMainChatSurface();

            return null;
        }

        ChatViewModel surface;
        if (ChatVM.CurrentChat?.Id == targetChat.Id)
        {
            surface = ChatVM;
            _chatSessionStore.Retain(surface);
            ClearMainChatSurface();
        }
        else
        {
            surface = await AcquireChatSurfaceAsync(targetChat);
        }

        return CreateDetachedWindowRequest(surface, targetChat);
    }

    private DetachedChatWindowRequest CreateDetachedWindowRequest(ChatViewModel surface, Chat? chat)
    {
        return new DetachedChatWindowRequest(
            chat,
            new ChatWindowViewModel(surface, this),
            () => _chatSessionStore.Release(surface));
    }

    private void RaiseOpenChatWindowRequest(DetachedChatWindowRequest request)
    {
        var handlers = OpenChatWindowRequested;
        if (handlers is not null)
        {
            handlers.Invoke(request);
            return;
        }

        request.WindowVM.Dispose();
        request.ReleaseSurface();
    }

    [RelayCommand]
    private void OpenNewChatInNewWindow()
    {
        RaiseOpenChatWindowRequest(
            CreateDetachedWindowRequest(AcquireDraftChatSurface(SelectedProjectFilter), null));
        SelectedNavIndex = 0;
    }

    /// <summary>Returns the project name for a given project ID, or null.</summary>
    public string? GetProjectName(Guid? projectId)
    {
        if (!projectId.HasValue) return null;
        return _dataStore.Data.Projects.FirstOrDefault(p => p.Id == projectId.Value)?.Name;
    }

    public int GetProjectChatCount(Guid projectId)
    {
        return _dataStore.Data.Chats.Count(chat => chat.ProjectId == projectId);
    }

    public DateTimeOffset? GetProjectLastActivity(Guid projectId)
    {
        return _dataStore.Data.Chats
            .Where(chat => chat.ProjectId == projectId)
            .OrderByDescending(chat => chat.UpdatedAt)
            .Select(chat => (DateTimeOffset?)chat.UpdatedAt)
            .FirstOrDefault();
    }

    public void RefreshProjects()
    {
        LoadProjects();
    }

    private OnboardingViewModel CreateOnboardingViewModel(bool isReplay)
    {
        var onboarding = new OnboardingViewModel(_dataStore, SettingsVM.FeatureRunner)
        {
            IsReplay = isReplay,
            LoginVM = LoginVM,
            EasyConnect = SettingsVM.EasyConnect,
            Setups = SetupsVM,
        };
        onboarding.OnboardingCompleted += OnOnboardingCompleted;
        onboarding.Dismissed += FinishOnboarding;
        onboarding.ThemeChanged += OnOnboardingThemeChanged;
        onboarding.ApprovalModeChosen += OnOnboardingApprovalModeChosen;
        onboarding.LanguageChangeRequested += OnOnboardingLanguageChangeRequested;
        return onboarding;
    }

    /// <summary>Opens the welcome again from the start. Whatever earlier runs set up stays.</summary>
    public void ReplayWelcome()
    {
        if (!IsOnboarded)
            return;

        var previous = OnboardingVM;
        OnboardingVM = CreateOnboardingViewModel(isReplay: true);
        previous.OnboardingCompleted -= OnOnboardingCompleted;
        previous.Dismissed -= FinishOnboarding;
        previous.ThemeChanged -= OnOnboardingThemeChanged;
        previous.ApprovalModeChosen -= OnOnboardingApprovalModeChosen;
        previous.LanguageChangeRequested -= OnOnboardingLanguageChangeRequested;
        previous.LoginVM = null;
        previous.EasyConnect = null;

        IsOnboarded = false;
    }

    // Through Settings, which applies it to the app, so its switch stays in step.
    private void OnOnboardingThemeChanged(bool isDark) => SettingsVM.IsDarkTheme = isDark;

    // Through Settings too, which saves it and applies it to live chats.
    private void OnOnboardingApprovalModeChosen(ApprovalMode mode) => SettingsVM.DefaultApprovalMode = mode;

    private void OnOnboardingCompleted(OnboardingCompletion completion)
    {
        var settings = _dataStore.Data.Settings;
        UserName = OnboardingVM.UserName.Trim();
        IsDarkTheme = OnboardingVM.IsDarkTheme;
        SettingsVM.UserName = settings.UserName ?? "";
        SettingsVM.UserSexIndex = settings.UserSex switch { "male" => 0, "female" => 1, _ => 2 };
        FinishOnboarding();

        if (!string.IsNullOrWhiteSpace(completion.StarterPrompt))
            StartFirstChat(completion.StarterPrompt, completion.StarterProjectId);
        else
            SelectedNavIndex = 0; // "Start using Lumi" leads to the chats, also from a replay in Settings.
    }

    /// <summary>Back to the app, which picks up the projects, memories and accounts onboarding set up.</summary>
    private void FinishOnboarding()
    {
        IsOnboarded = true;

        // Sync GitHub auth state if user signed in during onboarding
        if (LoginVM.IsAuthenticated)
            _ = SettingsVM.RefreshAuthStatusAsync();

        _chatSessionStore.ApplyToSurfaces(surface =>
        {
            surface.InvalidateProjectSession();
            surface.RefreshCapabilities();
        });
        RefreshFeatureManagementUi();
        ChatVM.RefreshComposerCatalogs();
    }

    /// <summary>
    /// Sends the starter from a new chat (in the starter's project, when it has one). After a replay the
    /// open chat may be a conversation, so the starter must never land in it.
    /// </summary>
    private void StartFirstChat(string prompt, Guid? projectId)
    {
        OpenNewChat(restoreDraftProject: false);
        if (projectId is { } id && _dataStore.Data.Projects.Any(project => project.Id == id))
            SetStarterProject(id);
        if (ChatVM.SelectSuggestionCommand.CanExecute(prompt))
            ChatVM.SelectSuggestionCommand.Execute(prompt);
    }

    /// <summary>Lumi's UI language is fixed at startup, so a new choice is saved and Lumi restarts in it.</summary>
    private void OnOnboardingLanguageChangeRequested(string language)
    {
        var settings = _dataStore.Data.Settings;
        settings.Language = language;
        if (!string.IsNullOrWhiteSpace(OnboardingVM.UserName))
            settings.UserName = OnboardingVM.UserName.Trim();
        _dataStore.Save();
        SettingsVM.RestartAppCommand.Execute(null);
    }

    partial void OnSelectedProjectFilterChanged(Guid? value)
    {
        RefreshChatList();

        // A reveal already has a destination. Give it the new filter in ShowChatSurface,
        // leaving the outgoing draft's own project intact until it is parked.
        if (_isRevealingChat || _navigationHistory.IsRestoring)
            return;

        ChatVM.ActiveProjectFilterId = value;

        // If the current chat already belongs to the target project, keep it.
        if (ChatVM.CurrentChat is { } current && !IsDraftOpen && current.ProjectId == value)
        {
            if (SelectedNavIndex == 0)
                QueueNavigationRecord();
            return;
        }

        // If we're in a new/empty chat (draft), stay in new-chat mode —
        // just update the project assignment without navigating away.
        if (IsDraftOpen)
        {
            SetDraftChatProjectContext(value);
            if (SelectedNavIndex == 0)
                QueueNavigationRecord();
            return;
        }

        // Try to open the most recent chat in the new project.
        if (value.HasValue)
        {
            var recent = _dataStore.Data.Chats
                .Where(c => c.ProjectId == value.Value && !c.IsArchived && ChatHasContent(c))
                .OrderByDescending(c => c.UpdatedAt)
                .FirstOrDefault();
            if (recent is not null)
            {
                _ = OpenChat(recent);
                return;
            }
        }

        // No existing chat for this project (or clearing filter) — start a new chat.
        OpenNewChat(restoreDraftProject: true);
    }

    /// <summary>
    /// True when a chat has at least one message, working whether or not the chat's messages
    /// are currently loaded in memory. Inactive chats have their messages unloaded to reclaim
    /// RAM, so this falls back to the persisted count and, for pre-existing chats that predate
    /// that count, to the presence of a stored messages file.
    /// </summary>
    private bool ChatHasContent(Chat chat)
        => chat.Messages.Count > 0 || chat.MessageCount > 0 || _dataStore.HasStoredMessages(chat.Id);

    partial void OnActiveChatIdChanged(Guid? value)
    {
        MyLumi?.NoteActiveChat(value);
        UpdateActiveSubChatParent();
        if (SelectedNavIndex == 0)
            QueueNavigationRecord();
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        _dataStore.Data.Settings.IsDarkTheme = value;
        _ = _dataStore.SaveAsync();
    }

    partial void OnIsCompactDensityChanged(bool value)
    {
        _dataStore.Data.Settings.IsCompactDensity = value;
        _ = _dataStore.SaveAsync();
    }
}
