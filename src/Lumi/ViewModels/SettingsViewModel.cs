using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

public sealed record ByokApiKeyModeOption(ByokApiKeyMode Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed partial class ByokVisionModeOption : ObservableObject
{
    public bool? Value { get; }

    [ObservableProperty] private string _displayName;

    public ByokVisionModeOption(bool? value, string displayName)
    {
        Value = value;
        _displayName = displayName;
    }

    public override string ToString() => DisplayName;
}

public sealed record ResponseDetailOption(ResponseDetailLevel Value, string DisplayName);

public sealed record PromptDetailOption(PromptDetailLevel Value, string DisplayName);

public sealed record PromptDetailOverrideOption(PromptDetailLevel? Value, string DisplayName);

public partial class SettingsViewModel : ObservableObject, IDisposable
{
    public const int MobilePageIndex = 2;
    public const int AiModelsPageIndex = 5;
    public const int AboutPageIndex = 7;

    /// <summary>
    /// Memories, listed under Profile in the Settings sidebar but shown by its own page (nav 5). It
    /// takes the next free index so every existing page keeps the index other code relies on.
    /// </summary>
    public const int MemoriesPageIndex = 8;

    // The Settings sidebar, top to bottom, as page indices: you, the app, then intelligence and
    // connections, then data and Lumi itself.
    private static readonly int[] SidebarPageOrder = [0, MemoriesPageIndex, 1, 3, 4, PermissionsPageIndex, AiModelsPageIndex, AiFeaturesPageIndex, 2, 6, AboutPageIndex];

    /// <summary>Row of a page in the Settings sidebar; -1 when it has none.</summary>
    public static int SidebarPositionForPage(int pageIndex) => Array.IndexOf(SidebarPageOrder, pageIndex);

    /// <summary>Page shown by a row of the Settings sidebar; -1 for no row.</summary>
    public static int PageForSidebarPosition(int position)
        => position >= 0 && position < SidebarPageOrder.Length ? SidebarPageOrder[position] : -1;

    private readonly DataStore _dataStore;
    private readonly CopilotService _copilotService;
    private readonly BrowserService _browserService;
    private readonly UpdateService _updateService;
    private readonly McpProxyRuntime _mcpProxyRuntime;
    /// <summary>OS credential store for BYOK CredentialStore mode. May be unsupported on this platform.</summary>
    private readonly Lumi.Services.Byok.ISecureKeyStore? _secureKeyStore;

    // ── Page navigation ──
    [ObservableProperty] private int _selectedPageIndex;

    // ── Search ──
    [ObservableProperty] private string _searchQuery = "";

    [RelayCommand]
    private void ClearSearch() => SearchQuery = "";

    [ObservableProperty] private string _searchResultSummary = "";

    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchQuery);

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(IsSearching));
    }

    partial void OnSelectedPageIndexChanged(int value)
    {
        if (IsSearching)
            SearchQuery = "";

        PendingDangerAction = null;

        if (value == AboutPageIndex)
            ShouldAutoNavigateToUpdateCenter = false;
        else if (value == AiModelsPageIndex)
        {
            _ = RefreshAuthStatusAsync();
            // Copilot's sign-in and catalog can settle after this page was built.
            SyncImageGenerationOptions();
        }
        else if (value == PermissionsPageIndex)
        {
            RefreshApprovalRules();
            RefreshSandbox();
        }
    }

    // Indexed by page, so Memories (MemoriesPageIndex), Permissions (PermissionsPageIndex) and AI Features
    // (AiFeaturesPageIndex) come last although the sidebar lists them under Profile, after Chat and after AI & Models.
    public ObservableCollection<string> Pages { get; } =
    [
        Loc.Settings_Profile,
        Loc.Settings_General,
        Loc.Settings_Mobile,
        Loc.Settings_Appearance,
        Loc.Settings_Chat,
        Loc.Settings_AIModels,
        Loc.Settings_PrivacyData,
        Loc.Settings_About,
        Loc.Settings_Memories,
        Loc.Get("Settings_Permissions"),
        Loc.Get("Settings_AiFeatures")
    ];

    // ── General ──
    [ObservableProperty] private string _userName;
    [ObservableProperty] private int _userSexIndex; // 0=Male, 1=Female, 2=Prefer not to say
    [ObservableProperty] private bool _launchAtStartup;
    [ObservableProperty] private bool _startMinimized;
    [ObservableProperty] private bool _minimizeToTray;
    [ObservableProperty] private string _globalHotkey;
    [ObservableProperty] private bool _notificationsEnabled;
    [ObservableProperty] private bool _offerCopiedCapabilities;

    // ── Appearance ──
    [ObservableProperty] private bool _isDarkTheme;
    [ObservableProperty] private bool _isCompactDensity;
    [ObservableProperty] private int _uiScalePercent;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UiScalePreviewPercent))]
    private int _uiScalePreviewLevelIndex;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewGlowOpacity))]
    private bool _showAmbientPresence;
    [ObservableProperty] private bool _animatePresenceWhileWorking;
    [ObservableProperty] private bool _showAnimations;
    private bool _isSynchronizingUiScaleFromApplication;
    private bool _isSynchronizingAppearance;

    public int UiScalePreviewPercent
        => UiScaleService.GetScalePercentAtLevelIndex(UiScalePreviewLevelIndex);

    public int UiScaleLevelIndex
    {
        get => UiScaleService.GetLevelIndex(UiScalePercent);
        set
        {
            var scalePercent = UiScaleService.GetScalePercentAtLevelIndex(value);
            if (UiScalePercent != scalePercent)
                UiScalePercent = scalePercent;
        }
    }

    // ── Chat ──
    [ObservableProperty] private bool _sendWithEnter;
    [ObservableProperty] private bool _showTimestamps;
    [ObservableProperty] private bool _showToolCalls;
    [ObservableProperty] private bool _showReasoning;
    [ObservableProperty] private bool _expandReasoningWhileStreaming;
    [ObservableProperty] private bool _autoGenerateTitles;
    [ObservableProperty] private bool _suggestFollowUps;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnableProgrammaticToolCallingModified))]
    private bool _enableProgrammaticToolCalling;
    private decimal? _idleSessionTimeoutMinutes;

    public decimal? IdleSessionTimeoutMinutes
    {
        get => _idleSessionTimeoutMinutes;
        set
        {
            if (value is not { } minutes
                || minutes < UserSettings.MinIdleSessionTimeoutMinutes
                || minutes > UserSettings.MaxIdleSessionTimeoutMinutes
                || decimal.Truncate(minutes) != minutes)
            {
                throw new ArgumentOutOfRangeException(nameof(value), string.Format(
                    Loc.SettingValidation_IdleSessionTimeout,
                    UserSettings.MinIdleSessionTimeoutMinutes,
                    UserSettings.MaxIdleSessionTimeoutMinutes));
            }

            if (SetProperty(ref _idleSessionTimeoutMinutes, value))
            {
                _dataStore.Data.Settings.IdleSessionTimeoutMinutes = (int)minutes;
                Save();
                NotifyModified();
            }
        }
    }

    // ── AI & Models ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackgroundModelStatus))]
    [NotifyPropertyChangedFor(nameof(DefaultModel))]
    private string _preferredModel;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackgroundModelStatus))]
    private string _backgroundModel;
    [ObservableProperty] private string _reasoningEffort;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultQualityLevels))]
    private string[]? _qualityLevels;
    [ObservableProperty] private string? _selectedQuality;
    [ObservableProperty] private string _contextWindowTier;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultContextWindowTiers))]
    private string[]? _contextWindowTiers;
    [ObservableProperty] private string? _selectedContextWindowTier;
    [ObservableProperty] private string _globalCustomInstructions;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedResponseDetailOption))]
    private ResponseDetailLevel _responseDetail;
    public IReadOnlyList<ResponseDetailOption> ResponseDetailOptions { get; }
    public ResponseDetailOption? SelectedResponseDetailOption
    {
        get => ResponseDetailOptions.FirstOrDefault(option => option.Value == ResponseDetail);
        set
        {
            if (value is not null)
                ResponseDetail = value.Value;
        }
    }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedPromptDetailOption))]
    private PromptDetailLevel _promptDetail;
    public IReadOnlyList<PromptDetailOption> PromptDetailOptions { get; }
    public IReadOnlyList<PromptDetailOverrideOption> PromptDetailOverrideOptions { get; }
    public PromptDetailOption? SelectedPromptDetailOption
    {
        get => PromptDetailOptions.FirstOrDefault(option => option.Value == PromptDetail);
        set
        {
            if (value is not null)
                PromptDetail = value.Value;
        }
    }
    public PromptDetailOverrideOption? SelectedEditingByokPromptDetailOption
    {
        get => PromptDetailOverrideOptions.FirstOrDefault(option => option.Value == EditingByokModel?.PromptDetail);
        set
        {
            if (value is not null && EditingByokModel is not null && EditingByokModel.PromptDetail != value.Value)
                EditingByokModel.PromptDetail = value.Value;
        }
    }
    private bool _suppressSelectedQualitySync;
    private bool _suppressSelectedContextWindowTierSync;
    private readonly Dictionary<string, List<string>> _modelReasoningEfforts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _modelDefaultEfforts = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _modelsWithLongContext = new(StringComparer.OrdinalIgnoreCase);
    private string? _defaultAutoTier;
    public ObservableCollection<string> AvailableModels { get; } = [];
    public ObservableCollection<string> AvailableBackgroundModels { get; } = [];
    private ModelInfo? _automaticBackgroundModel;

    public string? BackgroundModelStatus
    {
        get
        {
            if (FeatureRunner.ModelFor(null) is { } selection && AgentRuntimeRegistry.IsAgentModel(selection))
            {
                if (!_agentRuntimes.OffersHelper(selection))
                    return Loc.Remote_ModelUnavailable;
                return BackgroundModel == UserSettings.AutomaticBackgroundModel
                    ? string.Format(Loc.SettingStatus_BackgroundModelAuto, DescribeHelperModel(selection), Loc.EasyConnect_AccountsTitle) : null;
            }
            if (BackgroundModel != UserSettings.AutomaticBackgroundModel)
                return null;
            if (_copilotService.UsesExternalModel)
                return string.Format(Loc.SettingStatus_BackgroundModelAuto,
                    ChatViewModel.FormatModelDisplay(PreferredModel), Loc.EasyConnect_AccountsTitle);
            if (UseBYOKOnly)
                return Loc.SettingStatus_BackgroundModelByokOnly;
            if (_automaticBackgroundModel is not { } model)
                return Loc.SettingStatus_BackgroundModelWaiting;
            return string.Format(Loc.SettingStatus_BackgroundModelAuto,
                ChatViewModel.FormatModelDisplay(model.Id),
                CopilotService.GetModelTokenCost(model) is { } tokenCost
                    ? string.Format(Loc.SettingStatus_BackgroundModelTokenCost, tokenCost)
                    : ModelOptionCatalog.FormatCostMultiplier(CopilotService.GetModelCostMultiplier(model))
                        ?? Loc.SettingStatus_BackgroundModelUnknownCost);
        }
    }

    public string BackgroundModelNote => FeatureRunner.ModelFor(null) is { } model && _agentRuntimes.OffersHelper(model)
        ? Loc.Get("SettingDesc_BackgroundModelAgent", _agentRuntimes.ForModel(model).Name)
        : Loc.Get("SettingDesc_BackgroundModelAuto");

    public ObservableCollection<ModelOption> ModelOptions { get; } = [];
    public ObservableCollection<ModelOption> BackgroundModelOptions { get; } = [];

    public string[]? BackgroundQualityLevels => GetFusionQualityLevels(BackgroundModel);

    public string? SelectedBackgroundQuality
    {
        get => GetFusionQuality(BackgroundModel);
        set
        {
            if (ResolveFusionQuality(BackgroundModel, value) is { } selection)
                BackgroundModel = selection;
        }
    }

    internal string[]? GetFusionQualityLevels(string model)
        => CopilotModelCatalog.GetAutoTierQualityLevels(model, _modelOptionMetadata.Keys, includeDefaultAuto: false);

    internal string? GetFusionQuality(string model)
        => CopilotModelCatalog.GetAutoTierQuality(model, _modelOptionMetadata.Keys, includeDefaultAuto: false);

    internal string? ResolveFusionQuality(string model, string? quality)
        => CopilotModelCatalog.IsAutoTierSelection(model)
            ? CopilotModelCatalog.ResolveAutoTierQuality(model, quality, _modelOptionMetadata.Keys) : null;
    private readonly Dictionary<string, ModelOptionMetadata> _modelOptionMetadata = new(StringComparer.OrdinalIgnoreCase);

    // ── BYOK (Bring Your Own Key) ──
    public ObservableCollection<ByokEndpoint> ByokEndpoints { get; } = [];
    public ObservableCollection<ByokModel> ByokModels { get; } = [];
    public EasyConnectViewModel EasyConnect { get; }

    [ObservableProperty] private ByokEndpoint? _selectedByokEndpoint;
    private readonly ByokEndpoint _emptyByokEditorEndpoint = new();
    public ByokEndpoint ByokEditorEndpoint => SelectedByokEndpoint ?? _emptyByokEditorEndpoint;
    [ObservableProperty] private ByokModel? _selectedByokModel;
    [ObservableProperty] private ByokModel? _editingByokModel = new();
    [ObservableProperty] private bool _isByokModelEditorOpen;
    [ObservableProperty] private bool _isEditingExistingByokModel;
    private readonly ByokVisionModeOption _byokVisionDefaultOption;
    private readonly ByokVisionModeOption _byokVisionOnOption;
    private readonly ByokVisionModeOption _byokVisionOffOption;
    public IReadOnlyList<ByokVisionModeOption> ByokVisionModeOptions { get; }
    [ObservableProperty] private ByokVisionModeOption? _selectedByokVisionModeOption;
    [ObservableProperty] private string _editingByokSupportedReasoningEffortsText = "";
    [ObservableProperty] private string[] _editingByokReasoningEffortOptions = [];
    private bool _suppressByokModelEditorOpen;
    private bool _suppressByokVisionSync;
    // The catalog answer for the model the editor opened with; it says nothing about any other model.
    private (string EndpointId, string ModelId, bool? SupportsVision) _editingByokCatalogVision;

    public string ByokModelTokenLimitWarning => string.Join(
        Environment.NewLine,
        ByokConfigHelper.GetTokenLimitWarnings(EditingByokModel).Select(FormatByokTokenLimitWarning));

    [ObservableProperty] private string? _byokValidationMessage;
    [ObservableProperty] private bool _isByokValidationVisible;

    public static IReadOnlyList<string> ByokProviderTypes { get; } = ["openai", "azure", "anthropic"];
    public static IReadOnlyList<string> ByokWireApiOptions { get; } = ["completions", "responses"];

    public IReadOnlyList<ByokApiKeyModeOption> ByokApiKeyModeOptions { get; }

    public ByokApiKeyModeOption? SelectedByokEndpointApiKeyModeOption
        => ByokApiKeyModeOptions.FirstOrDefault(option => option.Value == SelectedByokEndpoint?.ApiKeyMode);

    public bool IsByokEndpointSelected => SelectedByokEndpoint is not null;
    public bool IsSelectedByokEntra => SelectedByokEndpoint?.FoundryIdentity is not null;
    public string SelectedByokEntraLabel => Loc.Get(SelectedByokEndpoint?.FoundryIdentity?.ClientId is null
        ? "EasyConnect_FoundryCli" : "EasyConnect_FoundryBrowser");
    public bool IsSelectedByokAzure => SelectedByokEndpoint?.ProviderType == "azure";

    /// <summary>
    /// Wire API format only applies to openai/azure providers; anthropic omits it.
    /// Drives the visibility of the API Format combo box in the BYOK editor.
    /// </summary>
    public bool IsSelectedByokWireApiVisible => SelectedByokEndpoint?.ProviderType != "anthropic";
    public bool UsesEnvVarApiKey => SelectedByokEndpoint?.ApiKeyMode == ByokApiKeyMode.EnvVar;
    public bool UsesStoredApiKey => SelectedByokEndpoint?.ApiKeyMode == ByokApiKeyMode.Stored;
    public bool UsesNoApiKey => SelectedByokEndpoint?.ApiKeyMode == ByokApiKeyMode.None;
    public bool UsesCredentialStoreApiKey => SelectedByokEndpoint?.ApiKeyMode == ByokApiKeyMode.CredentialStore;

    /// <summary>
    /// <c>true</c> when the OS credential store is available on this platform. Drives whether the
    /// <see cref="ByokApiKeyMode.CredentialStore"/> mode is offered in the UI (and whether it is the
    /// default for new endpoints). When <c>false</c>, the mode is hidden and endpoints fall back to EnvVar.
    /// </summary>
    public bool IsByokCredentialStoreSupported => _secureKeyStore?.IsSupported ?? false;

    /// <summary>
    /// Transient entry field for the OS-store API key. <b>Never</b> displays the existing secret —
    /// it is intentionally left blank on endpoint selection (you cannot read back what is stored,
    /// only overwrite or clear). A non-empty value here is written to the OS store on save; an
    /// empty value leaves the stored secret untouched (use the Clear button to remove it).
    /// </summary>
    [ObservableProperty] private string? _byokCredentialStoreKeyEntry;

    /// <summary>True when an OS-store entry already exists for the selected endpoint (shows a 'stored' chip).</summary>
    [ObservableProperty] private bool _hasByokCredentialStoreEntry;

    // ── BYOK privacy guard ──
    /// <summary>
    /// When on, Lumi only uses configured BYOK providers, disabling built-in Copilot
    /// authentication so no conversation content reaches GitHub's internal Copilot endpoints.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackgroundModelStatus))]
    private bool _useBYOKOnly;

    // ── MCP ──
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshMcpToolsCommand))]
    private bool _useMcpProxy;
    [ObservableProperty] private bool _useLazyMcpInitialization;
    [ObservableProperty] private string _mcpDiscoveryRefreshStatus = "";
    private decimal? _mcpToolTimeoutSeconds;

    // Match NumericUpDown's nullable decimal value and validate before persisting integer seconds.
    public decimal? McpToolTimeoutSeconds
    {
        get => _mcpToolTimeoutSeconds;
        set
        {
            if (value is not { } seconds
                || seconds < UserSettings.MinMcpToolTimeoutSeconds
                || seconds > UserSettings.MaxMcpToolTimeoutSeconds
                || decimal.Truncate(seconds) != seconds)
            {
                throw new ArgumentOutOfRangeException(nameof(value), string.Format(
                    Loc.SettingValidation_McpToolTimeout,
                    UserSettings.MinMcpToolTimeoutSeconds,
                    UserSettings.MaxMcpToolTimeoutSeconds));
            }

            if (SetProperty(ref _mcpToolTimeoutSeconds, value))
            {
                _dataStore.Data.Settings.McpToolTimeoutSeconds = (int)seconds;
                Save();
                NotifyModified();
            }
        }
    }

    // ── GitHub Account ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackgroundModelStatus))]
    private bool _isAuthenticated;
    [ObservableProperty] private string _gitHubLogin = "";
    [ObservableProperty] private bool _isSigningIn;
    [ObservableProperty] private string? _gitHubAuthErrorText;
    private int _quotaRefreshVersion;

    /// <summary>Shared login ViewModel — set by MainViewModel after construction.</summary>
    private GitHubLoginViewModel? _loginVM;
    public GitHubLoginViewModel? LoginVM
    {
        get => _loginVM;
        set
        {
            if (_loginVM is not null)
                _loginVM.PropertyChanged -= OnLoginChanged;
            _loginVM = value;
            EasyConnect.LoginVM = value;
            if (_loginVM is not null)
                _loginVM.PropertyChanged += OnLoginChanged;
        }
    }

    private void OnLoginChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(GitHubLoginViewModel.IsAuthenticated) or nameof(GitHubLoginViewModel.GitHubLogin)))
            return;

        var previousLogin = GitHubLogin;
        GitHubLogin = _loginVM?.GitHubLogin ?? "";
        IsAuthenticated = _loginVM?.IsAuthenticated == true;
        if (!IsAuthenticated)
        {
            ClearCopilotAccountUsage();
            return;
        }
        if (!string.IsNullOrWhiteSpace(GitHubLogin)
            && !string.Equals(previousLogin, GitHubLogin, StringComparison.OrdinalIgnoreCase))
        {
            ClearCopilotAccountUsage();
            _ = RefreshQuotaAsync();
        }
    }

    partial void OnGitHubLoginChanged(string value) => ClearCopilotAccountUsage();

    private void ClearCopilotAccountUsage()
    {
        _quotaRefreshVersion++;
        EasyConnect.GitHubUsage = null;
        EasyConnect.IsGitHubUsageLoading = false;
        EasyConnect.ClearSecondaryGitHubAccountQuotas();
    }

    // ── Privacy & Data ──
    [ObservableProperty] private bool _enableMemoryAutoSave;
    [ObservableProperty] private bool _enableMemoryAutoMaintenance;
    [ObservableProperty] private bool _enableDailyBriefs;
    [ObservableProperty] private bool _isMemoryCleanupRunning;
    [ObservableProperty] private string _memoryCleanupStatus = Loc.Settings_MemoryCleanupNotRun;
    [ObservableProperty] private bool _autoSaveChats;
    [ObservableProperty] private string _browserCookieStatus = "";
    [ObservableProperty] private BrowserCookieService.BrowserProfile? _cookieImportProfile;
    [ObservableProperty] private string _cookieImportStatus = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportBrowserCookiesCommand))]
    private bool _isCookieImportInProgress;
    [ObservableProperty] private bool _cookieImportSucceeded;

    // ── Language ──
    public ObservableCollection<string> LanguageOptions { get; } = new(
        Loc.AvailableLanguages.Select(l => $"{l.DisplayName} ({l.Code})"));

    [ObservableProperty] private string _selectedLanguage;

    partial void OnSelectedLanguageChanged(string value)
    {
        var code = Loc.AvailableLanguages
            .FirstOrDefault(l => $"{l.DisplayName} ({l.Code})" == value).Code;
        if (code is not null && code != _dataStore.Data.Settings.Language)
        {
            _dataStore.Data.Settings.Language = code;
            Save();
            NeedsRestart = true;
            OnPropertyChanged(nameof(NeedsRestart));
        }
    }

    // ── About (read-only) ──
    public string AppVersion { get; } = UpdateService.ResolveDisplayVersion();
    public bool IsRunningPrereleaseBuild => UpdateService.IsPrereleaseVersion(AppVersion);
    public string DotNetVersion => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
    public string OsVersion => System.Runtime.InteropServices.RuntimeInformation.OSDescription;

    // ── Updates ──
    public bool IncludePrereleases
    {
        get => _dataStore.Data.Settings.IncludePrereleases;
        set
        {
            if (IncludePrereleases == value)
                return;

            _dataStore.Data.Settings.IncludePrereleases = value;
            Save();
            _dataStore.NotifyUpdatePreferenceChanged();
            if (!value)
                _ = DismissPrereleaseOfferAsync();
        }
    }

    [ObservableProperty] private string _updateStatusText = "";
    [ObservableProperty] private bool _isUpdateAvailable;
    [ObservableProperty] private bool _isUpdateDownloading;
    [ObservableProperty] private bool _isUpdateReadyToRestart;
    [ObservableProperty] private bool _isUpdatePreparingToRestart;
    [ObservableProperty] private bool _isUpdateBlocked;
    [ObservableProperty] private bool _isClosingUpdateBlockers;
    [ObservableProperty] private bool _isCheckingForUpdate;
    [ObservableProperty] private bool _isUpdateUpToDate;
    [ObservableProperty] private bool _isUpdateUnavailableInDev;
    [ObservableProperty] private bool _hasUpdateError;
    [ObservableProperty] private bool _isUpdateStatusIdle = true;
    [ObservableProperty] private int _updateDownloadProgress;
    [ObservableProperty] private string _availableUpdateVersion = "";
    [ObservableProperty] private string _updateReleaseNotesMarkdown = "";
    [ObservableProperty] private string _updateReleaseTitle = "";
    [ObservableProperty] private string _updateReleasePageUrl = UpdateService.ReleasesPageUrl;
    [ObservableProperty] private string _updatePublishedText = "";
    [ObservableProperty] private string _updateLastCheckedText = "";
    [ObservableProperty] private bool _shouldAutoNavigateToUpdateCenter;
    [ObservableProperty] private string _updateBlockerErrorText = "";
    private string _lastUpdateNotificationToken = string.Empty;
    public ObservableCollection<UpdateBlockingProcess> UpdateBlockingProcesses { get; } = [];

    /// <summary>Check Now button should only show when not downloading/ready.</summary>
    public bool IsCheckButtonVisible => !IsUpdateAvailable
        && !IsUpdateDownloading
        && !IsRestartStage;

    public bool IsRestartStage => IsUpdateReadyToRestart
        || IsUpdatePreparingToRestart
        || IsUpdateBlocked
        || IsClosingUpdateBlockers;
    public bool HasPendingUpdate => IsUpdateAvailable || IsUpdateDownloading || IsRestartStage;
    public bool HasUpdateAttention => IsUpdateAvailable || IsUpdateReadyToRestart || IsUpdateBlocked;
    public bool ShouldShowUpdateBanner => HasPendingUpdate && !IsUpdateBannerDismissed;
    public bool ShouldShowUpdateBadge => HasPendingUpdate;
    public bool IsUpdateBlockerDialogOpen => IsUpdateBlocked;
    public bool CanCloseAnyUpdateBlocker => UpdateBlockingProcesses.Any(static process => process.CanClose);
    public string UpdateBlockerDialogDescription => Loc.Get(
        "Update_BlockersDescription",
        UpdateBlockingProcesses.Count);
    public bool HasAvailableUpdateVersion => !string.IsNullOrWhiteSpace(AvailableUpdateVersion);
    public bool HasReleaseNotes => !string.IsNullOrWhiteSpace(UpdateReleaseNotesMarkdown);
    public bool IsUpdateReleaseNotesVisible => HasPendingUpdate || HasReleaseNotes;
    public bool CanOpenReleasePage => !string.IsNullOrWhiteSpace(UpdateReleasePageUrl);
    public string UpdateReleaseNotesHeading => HasAvailableUpdateVersion
        ? Loc.Get("Update_WhatsNewVersion", AvailableUpdateVersion)
        : Loc.Update_WhatsNew;
    public string UpdateReleaseNotesDisplayMarkdown => HasReleaseNotes
        ? UpdateReleaseNotesMarkdown
        : Loc.Update_ReleaseNotesFallback;
    public string OpenReleasePageButtonText => HasPendingUpdate
        ? Loc.Update_ViewRelease
        : Loc.Update_ViewReleases;
    public string UpdateStatusBadgeText => IsUpdateStatusIdle
        ? Loc.Update_StatusIdle
        : IsUpdateBlocked
            ? Loc.Update_StatusBlocked
            : IsClosingUpdateBlockers || IsUpdatePreparingToRestart
                ? Loc.Update_StatusPreparing
                : HasUpdateError
                    ? Loc.Update_StatusError
                    : IsUpdateReadyToRestart
                        ? Loc.Update_StatusRestartRequired
                        : IsUpdateDownloading
                            ? Loc.Update_StatusDownloading
                            : IsUpdateAvailable
                                ? Loc.Update_StatusAvailable
                                : IsCheckingForUpdate
                                    ? Loc.Update_StatusChecking
                                    : IsUpdateUnavailableInDev
                                        ? Loc.Update_StatusDev
                                        : Loc.Update_StatusCurrent;
    public string UpdateSidebarBadgeText => HasUpdateError
        ? Loc.Update_BadgeAction
        : IsUpdateReadyToRestart
            ? Loc.Update_BadgeRestart
            : IsUpdateBlocked
            ? Loc.Update_BadgeAction
            : IsUpdateDownloading
                ? Loc.Update_BadgeUpdating
                : Loc.Update_BadgeNew;
    public string UpdateHeroTitle => IsUpdateStatusIdle
        ? Loc.Update_HeroIdleTitle
        : IsUpdateBlocked
            ? Loc.Update_HeroBlockedTitle
            : IsClosingUpdateBlockers
                ? Loc.Update_HeroClosingTitle
                : IsUpdatePreparingToRestart
                    ? Loc.Update_HeroPreparingTitle
                    : HasUpdateError
                        ? Loc.Update_HeroErrorTitle
                        : IsUpdateReadyToRestart
                            ? Loc.Get("Update_BannerReadyTitle", GetUpdateVersionDisplay())
                            : IsUpdateDownloading
                                ? Loc.Get("Update_BannerDownloadingTitle", GetUpdateVersionDisplay())
                                : IsUpdateAvailable
                                    ? Loc.Get("Update_BannerAvailableTitle", GetUpdateVersionDisplay())
                                    : IsCheckingForUpdate
                                        ? Loc.Update_HeroCheckingTitle
                                        : IsUpdateUnavailableInDev
                                            ? Loc.Update_HeroDevTitle
                                            : Loc.Update_HeroUpToDateTitle;
    public string UpdateHeroDescription => IsUpdateStatusIdle
        ? Loc.Update_HeroIdleBody
        : IsUpdateBlocked
            ? Loc.Update_HeroBlockedBody
            : IsClosingUpdateBlockers
                ? Loc.Update_HeroClosingBody
                : IsUpdatePreparingToRestart
                    ? Loc.Update_HeroPreparingBody
                    : HasUpdateError
                        ? HasAvailableUpdateVersion
                            ? Loc.Get("Update_HeroErrorWithDetailsBody", GetUpdateVersionDisplay())
                            : Loc.Update_HeroErrorBody
                        : IsUpdateReadyToRestart
                            ? Loc.Get("Update_HeroReadyBody", AppVersion)
                            : IsUpdateDownloading
                                ? Loc.Get("Update_HeroDownloadingBody", AppVersion)
                                : IsUpdateAvailable
                                    ? Loc.Get("Update_HeroAvailableBody", AppVersion)
                                    : IsCheckingForUpdate
                                        ? Loc.Update_HeroCheckingBody
                                        : IsUpdateUnavailableInDev
                                            ? Loc.Update_HeroDevBody
                                            : Loc.Update_HeroUpToDateBody;

    partial void OnIsUpdateAvailableChanged(bool value) => OnUpdateStateInputsChanged();
    partial void OnIsUpdateDownloadingChanged(bool value) => OnUpdateStateInputsChanged();
    partial void OnIsUpdateReadyToRestartChanged(bool value) => OnUpdateStateInputsChanged();
    partial void OnIsUpdatePreparingToRestartChanged(bool value) => OnUpdateStateInputsChanged();
    partial void OnIsUpdateBlockedChanged(bool value) => OnUpdateStateInputsChanged();
    partial void OnIsClosingUpdateBlockersChanged(bool value) => OnUpdateStateInputsChanged();

    [RelayCommand]
    private async Task CheckForUpdateAsync() => await _updateService.CheckForUpdateAsync();

    [RelayCommand]
    private async Task DownloadUpdateAsync() => await _updateService.DownloadUpdateAsync();

    [RelayCommand]
    private async Task ApplyUpdateAndRestartAsync() => await _updateService.ApplyUpdateAndRestartAsync();

    [RelayCommand]
    private async Task RetryUpdateRestartAsync() => await _updateService.ApplyUpdateAndRestartAsync();

    [RelayCommand]
    private async Task CloseUpdateBlockersAndRestartAsync()
        => await _updateService.CloseBlockingProcessesAndRestartAsync();

    [RelayCommand]
    private void CancelUpdateRestart() => _updateService.CancelBlockedRestart();

    [RelayCommand]
    private void DismissUpdateBanner()
    {
        var token = GetUpdateBannerDismissToken();
        if (string.IsNullOrWhiteSpace(token))
            return;

        _dataStore.Data.Settings.DismissedUpdateBannerToken = token;
        Save();
        RaiseUpdatePresentationPropertiesChanged();
    }

    [RelayCommand]
    private void OpenReleasePage()
    {
        var url = string.IsNullOrWhiteSpace(UpdateReleasePageUrl)
            ? UpdateService.ReleasesPageUrl
            : UpdateReleasePageUrl;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Settings] Failed to open release page: {ex.Message}");
        }
    }

    /// <summary>Raised before persistence work when ambient presence must be applied to live chat surfaces.</summary>
    public event Action<bool>? AmbientPresenceChanged;
    public event Action<bool>? PresenceAnimationChanged;

    /// <summary>Raised when a setting that affects other ViewModels changes.</summary>
    public event Action? SettingsChanged;
    public event Action? SystemPromptSettingsChanged;
    public event Action? McpDiscoveryRefreshRequested;
    public event Action? CookieImportDialogRequested;

    /// <summary>Raised when the BYOK endpoint/model configuration changes. Consumers re-inject picker tokens and clear stale selections.</summary>
    public event Action? ByokConfigurationChanged;

    /// <summary>Raised when the user asks to go through the welcome again; the shell opens it.</summary>
    public event Action? ReplayWelcomeRequested;

    [RelayCommand]
    private void ReplayWelcome() => ReplayWelcomeRequested?.Invoke();

    /// <summary>Raised when the user asks for What's new from About; the shell opens it.</summary>
    public event Action? WhatsNewRequested;

    [RelayCommand]
    private void ShowWhatsNew() => WhatsNewRequested?.Invoke();

    /// <summary>
    /// A setting another part of Lumi sent the user to, by its control's name. The Settings view scrolls to it once its
    /// page shows, then clears it.
    /// </summary>
    [ObservableProperty] private string? _pendingRevealSetting;

    /// <summary>Opens a Settings page, scrolled to <paramref name="settingName"/> when it names one of its settings.</summary>
    public void ShowSetting(int pageIndex, string? settingName = null)
    {
        SearchQuery = "";
        SelectedPageIndex = pageIndex;
        PendingRevealSetting = settingName;
    }

    public BrowserService BrowserService => _browserService;

    /// <summary>Global hotkey registration is Windows-only (Win32 RegisterHotKey), so the
    /// keyboard-shortcut settings group is hidden on Linux/macOS.</summary>
    public bool IsGlobalHotkeyAvailable => OperatingSystem.IsWindows();

    /// <summary>The embedded browser needs macOS 14+ for an isolated persistent profile.</summary>
    public bool IsEmbeddedBrowserAvailable => NativeBrowserLogic.IsEmbeddedBrowserAvailable;

    internal SettingsViewModel(DataStore dataStore, CopilotService copilotService, BrowserService browserService, UpdateService updateService, Lumi.Services.Byok.ISecureKeyStore? secureKeyStore = null, McpProxyRuntime? mcpProxyRuntime = null, AgentRuntimeRegistry? agentRuntimes = null)
    {
        _dataStore = dataStore;
        _copilotService = copilotService;
        _browserService = browserService;
        _updateService = updateService;
        _secureKeyStore = secureKeyStore;
        ComputerStore = new(dataStore, secureKeyStore ?? Lumi.Services.Byok.SecureKeyStoreFactory.Instance, () => RemoteInstanceId);
        _mcpProxyRuntime = mcpProxyRuntime ?? McpProxyRuntime.Shared;
        _agentRuntimes = agentRuntimes ?? new AgentRuntimeRegistry(copilotService, dataStore.Data.Settings);
        FeatureRunner = new(dataStore.Data.Settings, _agentRuntimes);
        ByokApiKeyModeOptions =
        [
            new(ByokApiKeyMode.None, Loc.Settings_Byok_ApiKeyMode_None),
            new(ByokApiKeyMode.EnvVar, Loc.Settings_Byok_ApiKeyMode_EnvVar),
            new(ByokApiKeyMode.Stored, Loc.Settings_Byok_ApiKeyMode_Stored),
            .. IsByokCredentialStoreSupported
                ? [new ByokApiKeyModeOption(ByokApiKeyMode.CredentialStore, Loc.Settings_Byok_ApiKeyMode_CredentialStore)]
                : Array.Empty<ByokApiKeyModeOption>(),
        ];
        _byokVisionDefaultOption = new ByokVisionModeOption(null, FormatByokVisionDefaultLabel(defaultSupportsVision: null));
        _byokVisionOnOption = new ByokVisionModeOption(true, Loc.Settings_Byok_SupportsVision_On);
        _byokVisionOffOption = new ByokVisionModeOption(false, Loc.Settings_Byok_SupportsVision_Off);
        ByokVisionModeOptions = [_byokVisionDefaultOption, _byokVisionOnOption, _byokVisionOffOption];
        _selectedByokVisionModeOption = _byokVisionDefaultOption;
        var s = dataStore.Data.Settings;

        // General
        _deviceName = s.DeviceName;
        _hubEnabled = s.HubEnabled;
        _hubDiscoverable = s.IsDiscoverable;
        _remoteAccessEnabled = s.RemoteAccessEnabled;
        _deviceNetwork = s.DeviceNetwork;
        _userName = s.UserName ?? "";
        _userSexIndex = s.UserSex switch { "male" => 0, "female" => 1, _ => 2 };
        _launchAtStartup = s.LaunchAtStartup;
        _startMinimized = s.StartMinimized;
        _minimizeToTray = s.MinimizeToTray;
        _globalHotkey = s.GlobalHotkey;
        _notificationsEnabled = s.NotificationsEnabled;
        _offerCopiedCapabilities = s.OfferCopiedCapabilities;

        // Appearance
        _isDarkTheme = s.IsDarkTheme;
        _followSystemTheme = s.FollowSystemTheme;
        _accentColor = Lumi.Services.Appearance.AccentPalettes.Normalize(s.AccentColor);
        _windowMaterial = Lumi.Services.Appearance.WindowMaterials.Normalize(s.WindowMaterial);
        _presenceBrightness = NormalizePresenceBrightness(s.PresenceBrightness);
        _isCompactDensity = s.IsCompactDensity;
        _uiScalePercent = s.LegacyFontSize > 0
            ? UiScaleService.MigrateLegacyFontSize(s.LegacyFontSize)
            : UiScaleService.NormalizeScalePercent(s.UiScalePercent);
        _uiScalePreviewLevelIndex = UiScaleService.GetLevelIndex(_uiScalePercent);
        s.UiScalePercent = _uiScalePercent;
        s.LegacyFontSize = 0;
        _showAmbientPresence = s.ShowAmbientPresence;
        _animatePresenceWhileWorking = s.AnimatePresenceWhileWorking;
        _showAnimations = s.ShowAnimations;

        // Chat
        _sendWithEnter = s.SendWithEnter;
        _showTimestamps = s.ShowTimestamps;
        _showToolCalls = s.ShowToolCalls;
        _showReasoning = s.ShowReasoning;
        _expandReasoningWhileStreaming = s.ExpandReasoningWhileStreaming;
        _autoGenerateTitles = s.AutoGenerateTitles;
        _suggestFollowUps = s.SuggestFollowUps;
        _enableProgrammaticToolCalling = s.EnableProgrammaticToolCalling;
        _idleSessionTimeoutMinutes = s.IdleSessionTimeoutMinutes;
        InitializePersonalSkillDirectories(s);
        InitializePermissions(s);
        InitializeSandbox(s);
        InitializePhoneNotifications(s);
        InitializeAppearanceOptions();

        // AI
        _preferredModel = s.PreferredModel;
        _backgroundModel = CopilotService.NormalizeBackgroundModel(s.BackgroundModel);
        _reasoningEffort = s.ReasoningEffort;
        _responseDetail = s.ResponseDetail;
        ResponseDetailOptions =
        [
            new(ResponseDetailLevel.Concise, Loc.Get("Settings_ResponseDetail_Concise")),
            new(ResponseDetailLevel.Balanced, Loc.Get("Settings_ResponseDetail_Balanced")),
            new(ResponseDetailLevel.Detailed, Loc.Get("Settings_ResponseDetail_Detailed"))
        ];
        _promptDetail = s.PromptDetail;
        PromptDetailOptions =
        [
            new(PromptDetailLevel.Full, Loc.Get("Settings_PromptDetail_Full")),
            new(PromptDetailLevel.Minimal, Loc.Get("Settings_PromptDetail_Minimal"))
        ];
        PromptDetailOverrideOptions =
        [
            new(null, Loc.Get("Settings_PromptDetail_Inherit")),
            new(PromptDetailLevel.Full, Loc.Get("Settings_PromptDetail_Full")),
            new(PromptDetailLevel.Minimal, Loc.Get("Settings_PromptDetail_Minimal"))
        ];
        _contextWindowTier = string.IsNullOrWhiteSpace(s.ContextWindowTier)
            ? ModelContextWindowTiers.Default
            : s.ContextWindowTier;
        _globalCustomInstructions = s.GlobalCustomInstructions ?? "";
        if (!string.IsNullOrWhiteSpace(_preferredModel))
            AvailableModels.Add(_preferredModel);
        // Seed the picker with any BYOK tokens saved in settings so they're visible immediately,
        // before the first refresh from Copilot. Without this, the picker shows only the seeded
        // PreferredModel until RefreshCopilotStateAsync completes.
        foreach (var byokToken in (s.ByokModels ?? new List<ByokModel>())
                     .Where(m => m.IsEnabled)
                     .Select(ByokConfigHelper.BuildModelToken)
                     .Where(token => !string.IsNullOrWhiteSpace(token) && !AvailableModels.Contains(token)))
        {
            AvailableModels.Add(byokToken);
        }
        _aiFeatureCatalogModels = AvailableModels.ToArray();
        UpdateQualityLevels(_preferredModel);
        UpdateContextWindowTiers(_preferredModel);

        // BYOK
        var coercedUnsupportedCredentialStore = false;
        foreach (var e in s.ByokEndpoints ?? new List<ByokEndpoint>())
        {
            ByokConfigHelper.NormalizeEndpoint(e);
            if (e.ApiKeyMode == ByokApiKeyMode.CredentialStore && !IsByokCredentialStoreSupported)
            {
                e.ApiKeyMode = ByokApiKeyMode.EnvVar;
                coercedUnsupportedCredentialStore = true;
            }
            ByokEndpoints.Add(e);
        }
        foreach (var m in s.ByokModels ?? new List<ByokModel>())
        {
            ByokConfigHelper.NormalizeModel(m);
            ByokModels.Add(m);
        }
        // Sync back any normalization to the data store so persisted data is canonical.
        SyncByokToDataStore();
        ByokValidationMessage = coercedUnsupportedCredentialStore
            ? Loc.Settings_Byok_CredentialStoreUnsupported
            : null;
        IsByokValidationVisible = coercedUnsupportedCredentialStore;
        if (coercedUnsupportedCredentialStore)
            Save();

        // BYOK privacy guard
        _useBYOKOnly = s.UseBYOKOnly;
        InitializeImageGeneration(s);

        // MCP
        _useMcpProxy = s.UseMcpProxy;
        _useLazyMcpInitialization = s.UseLazyMcpInitialization;
        _mcpToolTimeoutSeconds = s.McpToolTimeoutSeconds;

        // Privacy
        _enableMemoryAutoSave = s.EnableMemoryAutoSave;
        _enableMemoryAutoMaintenance = s.EnableMemoryAutoMaintenance;
        _enableDailyBriefs = s.EnableDailyBriefs;
        _autoSaveChats = s.AutoSaveChats;
        RefreshBrowserCookieStatus();

        // Language
        var langEntry = Loc.AvailableLanguages.FirstOrDefault(l => l.Code == Loc.NormalizeLanguage(s.Language));
        _selectedLanguage = langEntry.Code is not null
            ? $"{langEntry.DisplayName} ({langEntry.Code})"
            : $"English (en)";

        // Wire update status changes
        _updateService.StatusChanged += OnUpdateStatusChanged;
        _dataStore.AppearanceSettingsChanged += OnAppearanceSettingsChanged;
        _dataStore.UpdatePreferenceChanged += OnUpdatePreferenceChanged;
        ApplyUpdateStatus(_updateService.CurrentStatus);
        EasyConnect = new EasyConnectViewModel(dataStore, copilotService,
            _secureKeyStore ?? Lumi.Services.Byok.SecureKeyStoreFactory.Instance, OnEasyConnectSaved)
        {
            CopilotModels = () => AvailableModels.ToList(),
            ShowsGitHubAccountUsage = true,
            Agents = new AgentConnectViewModel(dataStore, _agentRuntimes) { SetDefault = SetDefaultAgent },
        };
        _agentRuntimes.Changed += NotifyDefaultModelChanged;
        AvailableModels.CollectionChanged += (_, _) =>
        {
            EasyConnect.NotifyCopilotModelsChanged();
            RebuildModelOptions();
        };
        RebuildModelOptions();
        _dataStore.PersonalSkillDirectoriesChanged += OnPersonalSkillDirectoriesChanged;
    }

    public void Dispose()
    {
        _personalSkillDirectoriesDisposed = true;
        _dataStore.PersonalSkillDirectoriesChanged -= OnPersonalSkillDirectoriesChanged;
        _agentRuntimes.Changed -= NotifyDefaultModelChanged;
        EasyConnect.Dispose();
        DisposeImageGeneration();
        _updateService.StatusChanged -= OnUpdateStatusChanged;
        _dataStore.AppearanceSettingsChanged -= OnAppearanceSettingsChanged;
        _dataStore.UpdatePreferenceChanged -= OnUpdatePreferenceChanged;
        DisposeRemoteState();
    }

    private void OnEasyConnectSaved()
    {
        var settings = _dataStore.Data.Settings;
        SelectedByokEndpoint = null;
        SelectedByokModel = null;
        ByokEndpoints.Clear();
        foreach (var endpoint in settings.ByokEndpoints)
            ByokEndpoints.Add(endpoint);
        ByokModels.Clear();
        foreach (var model in settings.ByokModels)
            ByokModels.Add(model);
        PreferredModel = settings.PreferredModel;
        UseBYOKOnly = settings.UseBYOKOnly;
        NotifyDefaultModelChanged();
        ByokConfigurationChanged?.Invoke();
        DefaultAgentChanged?.Invoke();
    }

    // Another Settings window changed a look setting that every window shares; this one shows it.
    private void OnAppearanceSettingsChanged(object? source)
    {
        if (ReferenceEquals(source, this))
            return;

        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => OnAppearanceSettingsChanged(source));
            return;
        }

        var settings = _dataStore.Data.Settings;
        _isSynchronizingAppearance = true;
        try
        {
            ShowAmbientPresence = settings.ShowAmbientPresence;
            AnimatePresenceWhileWorking = settings.AnimatePresenceWhileWorking;
            PresenceBrightness = settings.PresenceBrightness;
            AccentColor = settings.AccentColor;
            WindowMaterial = settings.WindowMaterial;
        }
        finally
        {
            _isSynchronizingAppearance = false;
        }
        NotifyModified();
    }

    private void OnUpdateStatusChanged(UpdateStatus status)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            ApplyUpdateStatus(status);
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ApplyUpdateStatus(_updateService.CurrentStatus));
    }

    private void OnUpdatePreferenceChanged()
    {
        OnPropertyChanged(nameof(IncludePrereleases));
        OnPropertyChanged(nameof(IsIncludePrereleasesModified));
    }

    private void ApplyUpdateStatus(UpdateStatus status)
    {
        IsUpdateStatusIdle = status == UpdateStatus.Idle;
        IsCheckingForUpdate = status == UpdateStatus.Checking;
        IsUpdateAvailable = status == UpdateStatus.UpdateAvailable;
        IsUpdateDownloading = status == UpdateStatus.Downloading;
        IsUpdateReadyToRestart = status == UpdateStatus.ReadyToRestart;
        IsUpdatePreparingToRestart = status == UpdateStatus.PreparingToRestart;
        IsUpdateBlocked = status == UpdateStatus.BlockedByProcesses;
        IsClosingUpdateBlockers = status == UpdateStatus.ClosingBlockingProcesses;
        IsUpdateUpToDate = status == UpdateStatus.UpToDate;
        IsUpdateUnavailableInDev = status == UpdateStatus.NotInstalled;
        HasUpdateError = status == UpdateStatus.Error
            || !string.IsNullOrWhiteSpace(_updateService.ErrorMessage);
        UpdateDownloadProgress = _updateService.DownloadProgress;
        AvailableUpdateVersion = _updateService.AvailableVersion ?? string.Empty;
        UpdateReleaseNotesMarkdown = _updateService.ReleaseNotesMarkdown;
        UpdateReleaseTitle = _updateService.ReleaseTitle;
        UpdateReleasePageUrl = string.IsNullOrWhiteSpace(_updateService.ReleasePageUrl)
            ? UpdateService.ReleasesPageUrl
            : _updateService.ReleasePageUrl;
        UpdatePublishedText = FormatUpdateTimestamp(_updateService.ReleasePublishedAt);
        UpdateLastCheckedText = FormatUpdateTimestamp(_updateService.LastCheckedAt);
        UpdateBlockingProcesses.Clear();
        foreach (var blocker in _updateService.BlockingProcesses)
            UpdateBlockingProcesses.Add(blocker);
        UpdateBlockerErrorText = string.IsNullOrWhiteSpace(_updateService.BlockerErrorMessage)
            ? string.Empty
            : Loc.Update_BlockerCloseFailed;
        ShouldAutoNavigateToUpdateCenter =
            (status is UpdateStatus.UpdateAvailable
                or UpdateStatus.ReadyToRestart
                or UpdateStatus.BlockedByProcesses)
            && SelectedPageIndex != AboutPageIndex;

        UpdateStatusText = status switch
        {
            UpdateStatus.Idle => string.Empty,
            UpdateStatus.Checking => Loc.Update_Checking,
            UpdateStatus.UpToDate => Loc.Update_UpToDate,
            UpdateStatus.UpdateAvailable => Loc.Get("Update_Available", _updateService.AvailableVersion ?? ""),
            UpdateStatus.Downloading => Loc.Get("Update_Downloading", _updateService.DownloadProgress),
            UpdateStatus.ReadyToRestart => string.IsNullOrWhiteSpace(_updateService.ErrorMessage)
                ? Loc.Update_ReadyToRestart
                : $"{Loc.Update_Error}: {_updateService.ErrorMessage}",
            UpdateStatus.PreparingToRestart => Loc.Update_PreparingRestart,
            UpdateStatus.BlockedByProcesses => Loc.Update_BlockedByProcesses,
            UpdateStatus.ClosingBlockingProcesses => Loc.Update_ClosingBlockers,
            UpdateStatus.Error => string.IsNullOrWhiteSpace(_updateService.ErrorMessage)
                ? Loc.Update_Error
                : $"{Loc.Update_Error}: {_updateService.ErrorMessage}",
            UpdateStatus.NotInstalled => Loc.Update_DevMode,
            _ => ""
        };

        RaiseUpdatePresentationPropertiesChanged();

        if (!_dataStore.Data.Settings.NotificationsEnabled)
            return;

        // System notification when an update needs attention and the window is minimized/inactive
        if (status == UpdateStatus.UpdateAvailable)
        {
            if ((!IncludePrereleases && UpdateService.IsPrereleaseVersion(AvailableUpdateVersion))
                || !TryMarkUpdateNotificationShown("available"))
                return;

            NotificationService.ShowIfInactive(
                Loc.Update_NotificationTitle,
                Loc.Get("Update_NotificationBody", _updateService.AvailableVersion ?? ""));
        }
        else if (status == UpdateStatus.ReadyToRestart)
        {
            if (!TryMarkUpdateNotificationShown("ready"))
                return;

            NotificationService.ShowIfInactive(
                Loc.Update_NotificationReadyTitle,
                Loc.Get("Update_NotificationReadyBody", _updateService.AvailableVersion ?? ""));
        }
    }

    public void OpenUpdateCenter()
    {
        ShouldAutoNavigateToUpdateCenter = false;
        SelectedPageIndex = AboutPageIndex;
    }

    private void OnUpdateStateInputsChanged()
    {
        OnPropertyChanged(nameof(IsCheckButtonVisible));
        RaiseUpdatePresentationPropertiesChanged();
    }

    private void RaiseUpdatePresentationPropertiesChanged()
    {
        OnPropertyChanged(nameof(HasPendingUpdate));
        OnPropertyChanged(nameof(HasUpdateAttention));
        OnPropertyChanged(nameof(IsRestartStage));
        OnPropertyChanged(nameof(ShouldShowUpdateBanner));
        OnPropertyChanged(nameof(ShouldShowUpdateBadge));
        OnPropertyChanged(nameof(IsUpdateBlockerDialogOpen));
        OnPropertyChanged(nameof(CanCloseAnyUpdateBlocker));
        OnPropertyChanged(nameof(UpdateBlockerDialogDescription));
        OnPropertyChanged(nameof(HasAvailableUpdateVersion));
        OnPropertyChanged(nameof(HasReleaseNotes));
        OnPropertyChanged(nameof(IsUpdateReleaseNotesVisible));
        OnPropertyChanged(nameof(CanOpenReleasePage));
        OnPropertyChanged(nameof(UpdateReleaseNotesHeading));
        OnPropertyChanged(nameof(UpdateReleaseNotesDisplayMarkdown));
        OnPropertyChanged(nameof(OpenReleasePageButtonText));
        OnPropertyChanged(nameof(UpdateStatusBadgeText));
        OnPropertyChanged(nameof(UpdateSidebarBadgeText));
        OnPropertyChanged(nameof(UpdateHeroTitle));
        OnPropertyChanged(nameof(UpdateHeroDescription));
    }

    private string GetUpdateVersionDisplay()
        => HasAvailableUpdateVersion ? AvailableUpdateVersion : AppVersion;

    private bool TryMarkUpdateNotificationShown(string stage)
    {
        var version = GetUpdateVersionDisplay();
        var token = $"{stage}:{version}";
        if (string.Equals(_lastUpdateNotificationToken, token, StringComparison.Ordinal))
            return false;

        _lastUpdateNotificationToken = token;
        return true;
    }

    private bool IsUpdateBannerDismissed
        => string.Equals(
            _dataStore.Data.Settings.DismissedUpdateBannerToken,
            GetUpdateBannerDismissToken(),
            StringComparison.Ordinal);

    private string GetUpdateBannerDismissToken()
    {
        if (!HasPendingUpdate)
            return string.Empty;

        var stage = IsRestartStage
            ? "ready"
            : "pending";
        var version = HasAvailableUpdateVersion ? AvailableUpdateVersion.Trim() : AppVersion;
        return $"{stage}:{version}";
    }

    private static string FormatUpdateTimestamp(DateTimeOffset? timestamp)
        => timestamp?.ToLocalTime().ToString("g", Loc.Culture) ?? string.Empty;

    // ── Auto-save on every property change + notify IsModified ──

    partial void OnUserNameChanged(string value) { _dataStore.Data.Settings.UserName = value.Trim(); Save(); NotifyProfileChanged(); }
    partial void OnUserSexIndexChanged(int value)
    {
        _dataStore.Data.Settings.UserSex = value switch { 0 => "male", 1 => "female", _ => null };
        Save();
        OnPropertyChanged(nameof(IsSexMale));
        OnPropertyChanged(nameof(IsSexFemale));
        OnPropertyChanged(nameof(IsSexUnspecified));
    }
    partial void OnLaunchAtStartupChanged(bool value) { _dataStore.Data.Settings.LaunchAtStartup = value; Save(); Views.MainWindow.ApplyLaunchAtStartup(value); NotifyModified(); }
    partial void OnStartMinimizedChanged(bool value) { _dataStore.Data.Settings.StartMinimized = value; Save(); NotifyModified(); }
    partial void OnMinimizeToTrayChanged(bool value)
    {
        _dataStore.Data.Settings.MinimizeToTray = value;
        Save();
        NotifyModified();
        if (Avalonia.Application.Current is App app)
            app.SetupTrayIcon(value);
    }
    partial void OnGlobalHotkeyChanged(string value)
    {
        _dataStore.Data.Settings.GlobalHotkey = value;
        Save();
        NotifyModified();
        if (Avalonia.Application.Current is App app)
            app.UpdateGlobalHotkey(value);
    }
    partial void OnNotificationsEnabledChanged(bool value) { _dataStore.Data.Settings.NotificationsEnabled = value; Save(); NotifyModified(); }
    partial void OnOfferCopiedCapabilitiesChanged(bool value) { _dataStore.Data.Settings.OfferCopiedCapabilities = value; Save(); NotifyModified(); }
    private async Task DismissPrereleaseOfferAsync()
    {
        try
        {
            await _updateService.DismissPrereleaseOfferAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Settings] Failed to clear the pre-release offer: {ex.Message}");
        }
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        // Choosing light or dark anywhere (Settings, the welcome tour) stops following the system.
        if (!_isApplyingSystemTheme)
        {
            _dataStore.Data.Settings.FollowSystemTheme = false;
            if (FollowSystemTheme)
                FollowSystemTheme = false;
        }

        _dataStore.Data.Settings.IsDarkTheme = value;
        Save();
        SettingsChanged?.Invoke();
        RefreshAccentSwatches();
        NotifyThemeSelectionChanged();
        NotifyModified();
    }
    partial void OnIsCompactDensityChanged(bool value) { _dataStore.Data.Settings.IsCompactDensity = value; Save(); SettingsChanged?.Invoke(); OnPropertyChanged(nameof(IsComfortableDensity)); NotifyModified(); }
    partial void OnUiScalePercentChanged(int value)
    {
        if (_isSynchronizingUiScaleFromApplication)
        {
            SynchronizeUiScalePreview(value);
            NotifyModified();
            return;
        }

        var normalizedScalePercent = UiScaleService.NormalizeScalePercent(value);
        if (value != normalizedScalePercent)
        {
            UiScalePercent = normalizedScalePercent;
            return;
        }

        _dataStore.Data.Settings.UiScalePercent = value;
        _dataStore.Data.Settings.LegacyFontSize = 0;
        if (Avalonia.Application.Current is App app)
            app.ApplyUiScaleFromSettings(this, value);
        else
            UiScaleService.Apply(value);

        SynchronizeUiScalePreview(value);
        Save();
        SettingsChanged?.Invoke();
        NotifyModified();
    }

    private void SynchronizeUiScalePreview(int scalePercent)
    {
        var levelIndex = UiScaleService.GetLevelIndex(scalePercent);
        if (UiScalePreviewLevelIndex != levelIndex)
            UiScalePreviewLevelIndex = levelIndex;
        OnPropertyChanged(nameof(UiScaleLevelIndex));
    }

    partial void OnShowAmbientPresenceChanged(bool value)
    {
        if (_isSynchronizingAppearance)
            return;

        AmbientPresenceChanged?.Invoke(value);
        _dataStore.Data.Settings.ShowAmbientPresence = value;
        _dataStore.NotifyAppearanceSettingsChanged(this);
        Save();
        SettingsChanged?.Invoke();
        NotifyModified();
    }
    partial void OnAnimatePresenceWhileWorkingChanged(bool value)
    {
        if (_isSynchronizingAppearance)
            return;

        PresenceAnimationChanged?.Invoke(value);
        _dataStore.Data.Settings.AnimatePresenceWhileWorking = value;
        _dataStore.NotifyAppearanceSettingsChanged(this);
        Save();
        SettingsChanged?.Invoke();
        NotifyModified();
    }
    partial void OnShowAnimationsChanged(bool value) { _dataStore.Data.Settings.ShowAnimations = value; Save(); SettingsChanged?.Invoke(); NotifyModified(); NeedsRestart = true; }

    partial void OnSendWithEnterChanged(bool value) { _dataStore.Data.Settings.SendWithEnter = value; Save(); SettingsChanged?.Invoke(); OnPropertyChanged(nameof(IsSendWithCtrlEnter)); NotifyModified(); }
    partial void OnShowTimestampsChanged(bool value) { _dataStore.Data.Settings.ShowTimestamps = value; Save(); SettingsChanged?.Invoke(); NotifyModified(); }
    partial void OnShowToolCallsChanged(bool value) { _dataStore.Data.Settings.ShowToolCalls = value; Save(); SettingsChanged?.Invoke(); NotifyModified(); }
    partial void OnShowReasoningChanged(bool value) { _dataStore.Data.Settings.ShowReasoning = value; Save(); SettingsChanged?.Invoke(); NotifyModified(); }
    partial void OnExpandReasoningWhileStreamingChanged(bool value) { _dataStore.Data.Settings.ExpandReasoningWhileStreaming = value; Save(); NotifyModified(); }
    partial void OnAutoGenerateTitlesChanged(bool value) { _dataStore.Data.Settings.AutoGenerateTitles = value; Save(); NotifyModified(); }
    partial void OnSuggestFollowUpsChanged(bool value) { _dataStore.Data.Settings.SuggestFollowUps = value; Save(); NotifyModified(); }
    partial void OnEnableProgrammaticToolCallingChanged(bool value)
    {
        _dataStore.Data.Settings.EnableProgrammaticToolCalling = value;
        Save();
    }

    partial void OnGlobalCustomInstructionsChanged(string value)
    {
        _dataStore.Data.Settings.GlobalCustomInstructions = value;
        Save();
        SystemPromptSettingsChanged?.Invoke();
        NotifyModified();
    }

    partial void OnResponseDetailChanging(ResponseDetailLevel value)
    {
        if (!Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown response detail.");
    }

    partial void OnResponseDetailChanged(ResponseDetailLevel value)
    {
        _dataStore.Data.Settings.ResponseDetail = value;
        Save();
        SettingsChanged?.Invoke();
        NotifyModified();
    }

    partial void OnPromptDetailChanging(PromptDetailLevel value)
    {
        if (!Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown prompt detail.");
    }

    partial void OnPromptDetailChanged(PromptDetailLevel value)
    {
        _dataStore.Data.Settings.PromptDetail = value;
        Save();
        SettingsChanged?.Invoke();
        NotifyModified();
    }

    private void UpdateQualityLevels(string? modelId)
    {
        QualityLevels = CopilotModelCatalog.GetAutoTierQualityLevels(modelId, _modelOptionMetadata.Keys)
            ?? ModelSelectionHelper.GetQualityLevels(modelId, _modelReasoningEfforts);
        SyncSelectedQualityFromState(modelId);
    }

    private void UpdateContextWindowTiers(string? modelId)
    {
        ContextWindowTiers = ModelSelectionHelper.GetContextWindowTiers(modelId, _modelsWithLongContext);
        SyncSelectedContextWindowTierFromState(modelId);
    }

    private string? GetSelectedReasoningEffort()
    {
        if (CopilotModelCatalog.IsAutoSelection(PreferredModel))
            return null;
        var explicitEffort = ModelSelectionHelper.DisplayToEffort(SelectedQuality);
        if (!string.IsNullOrWhiteSpace(explicitEffort))
        {
            return ModelSelectionHelper.NormalizeEffort(
                explicitEffort,
                PreferredModel,
                _modelReasoningEfforts,
                _modelDefaultEfforts);
        }

        return ModelSelectionHelper.NormalizeEffort(
            string.IsNullOrWhiteSpace(ReasoningEffort) ? null : ReasoningEffort,
            PreferredModel,
            _modelReasoningEfforts,
            _modelDefaultEfforts);
    }

    private string? GetSelectedContextWindowTier()
    {
        var explicitTier = ModelSelectionHelper.DisplayToContextWindowTier(SelectedContextWindowTier);
        if (!string.IsNullOrWhiteSpace(explicitTier))
            return ModelSelectionHelper.NormalizeContextWindowTier(explicitTier, PreferredModel, _modelsWithLongContext);

        return ModelSelectionHelper.NormalizeContextWindowTier(
            string.IsNullOrWhiteSpace(ContextWindowTier) ? ModelContextWindowTiers.Default : ContextWindowTier,
            PreferredModel,
            _modelsWithLongContext);
    }

    private void SyncSelectedQualityFromState(string? modelId = null, string? preferredEffort = null)
    {
        if (QualityLevels is null)
        {
            SetSelectedQualityValue(null);
            return;
        }

        var selectedModelId = modelId ?? PreferredModel;
        if (CopilotModelCatalog.GetAutoTierQuality(selectedModelId, _modelOptionMetadata.Keys,
                defaultAutoTier: _defaultAutoTier) is { } tierQuality)
        {
            SetSelectedQualityValue(tierQuality);
            return;
        }
        var effectiveEffort = preferredEffort;
        if (string.IsNullOrWhiteSpace(effectiveEffort)
            && Lumi.Services.ByokConfigHelper.IsByokModel(selectedModelId)
            && _modelDefaultEfforts.TryGetValue(selectedModelId!, out var byokDefaultEffort))
        {
            effectiveEffort = byokDefaultEffort;
        }

        var display = ModelSelectionHelper.ResolveSelectedQualityDisplay(
            effectiveEffort ?? (string.IsNullOrWhiteSpace(ReasoningEffort) ? null : ReasoningEffort),
            selectedModelId,
            _modelReasoningEfforts,
            _modelDefaultEfforts);

        SetSelectedQualityValue(display);
    }

    private void SyncSelectedContextWindowTierFromState(string? modelId = null, string? preferredTier = null)
    {
        if (ContextWindowTiers is null)
        {
            SetSelectedContextWindowTierValue(null);
            return;
        }

        var display = ModelSelectionHelper.ResolveSelectedContextWindowTierDisplay(
            preferredTier ?? (string.IsNullOrWhiteSpace(ContextWindowTier) ? ModelContextWindowTiers.Default : ContextWindowTier),
            modelId ?? PreferredModel,
            _modelsWithLongContext);

        SetSelectedContextWindowTierValue(display);
    }

    private void SetSelectedQualityValue(string? value)
    {
        if (SelectedQuality == value)
            return;

        _suppressSelectedQualitySync = true;
        SelectedQuality = value;
        _suppressSelectedQualitySync = false;
    }

    private void SetSelectedContextWindowTierValue(string? value)
    {
        if (SelectedContextWindowTier == value)
            return;

        _suppressSelectedContextWindowTierSync = true;
        SelectedContextWindowTier = value;
        _suppressSelectedContextWindowTierSync = false;
    }

    partial void OnPreferredModelChanged(string value)
    {
        _dataStore.Data.Settings.PreferredModel = value;
        if (_dataStore.Data.Settings.CopilotPrimaryAccount is not null && _copilotService.CachedModelCatalog is { } catalog)
            _automaticBackgroundModel = CopilotService.SelectAutomaticBackgroundModel(
                catalog.Models, _dataStore.Data.Settings, catalog.DefaultAccountId);
        if (!string.IsNullOrWhiteSpace(value) && !AvailableModels.Contains(value))
            AvailableModels.Add(value);

        UpdateQualityLevels(value);
        UpdateContextWindowTiers(value);
        var resolvedEffort = GetSelectedReasoningEffort() ?? string.Empty;
        if (!Lumi.Services.ByokConfigHelper.IsByokModel(value)
            && !CopilotModelCatalog.IsAutoSelection(value) && ReasoningEffort != resolvedEffort)
        {
            ReasoningEffort = resolvedEffort;
            return;
        }

        Save();
        NotifyModified();
    }

    partial void OnBackgroundModelChanged(string value)
    {
        var normalized = CopilotService.NormalizeBackgroundModel(value);
        if (value != normalized)
        {
            BackgroundModel = normalized;
            return;
        }

        _dataStore.Data.Settings.BackgroundModel = normalized;
        if (!AvailableBackgroundModels.Contains(normalized))
            AvailableBackgroundModels.Add(normalized);
        OnPropertyChanged(nameof(BackgroundQualityLevels));
        OnPropertyChanged(nameof(SelectedBackgroundQuality));
        RefreshAiFeatures();
        Save();
        NotifyModified();
    }

    partial void OnSelectedQualityChanged(string? value)
    {
        if (!_suppressSelectedQualitySync)
            ApplySelectedQuality(value);
    }

    internal void SelectDefaultQuality(string quality)
    {
        SetSelectedQualityValue(quality);
        ApplySelectedQuality(quality);
    }

    private void ApplySelectedQuality(string? value)
    {
        if (CopilotModelCatalog.GetAutoTierQualityLevels(PreferredModel, _modelOptionMetadata.Keys) is not null)
        {
            if (CopilotModelCatalog.ResolveAutoTierQuality(PreferredModel, value, _modelOptionMetadata.Keys) is { } selection)
                PreferredModel = selection;
            else
            {
                Debug.WriteLine($"[Lumi] Unsupported default Fusion effort selection: {value}");
                SyncSelectedQualityFromState();
            }
            return;
        }

        var resolvedEffort = GetSelectedReasoningEffort() ?? string.Empty;
        if (ReasoningEffort != resolvedEffort)
        {
            ReasoningEffort = resolvedEffort;
            return;
        }

        Save();
        NotifyModified();
    }

    partial void OnSelectedContextWindowTierChanged(string? value)
    {
        if (_suppressSelectedContextWindowTierSync)
            return;

        var resolvedTier = GetSelectedContextWindowTier();
        if (resolvedTier is null)
            return;

        if (ContextWindowTier != resolvedTier)
        {
            ContextWindowTier = resolvedTier;
            return;
        }

        Save();
        NotifyModified();
    }

    partial void OnReasoningEffortChanged(string value)
    {
        _dataStore.Data.Settings.ReasoningEffort = value;
        SyncSelectedQualityFromState(PreferredModel, value);
        Save();
        NotifyModified();
    }

    partial void OnUseMcpProxyChanged(bool value) { _dataStore.Data.Settings.UseMcpProxy = value; Save(); NotifyModified(); }
    partial void OnUseLazyMcpInitializationChanged(bool value) { _dataStore.Data.Settings.UseLazyMcpInitialization = value; Save(); NotifyModified(); }

    private bool CanRefreshMcpTools() => UseMcpProxy;

    [RelayCommand(CanExecute = nameof(CanRefreshMcpTools))]
    private async Task RefreshMcpTools()
    {
        McpDiscoveryRefreshStatus = "";
        try
        {
            await _mcpProxyRuntime.RefreshDiscoveryAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Settings] MCP discovery refresh failed: {0}", ex.Message);
            McpDiscoveryRefreshStatus = string.Format(Loc.SettingError_RefreshMcpTools, ex.Message);
            return;
        }
        McpDiscoveryRefreshRequested?.Invoke();
        McpDiscoveryRefreshStatus = Loc.SettingStatus_RefreshMcpTools;
    }

    partial void OnUseBYOKOnlyChanged(bool value)
    {
        _dataStore.Data.Settings.UseBYOKOnly = value;
        // Keep the CopilotService chokepoint in sync with the live flag.
        _copilotService.SetSettingsProvider(() => _dataStore.Data.Settings, _secureKeyStore);
        Save();
        NotifyModified();
        SyncImageGenerationOptions();
    }

    partial void OnContextWindowTierChanged(string value)
    {
        var tier = string.IsNullOrWhiteSpace(value) ? ModelContextWindowTiers.Default : value;
        _dataStore.Data.Settings.ContextWindowTier = tier;
        SyncSelectedContextWindowTierFromState(PreferredModel, tier);
        Save();
        NotifyModified();
    }

    public void SyncDefaultModelSelectionFromChat(string model, string? reasoningEffort, string? contextWindowTier)
    {
        if (string.IsNullOrWhiteSpace(model))
            return;

        var normalizedEffort = CopilotModelCatalog.IsAutoSelection(model)
            ? reasoningEffort ?? ReasoningEffort
            : Lumi.Services.ByokConfigHelper.IsByokModel(model)
            ? reasoningEffort ?? string.Empty
            : ModelSelectionHelper.NormalizeEffort(
                reasoningEffort,
                model,
                _modelReasoningEfforts,
                _modelDefaultEfforts) ?? string.Empty;

        if (PreferredModel != model)
            PreferredModel = model;

        if (ReasoningEffort != normalizedEffort)
            ReasoningEffort = normalizedEffort;

        if (!string.IsNullOrWhiteSpace(contextWindowTier) && ContextWindowTier != contextWindowTier)
            ContextWindowTier = contextWindowTier;
    }

    public void UpdateAvailableModels(System.Collections.Generic.List<string> models)
    {
        ModelSelectionHelper.SyncAvailableModels(AvailableModels, models, PreferredModel);
        _aiFeatureCatalogModels = models.ToArray();
        UpdateQualityLevels(PreferredModel);
        UpdateContextWindowTiers(PreferredModel);
        RebuildModelOptions();
    }

    private void RebuildModelOptions()
    {
        ModelOptionCatalog.SyncOptions(ModelOptions, AvailableModels, _dataStore.Data.Settings, _modelOptionMetadata);
        RebuildDefaultModelOptions();
        SyncAiFeatureModelChoices();
        OnPropertyChanged(nameof(BackgroundQualityLevels));
        OnPropertyChanged(nameof(SelectedBackgroundQuality));
        RefreshAiFeatures();
    }

    /// <summary>
    /// Asks the Copilot service for a fresher model catalog. Bound to the preferred-model picker so
    /// a model released while Lumi was running shows up the moment the user opens the picker; the
    /// service throttles the actual RPC and only publishes a change when the catalog really differs.
    /// </summary>
    [RelayCommand]
    private async Task RefreshModelCatalogAsync()
    {
        RebuildModelOptions();
        try
        {
            await _copilotService.RefreshModelCatalogAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Lumi] Settings model catalog refresh failed: {ex.Message}");
        }
    }

    public void UpdateModelCapabilities(
        List<ModelInfo> models,
        IReadOnlySet<string>? longContextModelIds = null,
        bool merge = false,
        string? defaultAutoTier = null,
        IReadOnlyList<CopilotAccountInfo>? accounts = null,
        string? defaultAccountId = null)
    {
        if (!merge)
        {
            _automaticBackgroundModel = CopilotService.SelectAutomaticBackgroundModel(
                models, _dataStore.Data.Settings, defaultAccountId);
            OnPropertyChanged(nameof(BackgroundModelStatus));
        }

        if (merge)
        {
            foreach (var id in _modelOptionMetadata.Keys.Where(ByokConfigHelper.IsByokModel).ToList())
                _modelOptionMetadata.Remove(id);
        }
        else
        {
            _defaultAutoTier = defaultAutoTier;
            _modelOptionMetadata.Clear();
        }
        foreach (var (id, metadata) in ModelOptionCatalog.BuildMetadata(models, accounts, defaultAccountId))
            _modelOptionMetadata[id] = metadata;
        if (merge)
        {
            foreach (var modelId in _modelReasoningEfforts.Keys
                         .Where(Lumi.Services.ByokConfigHelper.IsByokModel)
                         .ToList())
                _modelReasoningEfforts.Remove(modelId);
            foreach (var modelId in _modelDefaultEfforts.Keys
                         .Where(Lumi.Services.ByokConfigHelper.IsByokModel)
                         .ToList())
                _modelDefaultEfforts.Remove(modelId);

            var mergedLongContextIds = CopyModelIdSet(
                _modelsWithLongContext.Where(static id => !Lumi.Services.ByokConfigHelper.IsByokModel(id)));
            if (longContextModelIds is not null)
                mergedLongContextIds.UnionWith(longContextModelIds);
            _modelsWithLongContext = mergedLongContextIds;
        }
        else
        {
            _modelsWithLongContext = CopyModelIdSet(longContextModelIds);
        }

        ModelSelectionHelper.ApplyModelCapabilities(
            models,
            _modelReasoningEfforts,
            _modelDefaultEfforts,
            replaceExisting: !merge);
        UpdateQualityLevels(PreferredModel);
        UpdateContextWindowTiers(PreferredModel);
        RebuildModelOptions();
    }

    private static HashSet<string> CopyModelIdSet(IEnumerable<string>? modelIds)
        => modelIds?
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // ── BYOK Commands ──

    [RelayCommand]
    private void AddByokEndpoint()
    {
        var endpoint = new ByokEndpoint
        {
            Name = Loc.Settings_Byok_EndpointName,
            ProviderType = "openai",
            BaseUrl = "https://api.openai.com/v1",
            WireApi = "completions",
            // CredentialStore is the secure default when the OS store is available; otherwise fall
            // back to EnvVar (the next most secure option) since CredentialStore would be a no-op.
            ApiKeyMode = IsByokCredentialStoreSupported ? ByokApiKeyMode.CredentialStore : ByokApiKeyMode.EnvVar,
            IsEnabled = true,
        };
        ByokEndpoints.Add(endpoint);
        SelectedByokEndpoint = endpoint;
        SyncByokToDataStore();
        Save();
        NotifyModified();
        ByokConfigurationChanged?.Invoke();
        OnPropertyChanged(nameof(IsByokEndpointSelected));
    }

    [RelayCommand]
    private async Task DeleteByokEndpointAsync()
    {
        var endpoint = SelectedByokEndpoint;
        if (endpoint is null) return;

        // Remove the OS-store entry before mutating the endpoint graph. If this fails, retaining the
        // endpoint gives the user a visible handle to retry instead of orphaning the secret.
        if (_secureKeyStore is { IsSupported: true })
        {
            try
            {
                await _secureKeyStore.DeleteAsync(Lumi.Services.Byok.SecureKeyStoreFactory.EndpointKey(endpoint.Id));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BYOK] CredentialStore clear failed for endpoint {endpoint.Id}: {ex.Message}");
                ByokValidationMessage = Loc.Settings_Byok_CredentialStoreClearFailed;
                IsByokValidationVisible = true;
                return;
            }
        }

        // Cascade only after the credential operation succeeds (or is unsupported).
        var cascade = ByokModels.Where(m => m.EndpointId == endpoint.Id).ToList();
        foreach (var m in cascade)
            ByokModels.Remove(m);

        ByokEndpoints.Remove(endpoint);
        SelectedByokEndpoint = null;
        SyncByokToDataStore();
        Save();
        NotifyModified();
        ByokConfigurationChanged?.Invoke();
        OnPropertyChanged(nameof(IsByokEndpointSelected));
    }

    [RelayCommand]
    private void DuplicateByokEndpoint()
    {
        var source = SelectedByokEndpoint;
        if (source is null || source.FoundryIdentity is not null) return;

        var copy = new ByokEndpoint
        {
            Id = Guid.NewGuid().ToString("N"),
            ConnectionProviderId = source.ConnectionProviderId,
            CredentialExpiresAt = source.CredentialExpiresAt,
            Account = source.Account?.Clone(),
            Name = Loc.Get(nameof(Loc.Settings_Byok_CopyName), source.Name),
            ProviderType = source.ProviderType,
            BaseUrl = source.BaseUrl,
            WireApi = source.WireApi,
            AzureApiVersion = source.AzureApiVersion,
            IsEnabled = source.IsEnabled,
            ApiKeyMode = source.ApiKeyMode,
            ApiKeyEnvVar = source.ApiKeyEnvVar,
            ApiKey = source.ApiKey,
            Headers = source.Headers is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(source.Headers, StringComparer.OrdinalIgnoreCase),
        };
        ByokEndpoints.Add(copy);
        SelectedByokEndpoint = copy;
        SyncByokToDataStore();
        Save();
        NotifyModified();
        ByokConfigurationChanged?.Invoke();
        OnPropertyChanged(nameof(IsByokEndpointSelected));
    }

    /// <summary>
    /// Closes the endpoint editor without deleting the endpoint: simply deselects it
    /// so the detail panel collapses. Pending edits are already persisted to the data store.
    /// </summary>
    [RelayCommand]
    private void CloseByokEndpoint()
    {
        SelectedByokEndpoint = null;
    }

    /// <summary>
    /// Discards the model draft and closes the editor without changing persisted settings.
    /// </summary>
    [RelayCommand]
    private void CloseByokModel()
    {
        IsByokModelEditorOpen = false;
        EditingByokModel = new ByokModel();
        SyncEditingByokVisionState(null);
        EditingByokSupportedReasoningEffortsText = "";
        EditingByokReasoningEffortOptions = [];
        IsEditingExistingByokModel = false;
        if (SelectedByokModel is not null)
            SelectedByokModel = null;
    }

    [RelayCommand]
    private void TestByokEndpoint()
    {
        var endpoint = SelectedByokEndpoint;
        if (endpoint is null)
        {
            ByokValidationMessage = null;
            IsByokValidationVisible = false;
            return;
        }

        var error = ByokConfigHelper.TestEndpoint(endpoint, _secureKeyStore);
        ByokValidationMessage = error is null
            ? Loc.Settings_Byok_TestOk
            : string.Format(Loc.Settings_Byok_TestFail, error);
        IsByokValidationVisible = true;
    }

    [RelayCommand]
    private void AddByokModel()
    {
        var endpointId = SelectedByokEndpoint?.Id ?? ByokEndpoints.FirstOrDefault()?.Id ?? "";
        var model = new ByokModel
        {
            EndpointId = endpointId,
            ModelId = "",
            DisplayName = Loc.Settings_Byok_ModelName,
            IsEnabled = true,
        };
        BeginByokModelEdit(model, isNew: true);
    }

    [RelayCommand]
    private void DeleteByokModel()
    {
        var model = SelectedByokModel;
        if (!IsEditingExistingByokModel || model is null) return;
        ByokModels.Remove(model);
        CloseByokModel();
        SyncByokToDataStore();
        Save();
        NotifyModified();
        ByokConfigurationChanged?.Invoke();
    }

    [RelayCommand]
    private void DuplicateByokModel()
    {
        var source = EditingByokModel ?? SelectedByokModel;
        if (source is null) return;

        var copy = CloneByokModel(source);
        copy.SupportedReasoningEfforts = ParseReasoningEfforts(EditingByokSupportedReasoningEffortsText);
        copy.Id = Guid.NewGuid().ToString("N");
        copy.DisplayName = Loc.Get(nameof(Loc.Settings_Byok_CopyName), copy.DisplayName);
        BeginByokModelEdit(copy, isNew: true);
    }

    [RelayCommand]
    private void SaveByokModel()
    {
        var draft = EditingByokModel;
        if (draft is null)
            return;

        draft.SupportedReasoningEfforts = ParseReasoningEfforts(EditingByokSupportedReasoningEffortsText);
        var endpoint = ByokConfigHelper.FindEndpoint(_dataStore.Data.Settings, draft.EndpointId);
        draft.ReasoningEffortDisabled = !draft.SupportsReasoningEffort
            && endpoint is { ConnectionProviderId: "foundry" }
            && Lumi.Services.Byok.ProviderCatalog.IsFoundryAstra62(draft.ModelId.Trim())
            && (draft.ReasoningEffortDisabled || (IsEditingExistingByokModel && SelectedByokModel is { } original
                && ByokConfigHelper.WithFoundryModelDefaults(original, endpoint).SupportsReasoningEffort));
        ByokConfigHelper.NormalizeModel(draft);

        if (IsEditingExistingByokModel
            && SelectedByokModel is { } existing
            && string.Equals(existing.Id, draft.Id, StringComparison.Ordinal))
        {
            CopyByokModel(existing, draft);
        }
        else
        {
            ByokModels.Add(draft);
            _suppressByokModelEditorOpen = true;
            try
            {
                SelectedByokModel = draft;
            }
            finally
            {
                _suppressByokModelEditorOpen = false;
            }
        }

        SyncByokToDataStore();
        Save();
        NotifyModified();
        IsByokModelEditorOpen = false;
        EditingByokModel = new ByokModel();
        SyncEditingByokVisionState(null);
        EditingByokSupportedReasoningEffortsText = "";
        EditingByokReasoningEffortOptions = [];
        IsEditingExistingByokModel = false;
        SelectedByokModel = null;
        ByokConfigurationChanged?.Invoke();
    }

    partial void OnSelectedByokVisionModeOptionChanged(ByokVisionModeOption? value)
    {
        if (!_suppressByokVisionSync && EditingByokModel is not null && value is not null)
            EditingByokModel.SupportsVisionOverride = value.Value;
    }

    partial void OnEditingByokSupportedReasoningEffortsTextChanged(string value)
        => EditingByokReasoningEffortOptions = ParseReasoningEfforts(value).ToArray();

    private void BeginByokModelEdit(ByokModel model, bool isNew)
    {
        var endpoint = ByokConfigHelper.FindEndpoint(_dataStore.Data.Settings, model.EndpointId);
        EditingByokModel = CloneByokModel(ByokConfigHelper.WithFoundryModelDefaults(model, endpoint));
        _editingByokCatalogVision = (model.EndpointId, model.ModelId.Trim(), model.SupportsVision);
        IsEditingExistingByokModel = !isNew;
        SyncEditingByokVisionState(EditingByokModel);
        EditingByokSupportedReasoningEffortsText = string.Join(", ", EditingByokModel.SupportedReasoningEfforts);
        SelectedByokEndpoint = null;
        IsByokModelEditorOpen = true;
    }

    /// <summary>Names the answer behind Use default only when it is known; otherwise the runtime decides.</summary>
    private static string FormatByokVisionDefaultLabel(bool? defaultSupportsVision)
        => defaultSupportsVision is { } supportsVision
            ? Loc.Get(
                nameof(Loc.Settings_Byok_SupportsVision_Default),
                supportsVision ? Loc.Settings_Byok_SupportsVision_On : Loc.Settings_Byok_SupportsVision_Off)
            : Loc.Settings_Byok_SupportsVision_DefaultUnknown;

    private ByokVisionModeOption ResolveByokVisionOption(bool? value)
        => value switch
        {
            true => _byokVisionOnOption,
            false => _byokVisionOffOption,
            null => _byokVisionDefaultOption,
        };

    private void SyncEditingByokVisionState(ByokModel? model)
    {
        var endpoint = model is null
            ? null
            : ByokEndpoints.FirstOrDefault(item => string.Equals(item.Id, model.EndpointId, StringComparison.Ordinal))
              ?? ByokConfigHelper.FindEndpoint(_dataStore.Data.Settings, model.EndpointId);
        var defaultProbe = model is null
            ? new ByokModel()
            : new ByokModel { EndpointId = model.EndpointId, ModelId = model.ModelId, SupportsVision = model.SupportsVision };
        var defaultSupportsVision = ByokConfigHelper.WithProviderModelDefaults(defaultProbe, endpoint).SupportsVision;

        _byokVisionDefaultOption.DisplayName = FormatByokVisionDefaultLabel(defaultSupportsVision);
        _byokVisionOnOption.DisplayName = Loc.Settings_Byok_SupportsVision_On;
        _byokVisionOffOption.DisplayName = Loc.Settings_Byok_SupportsVision_Off;

        _suppressByokVisionSync = true;
        try
        {
            SelectedByokVisionModeOption = ResolveByokVisionOption(model?.SupportsVisionOverride);
        }
        finally
        {
            _suppressByokVisionSync = false;
        }
    }

    partial void OnEditingByokModelChanging(ByokModel? oldValue, ByokModel? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnEditingByokModelPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnEditingByokModelPropertyChanged;
    }

    partial void OnEditingByokModelChanged(ByokModel? value)
    {
        OnPropertyChanged(nameof(ByokModelTokenLimitWarning));
        OnPropertyChanged(nameof(SelectedEditingByokPromptDetailOption));
    }

    private void OnEditingByokModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ByokModel.DefaultContextWindowTokens)
            or nameof(ByokModel.LongContextWindowTokens)
            or nameof(ByokModel.MaxPromptTokens)
            or nameof(ByokModel.MaxOutputTokens))
        {
            OnPropertyChanged(nameof(ByokModelTokenLimitWarning));
        }
        else if (e.PropertyName is nameof(ByokModel.SupportsVisionOverride) or nameof(ByokModel.EndpointId)
                     or nameof(ByokModel.ModelId)
                 && EditingByokModel is { } visionModel)
        {
            var (endpointId, modelId, catalogVision) = _editingByokCatalogVision;
            visionModel.SupportsVision = visionModel.EndpointId == endpointId && visionModel.ModelId.Trim() == modelId
                ? catalogVision
                : null;
            SyncEditingByokVisionState(visionModel);
        }
        else if (e.PropertyName == nameof(ByokModel.PromptDetail))
        {
            OnPropertyChanged(nameof(SelectedEditingByokPromptDetailOption));
        }
    }

    private static string FormatByokTokenLimitWarning(ByokTokenLimitWarning warning)
        => warning.Kind switch
        {
            ByokTokenLimitWarningKind.LongContextWindowBelowDefault =>
                Loc.Get("Settings_Byok_WarningLongContextBelowDefault"),
            ByokTokenLimitWarningKind.TokenBudgetExceedsContextWindow =>
                Loc.Get(
                    "Settings_Byok_WarningTokenBudgetExceedsContextWindow",
                    warning.ConfiguredTokenBudget ?? 0,
                    string.Equals(warning.ContextTier, ModelContextWindowTiers.LongContext, StringComparison.Ordinal)
                        ? Loc.Get("Settings_Byok_LongContextTier")
                        : Loc.Get("Settings_Byok_DefaultContextTier"),
                    warning.ContextWindowTokens ?? 0),
            _ => string.Empty
        };

    private static List<string> ParseReasoningEfforts(string? value)
        => (value ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static ByokModel CloneByokModel(ByokModel model)
        => new()
        {
            Id = model.Id,
            EndpointId = model.EndpointId,
            ModelId = model.ModelId,
            DisplayName = model.DisplayName,
            IsEnabled = model.IsEnabled,
            SupportsReasoningEffort = model.SupportsReasoningEffort,
            SupportsVision = model.SupportsVision,
            SupportsVisionOverride = model.SupportsVisionOverride,
            ReasoningEffortDisabled = model.ReasoningEffortDisabled,
            SupportedReasoningEfforts = model.SupportedReasoningEfforts?.ToList() ?? [],
            DefaultReasoningEffort = model.DefaultReasoningEffort,
            DefaultContextWindowTokens = model.DefaultContextWindowTokens,
            LongContextWindowTokens = model.LongContextWindowTokens,
            MaxOutputTokens = model.MaxOutputTokens,
            MaxPromptTokens = model.MaxPromptTokens,
            MaxRequestsPerMinute = model.MaxRequestsPerMinute,
            PromptDetail = model.PromptDetail,
        };

    private static void CopyByokModel(ByokModel target, ByokModel source)
    {
        target.EndpointId = source.EndpointId;
        target.ModelId = source.ModelId;
        target.DisplayName = source.DisplayName;
        target.IsEnabled = source.IsEnabled;
        target.SupportsReasoningEffort = source.SupportsReasoningEffort;
        target.SupportsVision = source.SupportsVision;
        target.SupportsVisionOverride = source.SupportsVisionOverride;
        target.ReasoningEffortDisabled = source.ReasoningEffortDisabled;
        target.SupportedReasoningEfforts = source.SupportedReasoningEfforts.ToList();
        target.DefaultReasoningEffort = source.DefaultReasoningEffort;
        target.DefaultContextWindowTokens = source.DefaultContextWindowTokens;
        target.LongContextWindowTokens = source.LongContextWindowTokens;
        target.MaxOutputTokens = source.MaxOutputTokens;
        target.MaxPromptTokens = source.MaxPromptTokens;
        target.MaxRequestsPerMinute = source.MaxRequestsPerMinute;
        target.PromptDetail = source.PromptDetail;
    }

    /// <summary>
    /// Copies the BYOK collections back into <c>_dataStore.Data.Settings</c> so they persist.
    /// The observable collections hold the canonical state while the user is editing.
    /// </summary>
    private void SyncByokToDataStore()
    {
        _dataStore.Data.Settings.ByokEndpoints = ByokEndpoints.ToList();
        _dataStore.Data.Settings.ByokModels = ByokModels.ToList();
    }

    private ByokEndpoint? _subscribedByokEndpoint;
    private bool _suppressByokEndpointPersistence;

    partial void OnSelectedByokEndpointChanged(ByokEndpoint? value)
    {
        OnPropertyChanged(nameof(ByokEditorEndpoint));
        // Unsubscribe from the old endpoint's property changes.
        if (_subscribedByokEndpoint is not null)
            _subscribedByokEndpoint.PropertyChanged -= OnSelectedByokEndpointPropertyChanged;

        _subscribedByokEndpoint = value;

        // Subscribe to the new endpoint so computed visibility flags (Azure? Stored key? Env var?)
        // re-evaluate live when the user edits ProviderType / ApiKeyMode in the editor.
        if (_subscribedByokEndpoint is not null)
            _subscribedByokEndpoint.PropertyChanged += OnSelectedByokEndpointPropertyChanged;

        // Recompute visibility flags and reset the test result banner when switching endpoints.
        OnPropertyChanged(nameof(IsByokEndpointSelected));
        RaiseByokEndpointVisibilityFlags();
        ByokValidationMessage = null;
        IsByokValidationVisible = false;
        // Reset the OS-store entry box (never echoes a stored secret) and probe the store for the
        // "key present" chip on the newly selected endpoint.
        ByokCredentialStoreKeyEntry = null;
        _ = RefreshByokCredentialStoreEntryFlagAsync();
    }

    private void OnSelectedByokEndpointPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Only the fields that affect conditional UI sections need to trigger re-evaluation.
        if (e.PropertyName is nameof(ByokEndpoint.ProviderType)
                              or nameof(ByokEndpoint.ApiKeyMode))
        {
            RaiseByokEndpointVisibilityFlags();
        }

        if (e.PropertyName == nameof(ByokEndpoint.ApiKeyMode))
            OnPropertyChanged(nameof(SelectedByokEndpointApiKeyModeOption));

        if (_suppressByokEndpointPersistence)
            return;

        // Persist any edit to the endpoint back to the data store + notify consumers.
        SyncByokToDataStore();
        Save();
        NotifyModified();
        ByokConfigurationChanged?.Invoke();
    }

    private void RaiseByokEndpointVisibilityFlags()
    {
        OnPropertyChanged(nameof(IsSelectedByokAzure));
        OnPropertyChanged(nameof(IsSelectedByokEntra));
        OnPropertyChanged(nameof(SelectedByokEntraLabel));
        OnPropertyChanged(nameof(IsSelectedByokWireApiVisible));
        OnPropertyChanged(nameof(UsesEnvVarApiKey));
        OnPropertyChanged(nameof(UsesStoredApiKey));
        OnPropertyChanged(nameof(UsesNoApiKey));
        OnPropertyChanged(nameof(UsesCredentialStoreApiKey));
        OnPropertyChanged(nameof(SelectedByokEndpointApiKeyModeOption));
    }

    [RelayCommand]
    private async Task ChangeByokApiKeyModeAsync(ByokApiKeyModeOption? option)
    {
        var endpoint = SelectedByokEndpoint;
        if (endpoint is null || endpoint.FoundryIdentity is not null || option is null || endpoint.ApiKeyMode == option.Value)
            return;

        if (option.Value == ByokApiKeyMode.CredentialStore
            && _secureKeyStore is not { IsSupported: true })
        {
            ByokValidationMessage = Loc.Settings_Byok_CredentialStoreUnsupported;
            IsByokValidationVisible = true;
            OnPropertyChanged(nameof(SelectedByokEndpointApiKeyModeOption));
            return;
        }

        var movePlaintextToCredentialStore = option.Value == ByokApiKeyMode.CredentialStore
            && !string.IsNullOrEmpty(endpoint.ApiKey);
        if (movePlaintextToCredentialStore)
        {
            try
            {
                await _secureKeyStore!.SetAsync(
                    Lumi.Services.Byok.SecureKeyStoreFactory.EndpointKey(endpoint.Id),
                    endpoint.ApiKey);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[Settings] Failed to migrate BYOK key to credential store: {ex.Message}");
                ByokValidationMessage = Loc.Settings_Byok_CredentialStoreMigrationFailed;
                IsByokValidationVisible = true;
                OnPropertyChanged(nameof(SelectedByokEndpointApiKeyModeOption));
                return;
            }
        }

        _suppressByokEndpointPersistence = true;
        try
        {
            if (movePlaintextToCredentialStore)
                endpoint.ApiKey = null;
            endpoint.ApiKeyMode = option.Value;
        }
        finally
        {
            _suppressByokEndpointPersistence = false;
        }

        ByokValidationMessage = null;
        IsByokValidationVisible = false;
        RaiseByokEndpointVisibilityFlags();
        await RefreshByokCredentialStoreEntryFlagAsync();
        SyncByokToDataStore();
        Save();
        NotifyModified();
        ByokConfigurationChanged?.Invoke();
    }

    /// <summary>
    /// Refreshes <see cref="HasByokCredentialStoreEntry"/> for the currently selected endpoint by
    /// probing the OS store. Best-effort; failures leave the flag false.
    /// </summary>
    private async Task RefreshByokCredentialStoreEntryFlagAsync()
    {
        if (_secureKeyStore is not { IsSupported: true } || SelectedByokEndpoint is null)
        {
            HasByokCredentialStoreEntry = false;
            return;
        }

        try
        {
            var existing = await _secureKeyStore.GetAsync(
                Lumi.Services.Byok.SecureKeyStoreFactory.EndpointKey(SelectedByokEndpoint.Id));
            HasByokCredentialStoreEntry = !string.IsNullOrEmpty(existing);
        }
        catch
        {
            HasByokCredentialStoreEntry = false;
        }
    }

    /// <summary>
    /// Writes the <see cref="ByokCredentialStoreKeyEntry"/> value to the OS store for the selected
    /// endpoint. An empty entry is a no-op (use <see cref="ClearByokCredentialStoreKey"/> to remove).
    /// On success the transient entry is cleared so the box returns to its secure 'blank' state.
    /// On failure the entry is preserved and a localized validation message is surfaced so the
    /// user knows the key was not stored; no success notification or configuration-change event
    /// is raised.
    /// </summary>
    [RelayCommand]
    private async Task SaveByokCredentialStoreKeyAsync()
    {
        if (SelectedByokEndpoint is null || _secureKeyStore is not { IsSupported: true })
            return;

        var value = ByokCredentialStoreKeyEntry;
        if (string.IsNullOrEmpty(value))
            return;

        try
        {
            await _secureKeyStore.SetAsync(
                Lumi.Services.Byok.SecureKeyStoreFactory.EndpointKey(SelectedByokEndpoint.Id), value);
        }
        catch (Exception ex)
        {
            // Never log/echo the secret; surface only a generic localized failure.
            Debug.WriteLine($"[BYOK] CredentialStore save failed for endpoint {SelectedByokEndpoint.Id}: {ex.Message}");
            ByokValidationMessage = Loc.Settings_Byok_CredentialStoreSaveFailed;
            IsByokValidationVisible = true;
            return;
        }

        ByokCredentialStoreKeyEntry = null;
        await RefreshByokCredentialStoreEntryFlagAsync();
        NotifyModified();
        ByokConfigurationChanged?.Invoke();
    }

    /// <summary>
    /// Removes the OS-store entry for the selected endpoint. Deleting a missing key is idempotent
    /// and succeeds. Any other store failure surfaces a localized validation message and does not
    /// raise a configuration-change event, so a failed clear cannot look successful.
    /// </summary>
    [RelayCommand]
    private async Task ClearByokCredentialStoreKeyAsync()
    {
        if (SelectedByokEndpoint is null || _secureKeyStore is not { IsSupported: true })
            return;

        try
        {
            await _secureKeyStore.DeleteAsync(
                Lumi.Services.Byok.SecureKeyStoreFactory.EndpointKey(SelectedByokEndpoint.Id));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[BYOK] CredentialStore clear failed for endpoint {SelectedByokEndpoint.Id}: {ex.Message}");
            ByokValidationMessage = Loc.Settings_Byok_CredentialStoreClearFailed;
            IsByokValidationVisible = true;
            return;
        }

        ByokCredentialStoreKeyEntry = null;
        await RefreshByokCredentialStoreEntryFlagAsync();
        NotifyModified();
        ByokConfigurationChanged?.Invoke();
    }

    partial void OnSelectedByokModelChanged(ByokModel? value)
    {
        if (value is not null && !_suppressByokModelEditorOpen)
            BeginByokModelEdit(value, isNew: false);
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        IsSigningIn = true;
        GitHubAuthErrorText = null;
        try
        {
            var signInResult = await _copilotService.SignInAsync();
            if (signInResult != CopilotSignInResult.Success)
            {
                GitHubAuthErrorText = signInResult switch
                {
                    CopilotSignInResult.CliNotFound => Loc.Status_GitHubSignInCliMissing,
                    _ => Loc.Status_GitHubSignInFailed,
                };
                return;
            }

            await RefreshAuthStatusAsync();

            if (!IsAuthenticated)
                GitHubAuthErrorText = Loc.Status_GitHubSignInRefreshFailed;
        }
        catch (OperationCanceledException)
        {
            GitHubAuthErrorText = Loc.Status_GitHubSignInFailed;
        }
        catch (Exception ex)
        {
            GitHubAuthErrorText = string.Format(Loc.Status_GitHubSignInUnexpectedError, ex.Message);
        }
        finally { IsSigningIn = false; }
    }

    public async Task RefreshAuthStatusAsync()
    {
        try
        {
            if (_loginVM is not null)
            {
                if (!await _loginVM.RefreshAsync())
                    return;

                GitHubLogin = _loginVM.GitHubLogin;
                IsAuthenticated = _loginVM.IsAuthenticated;
            }
            else
            {
                var status = await _copilotService.GetAuthStatusAsync();
                GitHubLogin = status.IsAuthenticated == true
                    ? status.Login ?? _copilotService.GetStoredLogin() ?? ""
                    : "";
                IsAuthenticated = status.IsAuthenticated == true;
            }
            if (IsAuthenticated)
                GitHubAuthErrorText = null;
        }
        catch (Exception ex)
        {
            // A failed status RPC is INDETERMINATE: it is not proof of a logout (a brief backend or
            // transport hiccup throws here) and not proof of a valid session. Do not flip the UI
            // either way, and never promote to authenticated from the stored config identity —
            // GetStoredLogin reads `lastLoggedInUser`, which only records the last user who ever
            // signed in, not live auth state, so trusting it would falsely show "signed in" after a
            // real logout. Preserving the last LIVE-confirmed value (set only by the try block
            // above) also avoids spurious connect/disconnect churn in MainViewModel, which mirrors
            // this flag.
            Debug.WriteLine($"[Lumi] Could not check GitHub authentication ({ex.GetType().Name}).");
            return;
        }

        if (!IsAuthenticated)
        {
            ClearCopilotAccountUsage();
            return;
        }

        await RefreshQuotaAsync();
    }

    public async Task RefreshQuotaAsync()
    {
        if (!IsAuthenticated)
            return;

        var refreshVersion = ++_quotaRefreshVersion;
        EasyConnect.IsGitHubUsageLoading = true;
        try
        {
            var quota = await _copilotService.GetAccountQuotaAsync();
            if (refreshVersion == _quotaRefreshVersion)
                EasyConnect.GitHubUsage = CopilotAccountUsage.FromQuota(quota);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Lumi] Could not read Copilot allowance ({ex.GetType().Name}).");
            if (refreshVersion == _quotaRefreshVersion)
                EasyConnect.GitHubUsage = null;
        }
        finally
        {
            if (refreshVersion == _quotaRefreshVersion)
                EasyConnect.IsGitHubUsageLoading = false;
        }

        await EasyConnect.RefreshGitHubAccountQuotasAsync();
    }

    partial void OnEnableMemoryAutoSaveChanged(bool value) { _dataStore.Data.Settings.EnableMemoryAutoSave = value; Save(); SettingsChanged?.Invoke(); NotifyModified(); }
    partial void OnEnableMemoryAutoMaintenanceChanged(bool value) { _dataStore.Data.Settings.EnableMemoryAutoMaintenance = value; Save(); SettingsChanged?.Invoke(); NotifyModified(); }
    partial void OnEnableDailyBriefsChanged(bool value) { _dataStore.Data.Settings.EnableDailyBriefs = value; Save(); SettingsChanged?.Invoke(); NotifyModified(); }
    partial void OnAutoSaveChatsChanged(bool value) { _dataStore.Data.Settings.AutoSaveChats = value; Save(); SettingsChanged?.Invoke(); NotifyModified(); }

    // ── IsModified properties (compare to defaults) ──
    private static readonly Models.UserSettings _defaults = new();

    public bool IsLaunchAtStartupModified => LaunchAtStartup != _defaults.LaunchAtStartup;
    public bool IsStartMinimizedModified => StartMinimized != _defaults.StartMinimized;
    public bool IsMinimizeToTrayModified => MinimizeToTray != _defaults.MinimizeToTray;
    public bool IsGlobalHotkeyModified => GlobalHotkey != _defaults.GlobalHotkey;
    public bool IsNotificationsEnabledModified => NotificationsEnabled != _defaults.NotificationsEnabled;
    public bool IsOfferCopiedCapabilitiesModified => OfferCopiedCapabilities != _defaults.OfferCopiedCapabilities;
    public bool IsIncludePrereleasesModified => IncludePrereleases != _defaults.IncludePrereleases;
    public bool IsThemeModified => IsDarkTheme != _defaults.IsDarkTheme || FollowSystemTheme != _defaults.FollowSystemTheme;
    public bool IsAccentColorModified => AccentColor != _defaults.AccentColor;
    public bool IsWindowMaterialModified => WindowMaterial != _defaults.WindowMaterial;
    public bool IsPresenceBrightnessModified => PresenceBrightness != _defaults.PresenceBrightness;
    public bool IsCompactDensityModified => IsCompactDensity != _defaults.IsCompactDensity;
    public bool IsUiScaleModified => UiScalePercent != _defaults.UiScalePercent;
    public bool IsShowAmbientPresenceModified => ShowAmbientPresence != _defaults.ShowAmbientPresence;
    public bool IsAnimatePresenceWhileWorkingModified => AnimatePresenceWhileWorking != _defaults.AnimatePresenceWhileWorking;
    public bool IsShowAnimationsModified => ShowAnimations != _defaults.ShowAnimations;
    public bool IsSendWithEnterModified => SendWithEnter != _defaults.SendWithEnter;
    public bool IsShowTimestampsModified => ShowTimestamps != _defaults.ShowTimestamps;
    public bool IsShowToolCallsModified => ShowToolCalls != _defaults.ShowToolCalls;
    public bool IsShowReasoningModified => ShowReasoning != _defaults.ShowReasoning;
    public bool IsExpandReasoningWhileStreamingModified => ExpandReasoningWhileStreaming != _defaults.ExpandReasoningWhileStreaming;
    public bool IsIdleSessionTimeoutModified => IdleSessionTimeoutMinutes != _defaults.IdleSessionTimeoutMinutes;
    public bool IsEnableProgrammaticToolCallingModified => EnableProgrammaticToolCalling != _defaults.EnableProgrammaticToolCalling;

    public bool IsDefaultModelSelectionModified => StartsOnAgent || PreferredModel != _defaults.PreferredModel
        || ReasoningEffort != _defaults.ReasoningEffort
        || ContextWindowTier != _defaults.ContextWindowTier;
    public bool IsPreferredModelModified=> PreferredModel != _defaults.PreferredModel;
    public bool IsBackgroundModelModified => BackgroundModel != _defaults.BackgroundModel;
    public bool IsReasoningEffortModified => ReasoningEffort != _defaults.ReasoningEffort;
    public bool IsResponseDetailModified => ResponseDetail != _defaults.ResponseDetail;
    public bool IsPromptDetailModified => PromptDetail != _defaults.PromptDetail;
    public bool IsGlobalCustomInstructionsModified => GlobalCustomInstructions != _defaults.GlobalCustomInstructions;
    public bool IsUseMcpProxyModified => UseMcpProxy != _defaults.UseMcpProxy;
    public bool IsUseLazyMcpInitializationModified => UseLazyMcpInitialization != _defaults.UseLazyMcpInitialization;
    public bool IsMcpToolTimeoutModified => McpToolTimeoutSeconds != _defaults.McpToolTimeoutSeconds;
    public bool IsContextWindowTierModified => ContextWindowTier != _defaults.ContextWindowTier;
    public bool IsEnableMemoryAutoMaintenanceModified => EnableMemoryAutoMaintenance != _defaults.EnableMemoryAutoMaintenance;
    public bool IsAutoSaveChatsModified => AutoSaveChats != _defaults.AutoSaveChats;

    private void NotifyModified()
    {
        OnPropertyChanged(nameof(IsLaunchAtStartupModified));
        OnPropertyChanged(nameof(IsStartMinimizedModified));
        OnPropertyChanged(nameof(IsMinimizeToTrayModified));
        OnPropertyChanged(nameof(IsGlobalHotkeyModified));
        OnPropertyChanged(nameof(IsNotificationsEnabledModified));
        OnPropertyChanged(nameof(IsOfferCopiedCapabilitiesModified));
        OnPropertyChanged(nameof(IsThemeModified));
        OnPropertyChanged(nameof(IsAccentColorModified));
        OnPropertyChanged(nameof(IsWindowMaterialModified));
        OnPropertyChanged(nameof(IsPresenceBrightnessModified));
        OnPropertyChanged(nameof(IsCompactDensityModified));
        OnPropertyChanged(nameof(IsUiScaleModified));
        OnPropertyChanged(nameof(IsShowAmbientPresenceModified));
        OnPropertyChanged(nameof(IsAnimatePresenceWhileWorkingModified));
        OnPropertyChanged(nameof(IsShowAnimationsModified));
        OnPropertyChanged(nameof(IsSendWithEnterModified));
        OnPropertyChanged(nameof(IsShowTimestampsModified));
        OnPropertyChanged(nameof(IsShowToolCallsModified));
        OnPropertyChanged(nameof(IsShowReasoningModified));
        OnPropertyChanged(nameof(IsExpandReasoningWhileStreamingModified));
        OnPropertyChanged(nameof(IsIdleSessionTimeoutModified));
        OnPropertyChanged(nameof(IsDefaultApprovalModeModified));
        OnPropertyChanged(nameof(IsAwayApprovalBehaviorModified));
        OnPropertyChanged(nameof(IsSandboxEnabledModified));
        OnPropertyChanged(nameof(IsSandboxAllowInternetModified));
        OnPropertyChanged(nameof(IsAppearanceCustomized));
        OnPropertyChanged(nameof(IsDefaultModelSelectionModified));
        OnPropertyChanged(nameof(IsPreferredModelModified));
        OnPropertyChanged(nameof(IsBackgroundModelModified));
        OnPropertyChanged(nameof(IsReasoningEffortModified));
        OnPropertyChanged(nameof(IsResponseDetailModified));
        OnPropertyChanged(nameof(IsPromptDetailModified));
        OnPropertyChanged(nameof(IsGlobalCustomInstructionsModified));
        OnPropertyChanged(nameof(IsUseMcpProxyModified));
        OnPropertyChanged(nameof(IsUseLazyMcpInitializationModified));
        OnPropertyChanged(nameof(IsMcpToolTimeoutModified));
        OnPropertyChanged(nameof(IsContextWindowTierModified));
        OnPropertyChanged(nameof(IsEnableMemoryAutoMaintenanceModified));
        OnPropertyChanged(nameof(IsAutoSaveChatsModified));
    }

    internal void SyncUiScaleFromApplication(int value)
    {
        var normalizedScalePercent = UiScaleService.NormalizeScalePercent(value);
        if (UiScalePercent == normalizedScalePercent)
            return;

        _isSynchronizingUiScaleFromApplication = true;
        try
        {
            UiScalePercent = normalizedScalePercent;
        }
        finally
        {
            _isSynchronizingUiScaleFromApplication = false;
        }
    }

    // ── Revert commands ──
    [RelayCommand] private void RevertLaunchAtStartup() => LaunchAtStartup = _defaults.LaunchAtStartup;
    [RelayCommand] private void RevertStartMinimized() => StartMinimized = _defaults.StartMinimized;
    [RelayCommand] private void RevertMinimizeToTray() => MinimizeToTray = _defaults.MinimizeToTray;
    [RelayCommand] private void RevertGlobalHotkey() => GlobalHotkey = _defaults.GlobalHotkey;
    [RelayCommand] private void RevertNotificationsEnabled() => NotificationsEnabled = _defaults.NotificationsEnabled;
    [RelayCommand] private void RevertOfferCopiedCapabilities() => OfferCopiedCapabilities = _defaults.OfferCopiedCapabilities;
    [RelayCommand]
    private void RevertIncludePrereleases() => IncludePrereleases = _defaults.IncludePrereleases;
    [RelayCommand] private void RevertTheme() => SelectTheme(_defaults.IsDarkTheme ? "dark" : "light");
    [RelayCommand] private void RevertAccentColor() => AccentColor = _defaults.AccentColor;
    [RelayCommand] private void RevertWindowMaterial() => WindowMaterial = _defaults.WindowMaterial;
    [RelayCommand] private void RevertPresenceBrightness() => PresenceBrightness = _defaults.PresenceBrightness;
    [RelayCommand] private void RevertIsCompactDensity() => IsCompactDensity = _defaults.IsCompactDensity;
    [RelayCommand] private void RevertUiScale() => UiScalePercent = _defaults.UiScalePercent;
    [RelayCommand] private void RevertShowAmbientPresence() => ShowAmbientPresence = _defaults.ShowAmbientPresence;
    [RelayCommand] private void RevertAnimatePresenceWhileWorking() => AnimatePresenceWhileWorking = _defaults.AnimatePresenceWhileWorking;
    [RelayCommand] private void RevertShowAnimations() => ShowAnimations = _defaults.ShowAnimations;
    [RelayCommand] private void RevertSendWithEnter() => SendWithEnter = _defaults.SendWithEnter;
    [RelayCommand] private void RevertShowTimestamps() => ShowTimestamps = _defaults.ShowTimestamps;
    [RelayCommand] private void RevertShowToolCalls() => ShowToolCalls = _defaults.ShowToolCalls;
    [RelayCommand] private void RevertShowReasoning() => ShowReasoning = _defaults.ShowReasoning;
    [RelayCommand] private void RevertExpandReasoningWhileStreaming() => ExpandReasoningWhileStreaming = _defaults.ExpandReasoningWhileStreaming;
    [RelayCommand] private void RevertIdleSessionTimeout() => IdleSessionTimeoutMinutes = _defaults.IdleSessionTimeoutMinutes;
    [RelayCommand] private void RevertEnableProgrammaticToolCalling() => EnableProgrammaticToolCalling = _defaults.EnableProgrammaticToolCalling;

    [RelayCommand]
    private void RevertDefaultModelSelection()
    {
        SetDefaultAgent(null);
        PreferredModel = _defaults.PreferredModel;
        ReasoningEffort = _defaults.ReasoningEffort;
        ContextWindowTier = _defaults.ContextWindowTier;
    }
    [RelayCommand] private void RevertBackgroundModel() => BackgroundModel = _defaults.BackgroundModel;
    [RelayCommand] private void RevertResponseDetail() => ResponseDetail = _defaults.ResponseDetail;
    [RelayCommand] private void RevertPromptDetail() => PromptDetail = _defaults.PromptDetail;
    [RelayCommand] private void RevertGlobalCustomInstructions() => GlobalCustomInstructions = _defaults.GlobalCustomInstructions;
    [RelayCommand] private void RevertUseMcpProxy() => UseMcpProxy = _defaults.UseMcpProxy;
    [RelayCommand] private void RevertUseLazyMcpInitialization() => UseLazyMcpInitialization = _defaults.UseLazyMcpInitialization;
    [RelayCommand] private void RevertMcpToolTimeout() => McpToolTimeoutSeconds = _defaults.McpToolTimeoutSeconds;
    [RelayCommand] private void RevertEnableMemoryAutoMaintenance() => EnableMemoryAutoMaintenance = _defaults.EnableMemoryAutoMaintenance;
    [RelayCommand] private void RevertAutoSaveChats() => AutoSaveChats = _defaults.AutoSaveChats;

    // ── Restart indicator ──
    [ObservableProperty] private bool _needsRestart;

    [RelayCommand]
    private void RestartApp()
    {
        if (!LumiProcessLauncher.TryLaunch(
                out var error,
                [Program.RestartAfterCurrentInstanceExitArgument]))
        {
            Trace.TraceError($"[Settings] Failed to restart Lumi: {error}");
            return;
        }

        if (Avalonia.Application.Current?.ApplicationLifetime
            is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (Avalonia.Application.Current is App app)
                app.PrepareForShutdown();
            desktop.Shutdown();
        }
    }

    internal Task PendingSave { get; private set; } = Task.CompletedTask;
    private void Save() => PendingSave = _dataStore.SaveAsync();

    // Destructive: only reached through ConfirmDangerAction, after the user confirms. Every chat is
    // marked deleted at once and the list empties; the stored chats are deleted in the background.
    private async Task ClearAllChatsAsync()
    {
        _dataStore.Data.Chats.Clear();
        var deletion = _dataStore.DeleteAllChatFilesAsync();
        Save();
        SettingsChanged?.Invoke();
        try
        {
            await deletion;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[Settings] Failed to delete the stored chats: {ex}");
        }
    }

    private void ClearAllMemories()
    {
        _dataStore.Data.Memories.Clear();
        Save();
        MemoryCleanupStatus = Loc.Settings_MemoriesCleared;
        SettingsChanged?.Invoke();
    }

    [RelayCommand]
    private async Task CleanUpMemoriesNowAsync()
    {
        if (IsMemoryCleanupRunning)
            return;

        IsMemoryCleanupRunning = true;
        MemoryCleanupStatus = Loc.Settings_MemoryCleanupRunning;
        try
        {
            var result = await new MemoryMaintenanceService(_dataStore).RunAsync();
            MemoryCleanupStatus = result.ToDisplayText();
            SettingsChanged?.Invoke();
            RefreshStats();
        }
        finally
        {
            IsMemoryCleanupRunning = false;
        }
    }

    [RelayCommand]
    private void ImportBrowserCookiesAgain()
    {
        CookieImportDialogRequested?.Invoke();
    }

    private bool CanImportBrowserCookies(BrowserCookieService.BrowserProfile? profile)
        => profile is not null && !IsCookieImportInProgress;

    [RelayCommand(CanExecute = nameof(CanImportBrowserCookies))]
    private async Task ImportBrowserCookiesAsync(BrowserCookieService.BrowserProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        CookieImportSucceeded = false;
        IsCookieImportInProgress = true;
        CookieImportStatus = Loc.Settings_CookieImportRunning;
        try
        {
            var count = await BrowserService.ImportCookiesAsync(profile).WaitAsync(TimeSpan.FromSeconds(45));
            if (count <= 0)
            {
                CookieImportStatus = Loc.Settings_CookieImportEmpty;
                BrowserCookieStatus = CookieImportStatus;
                return;
            }

            CookieImportStatus = Loc.Get(nameof(Loc.Settings_CookieImportSucceeded), count);
            MarkCookiesImported();
            await Task.Delay(1000);
            CookieImportSucceeded = true;
        }
        catch (TimeoutException)
        {
            CookieImportStatus = Loc.Settings_CookieImportTimedOut;
            BrowserCookieStatus = CookieImportStatus;
        }
        catch (Exception ex)
        {
            CookieImportStatus = Loc.Get(nameof(Loc.Status_Error), ex.Message);
            BrowserCookieStatus = CookieImportStatus;
        }
        finally
        {
            IsCookieImportInProgress = false;
        }
    }

    public void MarkCookiesImported()
    {
        _dataStore.Data.Settings.HasImportedBrowserCookies = true;
        Save();
        RefreshBrowserCookieStatus();
    }

    [RelayCommand]
    private async Task ResetBrowserCookiesAsync()
    {
        try
        {
            await _browserService.ClearCookiesAsync();
            _dataStore.Data.Settings.HasImportedBrowserCookies = false;
            Save();
            RefreshBrowserCookieStatus();
        }
        catch (Exception ex)
        {
            BrowserCookieStatus = Loc.Get(nameof(Loc.Settings_CookieResetFailed), ex.Message);
        }
    }

    public void RefreshBrowserCookieStatus()
    {
        BrowserCookieStatus = _dataStore.Data.Settings.HasImportedBrowserCookies
            ? Loc.Settings_CookiesImported
            : Loc.Settings_CookiesNotImported;
    }

    [RelayCommand]
    private void ResetSettings()
    {
        var defaults = new Models.UserSettings
        {
            UserName = _dataStore.Data.Settings.UserName,
            UserSex = _dataStore.Data.Settings.UserSex,
            IsOnboarded = _dataStore.Data.Settings.IsOnboarded,
            DefaultsSeeded = _dataStore.Data.Settings.DefaultsSeeded
        };

        // Apply defaults to this VM
        HubEnabled = defaults.HubEnabled;
        LaunchAtStartup = defaults.LaunchAtStartup;
        StartMinimized = defaults.StartMinimized;
        MinimizeToTray = defaults.MinimizeToTray;
        GlobalHotkey = defaults.GlobalHotkey;
        NotificationsEnabled = defaults.NotificationsEnabled;
        PhoneNotificationsEnabled = defaults.PhoneNotificationsEnabled;
        SelectedPhoneAwayChoice = AwayChoiceFor(defaults.PhoneNotificationAwayMinutes);
        OfferCopiedCapabilities = defaults.OfferCopiedCapabilities;
        IncludePrereleases = defaults.IncludePrereleases;
        ResetAppearance();
        SendWithEnter = defaults.SendWithEnter;
        ShowTimestamps = defaults.ShowTimestamps;
        ShowToolCalls = defaults.ShowToolCalls;
        ShowReasoning = defaults.ShowReasoning;
        ExpandReasoningWhileStreaming = defaults.ExpandReasoningWhileStreaming;
        AutoGenerateTitles = defaults.AutoGenerateTitles;
        SuggestFollowUps = defaults.SuggestFollowUps;
        IdleSessionTimeoutMinutes = defaults.IdleSessionTimeoutMinutes;
        EnableProgrammaticToolCalling = defaults.EnableProgrammaticToolCalling;
        SetPersonalSkillDirectories(defaults.PersonalSkillDirectories);
        ResetPermissions(defaults);
        ResetSandbox(defaults);
        SetDefaultAgent(null);
        PreferredModel = defaults.PreferredModel;
        BackgroundModel = defaults.BackgroundModel;
        ResetAiFeatureModels();
        ReasoningEffort = defaults.ReasoningEffort;
        ResponseDetail = defaults.ResponseDetail;
        PromptDetail = defaults.PromptDetail;
        UseMcpProxy = defaults.UseMcpProxy;
        UseLazyMcpInitialization = defaults.UseLazyMcpInitialization;
        McpToolTimeoutSeconds = defaults.McpToolTimeoutSeconds;
        ContextWindowTier = defaults.ContextWindowTier;
        EnableMemoryAutoSave = defaults.EnableMemoryAutoSave;
        EnableMemoryAutoMaintenance = defaults.EnableMemoryAutoMaintenance;
        EnableDailyBriefs = defaults.EnableDailyBriefs;
        AutoSaveChats = defaults.AutoSaveChats;
        ResetImageGeneration(defaults);
        NeedsRestart = false;
    }

    /// <summary>
    /// Stats for About page.
    /// </summary>
    public int TotalChats => _dataStore.Data.Chats.Count;
    public int TotalMemories => _dataStore.Data.Memories.Count(m =>
        string.Equals(m.Status, Models.MemoryStatuses.Active, StringComparison.OrdinalIgnoreCase));
    public int TotalSkills => _dataStore.Data.Skills.Count;
    public int TotalAgents => _dataStore.Data.Agents.Count;
    public int TotalProjects => _dataStore.Data.Projects.Count;

    public void RefreshStats()
    {
        OnPropertyChanged(nameof(TotalChats));
        OnPropertyChanged(nameof(TotalMemories));
        OnPropertyChanged(nameof(TotalSkills));
        OnPropertyChanged(nameof(TotalAgents));
        OnPropertyChanged(nameof(TotalProjects));
    }
}
