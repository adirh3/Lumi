using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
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
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.UI;
using StrataTheme.Controls;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    private bool _suppressComposerAgentSync;
    private bool _suppressAgentSelectionSideEffects;
    private bool _suppressComposerProjectSync;
    private bool _suppressActiveMcpCollectionSync;
    private CancellationTokenSource? _fileSearchCts;
    private Chat? _currentChatTitleSource;

    public bool AreAnimationsEnabled => _dataStore.Data.Settings.ShowAnimations;

    internal void NotifyAnimationsChanged() => OnPropertyChanged(nameof(AreAnimationsEnabled));

    [ObservableProperty] private bool _sendWithEnter = true;
    [ObservableProperty] private bool _showAmbientPresence = true;
    [ObservableProperty] private bool _animatePresenceWhileWorking;

    /// <summary>Multiplier on the presence glow's tuned brightness (Settings → Appearance).</summary>
    [ObservableProperty] private double _presenceBrightness = 1.0;
    [ObservableProperty] private string? _selectedAgentName;
    [ObservableProperty] private string _selectedAgentGlyph = "◉";
    [ObservableProperty] private string? _selectedProjectName;
    [ObservableProperty] private string? _selectedProjectValue;
    [ObservableProperty] private string? _projectBadgeText;
    [ObservableProperty] private string? _agentBadgeText;
    [ObservableProperty] private string[]? _qualityLevels;
    [ObservableProperty] private string? _selectedQuality;
    [ObservableProperty] private string[]? _contextWindowTiers;
    [ObservableProperty] private string? _selectedContextWindowTier;
    private bool _suppressModelSelectionSideEffects;
    private bool _suppressSelectedQualitySync;
    private bool _suppressSelectedContextWindowTierSync;

    // ── Plan (server may still generate plans) ──
    [ObservableProperty] private bool _hasPlan;
    [ObservableProperty] private string? _planContent;

    partial void OnPlanContentChanged(string? value)
    {
        RefreshWorkspacePlan();

        if (CurrentChat is null || string.Equals(CurrentChat.PlanContent, value, StringComparison.Ordinal))
            return;

        CurrentChat.PlanContent = value;
        QueueSaveChat(CurrentChat, saveIndex: true);
    }

    internal async Task<string?> RestoreWorktreeForExternalChatAsync(
        Chat targetChat,
        string worktreePath)
    {
        if (!_dataStore.TrySetChatWorktreePath(targetChat, worktreePath))
            return Loc.Git_WorktreeRestoreFailed;

        if (CurrentChat?.Id == targetChat.Id)
        {
            WorktreePath = worktreePath;
            IsWorktreeMode = true;
        }

        _dataStore.MarkChatChanged(targetChat);
        await _dataStore.SaveChatAsync(targetChat).ConfigureAwait(true);
        await _dataStore.SaveAsync().ConfigureAwait(true);
        QueueRefreshCodingProjectState();
        return null;
    }

    // ── Skill preview (opened from a transcript skill chip) ──
    [ObservableProperty] private string? _skillPreviewContent;
    [ObservableProperty] private string? _skillPreviewTitle;

    // ── SDK-discovered agents ──
    [ObservableProperty] private string? _selectedSdkAgentName;
    public ObservableCollection<StrataComposerChip> SdkAgentChips { get; } = [];

    // ── Account Quota ──
    [ObservableProperty] private string? _quotaDisplayText;
    [ObservableProperty] private double _quotaRemainingPercent = 100;
    [ObservableProperty] private bool _isQuotaLow;

    // ── Coding Project / Git ──
    [ObservableProperty] private bool _isCodingProject;
    partial void OnIsCodingProjectChanged(bool value)
    {
        NotifyCheckoutChanged();
        ShowWorkspaceGit();
    }
    [ObservableProperty] private string? _gitBranch;
    [ObservableProperty] private int _gitChangedFileCount;
    [ObservableProperty] private bool _isRefreshingGitStatus;
    [ObservableProperty] private bool _isWorktreeMode;
    [ObservableProperty] private string? _worktreePath;
    partial void OnIsWorktreeModeChanged(bool value) => NotifyCheckoutChanged();
    partial void OnWorktreePathChanged(string? value) => NotifyCheckoutChanged();
    private int _gitRefreshVersion;
    private string? _gitStatusDirectory;
    private CancellationTokenSource? _gitRefreshThrottleCts;
    // Queued native Git work must not keep an evicted surface's transcript alive.
    private readonly CancellationTokenSource _gitRefreshCts = new();
    private DateTime _lastLiveGitRefreshUtc = DateTime.MinValue;
    /// <summary>Minimum interval between live git status refreshes triggered by agent
    /// file edits, so the git pill updates promptly without thrashing during bursts.</summary>
    private static readonly TimeSpan GitRefreshMinInterval = TimeSpan.FromMilliseconds(700);
    public ObservableCollection<GitFileChangeViewModel> GitChangedFiles { get; } = [];
    /// <summary>Existing worktrees available for selection (excludes main repo).</summary>
    public ObservableCollection<WorktreeInfo> AvailableWorktrees { get; } = [];
    public bool HasAvailableWorktrees => AvailableWorktrees.Count > 0;
    public string GitBranchLabel => !string.IsNullOrWhiteSpace(GitBranch)
        ? GitBranch
        : IsRefreshingGitStatus
            ? Loc.Git_Refreshing
            : "Git";
    public string GitChangesLabel => IsRefreshingGitStatus ? Loc.Git_Refreshing : HeaderWords.Changes(GitChangedFileCount);

    /// <summary>
    /// Where the checkout shows. Before the first message it is a choice for that message, on the composer;
    /// once the chat starts it is the chat's state, in the header.
    /// </summary>
    public bool ShowComposerCheckout => IsCodingProject && CurrentChat is null;

    /// <inheritdoc cref="ShowComposerCheckout"/>
    public bool ShowHeaderCheckout => IsCodingProject && CurrentChat is not null;

    /// <summary>
    /// The chat works in a worktree that doesn't exist yet: a new chat's, made when it starts, or one being made.
    /// It starts clean from the last commit, so it has no changes to show.
    /// </summary>
    public bool IsWorktreePending => IsWorktreeMode && string.IsNullOrEmpty(WorktreePath);

    /// <summary>What changed shows beside the checkout, unless the chat's worktree starts clean.</summary>
    public bool ShowCheckoutChanges => IsCodingProject && WorkspaceGit is not null && !IsWorktreePending;

    /// <summary>"Local" or "Worktree": where the chat's files are.</summary>
    public string GitCheckoutModeLabel => HeaderWords.Checkout(IsWorktreeMode);

    /// <summary>The folder the chat works in, as the git card names it.</summary>
    public string? GitFolderName
    {
        get
        {
            if (!IsCodingProject)
                return null;

            var directory = GetEffectiveWorkingDirectory()
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(directory);
            return string.IsNullOrEmpty(name) ? directory : name;
        }
    }

    /// <summary>
    /// The Local choice in a new chat's git card: the folder as it is, changes included. Counted from the
    /// settled summary, so an open card doesn't blink while git refreshes.
    /// </summary>
    public string GitLocalChoiceDescription => (WorkspaceGit?.AllFiles.Count ?? 0) switch
    {
        0 => Loc.Git_LocalChoice,
        1 => string.Format(Loc.Culture, Loc.Git_LocalChoiceChanges, Loc.Git_OneChange),
        var count => string.Format(Loc.Culture, Loc.Git_LocalChoiceChanges,
            string.Format(Loc.Culture, Loc.Git_NChanges, count)),
    };

    private void NotifyCheckoutChanged()
    {
        OnPropertyChanged(nameof(ShowComposerCheckout));
        OnPropertyChanged(nameof(ShowHeaderCheckout));
        OnPropertyChanged(nameof(IsWorktreePending));
        OnPropertyChanged(nameof(ShowCheckoutChanges));
        OnPropertyChanged(nameof(GitCheckoutModeLabel));
        OnPropertyChanged(nameof(GitFolderName));
    }

    public event Action<GitChangesViewModel>? GitChangesShowRequested;

    public ObservableCollection<StrataComposerChip> AvailableAgentChips { get; } = [];
    public ObservableCollection<StrataComposerChip> AvailableSkillChips { get; } = [];
    public ObservableCollection<StrataComposerChip> AvailableMcpChips { get; } = [];
    public ObservableCollection<StrataComposerChip> AvailableProjectChips { get; } = [];
    [ObservableProperty] private IEnumerable<StrataComposerChip>? _availableFileSuggestions;
    public ObservableCollection<FileAttachmentItem> PendingAttachmentItems { get; } = [];

    private int _displayHostCount;

    /// <summary>
    /// True while at least one visible window (a main window's chat page or a detached chat window) is
    /// hosting this surface. Surfaces are per-chat and shared across windows, so <see cref="CurrentChat"/>
    /// alone does not mean the user is looking at that chat — orchestrated sends and background jobs run
    /// on their own hidden surfaces. A display host does not imply the window is active or the user is present.
    /// </summary>
    public bool IsDisplayedSurface => _displayHostCount > 0;

    /// <summary>
    /// Registers a window as showing this surface. Counted, because the same surface can be shown by more
    /// than one window at a time (a second main window opening the same chat reuses it), so one window
    /// navigating away must not declare the chat hidden while another still displays it.
    /// Must be paired with <see cref="RemoveDisplayHost"/>.
    /// </summary>
    public void AddDisplayHost()
    {
        var wasDisplayed = IsDisplayedSurface;
        _displayHostCount++;
        if (CurrentChat is { } chat)
            chat.HasUnreadMessages = false;
        if (!wasDisplayed)
            OnPropertyChanged(nameof(IsDisplayedSurface));
    }

    /// <summary>Unregisters a window that stopped showing this surface.</summary>
    public void RemoveDisplayHost()
    {
        if (_displayHostCount == 0 || --_displayHostCount > 0)
            return;

        OnPropertyChanged(nameof(IsDisplayedSurface));
    }

    /// <summary>True when a window hosts this surface for <paramref name="chatId"/>.</summary>
    internal bool IsChatOnScreen(Guid chatId) => IsDisplayedSurface && CurrentChat?.Id == chatId;

    public bool IsWelcomeVisible => CurrentChat is null;
    public bool IsChatVisible => CurrentChat is not null;
    public bool HasPendingAttachments => PendingAttachmentItems.Count > 0;
    public bool ShowBrowserToggle => HasUsedBrowser;

    public event Action<Guid?>? ComposerProjectFilterRequested;

    [RelayCommand]
    private void ToggleBrowserVisibility()
    {
        ToggleBrowser();
    }

    // Model reasoning effort capabilities from SDK
    private Dictionary<string, List<string>> _modelReasoningEfforts = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _modelDefaultEfforts = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, long> _modelContextTokenLimits = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, long> _modelLongContextTokenLimits = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _modelsWithLongContext = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Badge-worthy catalog metadata per model id, kept alongside the capability maps so the
    /// picker can show context/cost/vision without refetching.</summary>
    private Dictionary<string, ModelOptionMetadata> _modelOptionMetadata = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True once the authoritative (merge:false) SDK model catalog has been applied to this surface.
    /// Startup injects synchronous BYOK entries first, so a non-empty capability map is not proof
    /// that native models are resolvable yet.
    /// </summary>
    private bool _nativeModelCatalogLoaded;

    /// <summary>
    /// True once any supplementary (merge:true) BYOK catalog has been applied to this surface. The
    /// local BYOK config is synchronous, so after it has spoken, a BYOK token absent from the map is
    /// genuinely unknown rather than not-yet-loaded.
    /// </summary>
    private bool _byokModelCatalogLoaded;

    /// <summary>
    /// Rich rows for the composer's model picker: the same models as <see cref="AvailableModels"/>,
    /// pinned favorites first, each carrying the metadata its badges render.
    /// <see cref="SelectedModel"/> stays a plain id — the picker resolves an option back to it.
    /// </summary>
    public ObservableCollection<ModelOption> ModelOptions { get; } = [];

    public string ModelPinToolTip => Loc.ModelPicker_Pin;

    public string ModelUnpinToolTip => Loc.ModelPicker_Unpin;

    /// <summary>
    /// "Using ChatGPT plan" while the selected model runs on a ChatGPT connection — OpenAI asks plan
    /// usage to be visible beside the model selector, with a way to manage it. Null hides the note.
    /// </summary>
    public string? ModelPlanNote => UsesChatGptPlan(SelectedModel) ? Loc.Get("ChatGpt_UsingPlan") : null;

    public string ModelPlanAction => Loc.Get("ChatGpt_ManageUsage");

    private bool UsesChatGptPlan(string? model)
    {
        if (!ByokConfigHelper.TryParseModelToken(model, out var id))
            return false;
        var settings = _dataStore.Data.Settings;
        return settings.ByokModels.FirstOrDefault(byok => byok.Id == id) is { } byokModel
            && ByokConfigHelper.IsChatGptEndpoint(settings.ByokEndpoints.FirstOrDefault(endpoint => endpoint.Id == byokModel.EndpointId));
    }

    [RelayCommand]
    private void OpenModelPlanUsage()
    {
        try { Process.Start(new ProcessStartInfo(Services.Byok.ChatGptAuthService.UsageUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Debug.WriteLine($"[Chat] Opening ChatGPT usage failed ({ex.GetType().Name})."); }
    }

    /// <summary>
    /// Rebuilds <see cref="ModelOptions"/> from the current model list, catalog metadata and saved
    /// favorites. Existing option instances are reused so a rebuild refreshes badges in place instead
    /// of re-creating rows the user may be pointing at.
    /// </summary>
    private void RebuildModelOptions()
    {
        SyncModelOptions(ModelOptions, ComposerModels());
        OnPropertyChanged(nameof(ModelPlanNote));
    }

    private void SyncModelOptions(ObservableCollection<ModelOption> options, IEnumerable<string> modelIds)
    {
        ModelOptionCatalog.SyncOptions(options, modelIds, _dataStore.Data.Settings, _modelOptionMetadata);
        var sessionModels = CurrentChat is { } chat ? _runtimeStates.GetValueOrDefault(chat.Id)?.AgentModels : null;
        foreach (var option in options)
        {
            if (!AgentRuntimeRegistry.IsAgentModel(option.Id))
                continue;
            ModelOptionCatalog.NameAgentModel(option, _agentRuntimes, sessionModels);
            if (AgentRuntimeRegistry.ModelId(option.Id) is not null)
                option.SupportsReasoning = EffortsFor(option.Id)?.Available.Length > 0;
        }
    }

    /// <summary>
    /// Fresh picker rows for <paramref name="modelIds"/> with this surface's catalog facts and the
    /// current pins, built apart from <see cref="ModelOptions"/> so that reading them for the phone
    /// never moves a row in a picker that is open on screen.
    /// </summary>
    internal IReadOnlyList<ModelOption> CreateModelOptions(IEnumerable<string> modelIds)
    {
        var options = new ObservableCollection<ModelOption>();
        SyncModelOptions(options, modelIds);
        return options;
    }

    /// <summary>
    /// Pins or unpins a model in the picker. Favorites are an app-wide preference, so this writes
    /// straight to settings; every surface picks the new order up when its picker is next opened.
    /// </summary>
    [RelayCommand]
    private void TogglePinnedModel(ModelOption? option)
    {
        if (option is null || string.IsNullOrWhiteSpace(option.Id))
            return;

        var settings = _dataStore.Data.Settings;
        settings.FavoriteModelIds ??= [];

        ModelOptionCatalog.SetPinned(settings, option, !option.IsPinned);

        _dataStore.Save();
        RebuildModelOptions();
    }

    public int ModelCatalogVersion { get; private set; }
    private string? _defaultAutoTier;


    /// <summary>
    /// Updates the model capabilities cache from SDK ModelInfo list.
    /// Called by MainViewModel after fetching models from the SDK.
    /// </summary>
    /// <param name="merge">
    /// True when <paramref name="models"/> only supplements the catalog (BYOK picker tokens, which the
    /// SDK model list never returns) and must be layered on top of the capabilities already learned.
    /// A replacing update here would erase reasoning efforts and long-context support for every Copilot
    /// model, silently disabling the composer's effort/context sections and dropping the long-context
    /// tier from new sessions.
    /// </param>
    public void UpdateModelCapabilities(
        List<ModelInfo> models,
        IReadOnlySet<string>? longContextModelIds = null,
        IReadOnlyDictionary<string, ModelContextWindowLimits>? contextWindowLimits = null,
        bool merge = false,
        string? defaultAutoTier = null,
        IReadOnlyList<CopilotAccountInfo>? accounts = null,
        string? defaultAccountId = null)
    {
        // Populate fresh instances and swap them in, rather than clearing and refilling the live
        // ones. A catalog refresh now lands while the user is interacting, so another surface may be
        // copying this catalog at the same time and must never observe a half-filled dictionary.
        var reasoningEfforts = merge
            ? _modelReasoningEfforts
                .Where(static kvp => !Lumi.Services.ByokConfigHelper.IsByokModel(kvp.Key))
                .ToDictionary(
                static kvp => kvp.Key,
                static kvp => kvp.Value.ToList(),
                StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var defaultEfforts = merge
            ? _modelDefaultEfforts
                .Where(static kvp => !Lumi.Services.ByokConfigHelper.IsByokModel(kvp.Key))
                .ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var contextTokenLimits = merge
            ? _modelContextTokenLimits
                .Where(static kvp => !Lumi.Services.ByokConfigHelper.IsByokModel(kvp.Key))
                .ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var longContextTokenLimits = merge
            ? _modelLongContextTokenLimits
                .Where(static kvp => !Lumi.Services.ByokConfigHelper.IsByokModel(kvp.Key))
                .ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var optionMetadata = merge
            ? _modelOptionMetadata
                .Where(static kvp => !Lumi.Services.ByokConfigHelper.IsByokModel(kvp.Key))
                .ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ModelOptionMetadata>(StringComparer.OrdinalIgnoreCase);

        foreach (var (id, metadata) in ModelOptionCatalog.BuildMetadata(models, accounts, defaultAccountId))
            optionMetadata[id] = metadata;

        ModelSelectionHelper.ApplyModelCapabilities(
            models,
            reasoningEfforts,
            defaultEfforts,
            contextTokenLimits,
            replaceExisting: !merge);
        ApplyContextWindowLimits(contextWindowLimits, contextTokenLimits, longContextTokenLimits);

        ApplyModelOptionContextLimits(optionMetadata, contextTokenLimits, longContextTokenLimits);

        _modelReasoningEfforts = reasoningEfforts;
        _modelDefaultEfforts = defaultEfforts;
        _modelContextTokenLimits = contextTokenLimits;
        _modelLongContextTokenLimits = longContextTokenLimits;
        _modelOptionMetadata = optionMetadata;
        if (merge)
        {
            var mergedLongContextIds = CopyModelIdSet(
                _modelsWithLongContext.Where(static id => !Lumi.Services.ByokConfigHelper.IsByokModel(id)));
            if (longContextModelIds is not null)
                mergedLongContextIds.UnionWith(longContextModelIds);
            _modelsWithLongContext = mergedLongContextIds;
            _byokModelCatalogLoaded = true;
        }
        else
        {
            _modelsWithLongContext = CopyModelIdSet(longContextModelIds);
            _defaultAutoTier = defaultAutoTier;
            _nativeModelCatalogLoaded = true;
        }
        ModelCatalogVersion++;
        OnPropertyChanged(nameof(ModelCatalogVersion));

        UpdateQualityLevels(SelectedModel);
        UpdateContextWindowTiers(SelectedModel);
        RebuildModelOptions();

        if (CurrentChat is { } chat)
        {
            var runtime = GetOrCreateRuntimeState(chat.Id);
            ApplyKnownContextTokenLimit(chat, runtime, ResolveSelectedModelForChat(chat), updateDisplayed: true);
        }
    }

    /// <summary>
    /// Replaces this surface's model list with <paramref name="modelIds"/> using a minimal diff, so a
    /// live catalog refresh never disturbs an open picker. A saved chat selection survives even if
    /// the catalog no longer offers the model. Only unconfigured chats and drafts can take the fallback.
    /// </summary>
    public void ApplyAvailableModels(IReadOnlyList<string> modelIds, string? fallbackModel, bool resetSelection = false)
    {
        var selected = SelectedModel;
        var isAgentModel = AgentRuntimeRegistry.IsAgentModel(selected);
        var isAccountSelection = !isAgentModel && (CopilotAccountSelection.IsQualified(selected)
            || (_dataStore.Data.Settings.CopilotPrimaryAccount is not null
                && !string.IsNullOrWhiteSpace(selected) && !ByokConfigHelper.IsByokModel(selected)));
        var keepsSelection = !string.IsNullOrWhiteSpace(selected)
            && modelIds.Contains(selected, StringComparer.Ordinal);

        ModelSelectionHelper.SyncAvailableModels(AvailableModels, modelIds, keepsSelection || isAccountSelection ? selected : null);

        if (CurrentChat is { LastModelUsed: { Length: > 0 } saved } chat)
        {
            if (!IsEditingMessage && !string.Equals(SelectedModel, saved, StringComparison.OrdinalIgnoreCase))
                ApplyModelSelection(saved, chat.LastReasoningEffortUsed, chat.LastContextWindowTierUsed);
        }
        else if (!isAgentModel && !isAccountSelection && (!keepsSelection || resetSelection) && !string.IsNullOrWhiteSpace(fallbackModel))
            SetSelectedModelValue(fallbackModel);
    }

    /// <summary>
    /// Asks the Copilot service for a fresher model catalog. Bound to the composer model picker so a
    /// model released while Lumi was running shows up the moment the user opens the picker; the
    /// service throttles the actual RPC and only publishes a change when the catalog really differs.
    /// </summary>
    [RelayCommand]
    private async Task RefreshModelCatalogAsync()
    {
        // Favorites are app-wide, so another surface may have pinned a model since this picker last
        // built its rows. Re-deriving here is enough to keep every picker in sync without any
        // cross-surface plumbing.
        RebuildModelOptions();

        try
        {
            if (CurrentChat is { AgentRuntimeId: not null } chat)
            {
                if (CachedSession(chat.Id)?.ModelOptions?.Models is not { Count: > 0 })
                    await RefreshAgentModelsAsync(_agentRuntimes.ForChat(chat));
                return;
            }
            Task refresh = _agentRuntimes.Default.Service?.RefreshModelCatalogAsync() ?? Task.CompletedTask;
            if (AgentRuntimeRegistry.CanChoose(CurrentChat))
                refresh = Task.WhenAll(RefreshAgentModelsAsync(), refresh);
            await refresh.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Lumi] Composer model catalog refresh failed: {ex.Message}");
        }
    }

    public void CopyModelCatalogFrom(ChatViewModel source)
    {
        ArgumentNullException.ThrowIfNull(source);

        AvailableModels.Clear();
        foreach (var model in source.AvailableModels)
            AvailableModels.Add(model);

        _modelReasoningEfforts = source._modelReasoningEfforts.ToDictionary(
            static kvp => kvp.Key,
            static kvp => kvp.Value.ToList(),
            StringComparer.OrdinalIgnoreCase);
        _modelDefaultEfforts = new Dictionary<string, string>(
            source._modelDefaultEfforts,
            StringComparer.OrdinalIgnoreCase);
        _modelContextTokenLimits = new Dictionary<string, long>(
            source._modelContextTokenLimits,
            StringComparer.OrdinalIgnoreCase);
        _modelLongContextTokenLimits = new Dictionary<string, long>(
            source._modelLongContextTokenLimits,
            StringComparer.OrdinalIgnoreCase);
        _modelsWithLongContext = new HashSet<string>(
            source._modelsWithLongContext,
            StringComparer.OrdinalIgnoreCase);
        _modelOptionMetadata = new Dictionary<string, ModelOptionMetadata>(
            source._modelOptionMetadata,
            StringComparer.OrdinalIgnoreCase);
        _nativeModelCatalogLoaded = source._nativeModelCatalogLoaded;
        _byokModelCatalogLoaded = source._byokModelCatalogLoaded;
        _defaultAutoTier = source._defaultAutoTier;
        UpdateQualityLevels(SelectedModel);
        UpdateContextWindowTiers(SelectedModel);
        RebuildModelOptions();
    }

    private void UpdateQualityLevels(string? modelId)
    {
        QualityLevels = GetQualityLevelsFor(modelId);
        SyncSelectedQualityFromState(modelId);
    }

    /// <summary>
    /// A model's effort-control labels, independent of the open chat. Fusion uses native routing
    /// tiers here; <see cref="NormalizeReasoningEffortFor"/> remains the separate SDK reasoning boundary.
    ///
    /// <para>Exposed for the remote projector: the phone defers chat creation until the first
    /// message, so it needs to know a model's efforts before any chat exists to read them from.</para>
    /// </summary>
    public string[]? GetQualityLevelsFor(string? modelId)
    {
        if (EffortsFor(modelId) is { } efforts)
            return efforts.Available.Length > 0 ? efforts.Available.Select(ModelSelectionHelper.EffortToDisplay).ToArray() : null;
        return CopilotModelCatalog.GetAutoTierQualityLevels(modelId, _modelOptionMetadata.Keys)
            ?? ModelSelectionHelper.GetQualityLevels(modelId, _modelReasoningEfforts);
    }

    internal string? GetAutoTierQualityFor(string? modelId)
        => CopilotModelCatalog.GetAutoTierQuality(modelId, _modelOptionMetadata.Keys,
            defaultAutoTier: _defaultAutoTier);

    internal string ResolveModelQualitySelection(string model, string? quality)
        => CopilotModelCatalog.ResolveAutoTierQuality(model, quality, _modelOptionMetadata.Keys) ?? model;

    /// <summary>
    /// The model and effort a quality label picks for <paramref name="model"/>, as the composer's quality control applies
    /// it: a Copilot Fusion tier is a model of its own (with no effort), anything else keeps the model at that effort.
    /// </summary>
    internal (string Model, string? Effort) ResolveModelQuality(string model, string quality)
    {
        var selection = ResolveModelQualitySelection(model, quality);
        return (selection, ResolveReasoningEffortForModel(ModelSelectionHelper.DisplayToEffort(quality), selection));
    }

    public string[]? GetContextWindowTiersFor(string? modelId) =>
        ModelSelectionHelper.GetContextWindowTiers(modelId, _modelsWithLongContext);

    /// <summary>
    /// Reconciles a reasoning effort against what a model actually supports, returning null when it
    /// supports none. Exposed so callers that build a chat outside the normal open/send flow — the
    /// remote command router, which creates chats for the phone — cannot hand the SDK an effort the
    /// chosen model rejects. Copying <c>Settings.ReasoningEffort</c> verbatim onto a chat whose
    /// model is "auto" made every first message from the phone fail with
    /// "Reasoning effort is not supported when using the auto model".
    /// </summary>
    public string? NormalizeReasoningEffortFor(string? modelId, string? effort) =>
        AgentRuntimeRegistry.IsAgentModel(modelId)
            ? EffortsFor(modelId) is { } efforts ? MatchEffort(efforts, effort) ?? efforts.Current : null
            : ModelSelectionHelper.NormalizeEffort(effort, modelId, _modelReasoningEfforts, _modelDefaultEfforts);

    /// <summary>The effort a new chat on a model starts with: yours for the accounts' models, an agent's own for its models.</summary>
    internal string? DefaultReasoningEffortFor(string? modelId) => NormalizeReasoningEffortFor(
        modelId, AgentRuntimeRegistry.IsAgentModel(modelId) ? null : _dataStore.Data.Settings.ReasoningEffort);

    // Phones return the picker's label (for example X-High); agents and stored chats use the id.
    private static string? MatchEffort(AgentEfforts efforts, string? effort) => effort is null ? null
        : efforts.Available.FirstOrDefault(value => string.Equals(value, effort, StringComparison.OrdinalIgnoreCase))
          ?? efforts.Available.FirstOrDefault(value => ModelSelectionHelper.EffortToDisplay(value) == effort);

    /// <summary>Context-window tier reconciled against what the model supports (null when unsupported).</summary>
    public string? NormalizeContextWindowTierFor(string? modelId, string? tier) =>
        ModelSelectionHelper.NormalizeContextWindowTier(tier, modelId, _modelsWithLongContext);

    private void UpdateContextWindowTiers(string? modelId)
    {
        ContextWindowTiers = ModelSelectionHelper.GetContextWindowTiers(modelId, _modelsWithLongContext);
        SyncSelectedContextWindowTierFromState(modelId);
    }

    private static HashSet<string> CopyModelIdSet(IEnumerable<string>? modelIds)
        => modelIds?
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static void ApplyContextWindowLimits(
        IReadOnlyDictionary<string, ModelContextWindowLimits>? contextWindowLimits,
        IDictionary<string, long> contextTokenLimits,
        IDictionary<string, long> longContextTokenLimits)
    {
        if (contextWindowLimits is null)
            return;

        foreach (var (modelId, limits) in contextWindowLimits)
        {
            if (string.IsNullOrWhiteSpace(modelId))
                continue;

            if (limits.Default > 0)
                contextTokenLimits[modelId] = limits.Default;
            else if (limits.LongContext is > 0)
                contextTokenLimits.Remove(modelId);

            if (limits.LongContext is > 0 and var longContextLimit)
                longContextTokenLimits[modelId] = longContextLimit;
        }
    }

    /// <summary>
    /// The raw models RPC is authoritative for context-window tiers and sometimes reports limits the
    /// SDK's <see cref="ModelInfo"/> omits. The picker badge shows the largest context the model can
    /// offer, while the existing dictionaries continue to drive the selected default/long tier.
    /// </summary>
    private static void ApplyModelOptionContextLimits(
        IDictionary<string, ModelOptionMetadata> metadata,
        IReadOnlyDictionary<string, long> contextTokenLimits,
        IReadOnlyDictionary<string, long> longContextTokenLimits)
    {
        foreach (var (modelId, modelMetadata) in metadata.ToList())
        {
            var effectiveLimit = longContextTokenLimits.TryGetValue(modelId, out var longLimit)
                ? longLimit
                : contextTokenLimits.GetValueOrDefault(modelId);
            if (effectiveLimit > 0)
                metadata[modelId] = modelMetadata with { ContextTokens = effectiveLimit };
        }
    }

    private string? GetStoredReasoningEffortPreference()
    {
        if (CurrentChat is { LastReasoningEffortUsed: { Length: > 0 } chatEffort })
            return chatEffort;

        return string.IsNullOrWhiteSpace(_dataStore.Data.Settings.ReasoningEffort)
            ? null
            : _dataStore.Data.Settings.ReasoningEffort;
    }

    internal string? GetSelectedReasoningEffort()
    {
        if (AgentRuntimeRegistry.IsAgentModel(SelectedModel))
            return SelectedAgentEffort;
        if (CopilotModelCatalog.IsAutoSelection(SelectedModel))
            return null;
        var explicitEffort = ModelSelectionHelper.DisplayToEffort(SelectedQuality);
        if (!string.IsNullOrWhiteSpace(explicitEffort))
        {
            return ModelSelectionHelper.NormalizeEffort(
                explicitEffort,
                SelectedModel,
                _modelReasoningEfforts,
                _modelDefaultEfforts);
        }

        return ModelSelectionHelper.NormalizeEffort(
            GetStoredReasoningEffortPreference(),
            SelectedModel,
            _modelReasoningEfforts,
            _modelDefaultEfforts);
    }

    internal string? GetPersistedReasoningEffortPreference()
    {
        if (AgentRuntimeRegistry.IsAgentModel(SelectedModel))
            return SelectedAgentEffort;
        if (CopilotModelCatalog.IsAutoSelection(SelectedModel))
            return GetStoredReasoningEffortPreference();
        var normalizedEffort = GetSelectedReasoningEffort();
        if (!string.IsNullOrWhiteSpace(normalizedEffort))
            return normalizedEffort;

        var explicitEffort = ModelSelectionHelper.DisplayToEffort(SelectedQuality);
        if (!string.IsNullOrWhiteSpace(explicitEffort))
            return explicitEffort;

        return GetStoredReasoningEffortPreference();
    }

    private string? GetStoredContextWindowTierPreference()
    {
        if (CurrentChat is { LastContextWindowTierUsed: { Length: > 0 } chatTier })
            return chatTier;

        return string.IsNullOrWhiteSpace(_dataStore.Data.Settings.ContextWindowTier)
            ? ModelContextWindowTiers.Default
            : _dataStore.Data.Settings.ContextWindowTier;
    }

    internal string? GetSelectedContextWindowTier()
    {
        var explicitTier = ModelSelectionHelper.DisplayToContextWindowTier(SelectedContextWindowTier);
        if (!string.IsNullOrWhiteSpace(explicitTier))
            return ModelSelectionHelper.NormalizeContextWindowTier(explicitTier, SelectedModel, _modelsWithLongContext);

        return ModelSelectionHelper.NormalizeContextWindowTier(
            GetStoredContextWindowTierPreference(),
            SelectedModel,
            _modelsWithLongContext);
    }

    internal string? ResolveSelectedModelForChat(Chat chat)
    {
        if (!string.IsNullOrWhiteSpace(chat.LastModelUsed))
            return chat.LastModelUsed;

        if (CurrentChat?.Id == chat.Id && !string.IsNullOrWhiteSpace(SelectedModel))
            return SelectedModel;

        return string.IsNullOrWhiteSpace(_dataStore.Data.Settings.PreferredModel)
            ? null
            : _dataStore.Data.Settings.PreferredModel;
    }

    internal string? ResolvePersistedReasoningEffortForChat(Chat chat, string? modelId)
    {
        // For the surface's own current chat we start from the live UI preference (composer quality
        // dropdown / stored preference); for any other hidden or background chat we use its persisted
        // effort, falling back to the global default. Either way the result MUST be validated against
        // the model the session will actually use (modelId) via ResolveReasoningEffortForModel so we
        // never forward an unsupported effort to the SDK. That matters for manage_chats orchestration:
        // the target chat is loaded as the executor surface's CurrentChat, so this takes the
        // CurrentChat branch — and without the shared validation a stale effort (e.g. "low") would
        // reach an effort-less model such as claude-sonnet-4.5 and error the session on setup.
        if (AgentRuntimeRegistry.IsAgentModel(modelId))
            return ResolveReasoningEffortForModel(chat.LastReasoningEffortUsed, modelId);
        if (!Lumi.Services.ByokConfigHelper.IsByokModel(modelId))
        {
            var nativeStoredEffort = CurrentChat?.Id == chat.Id
                ? GetPersistedReasoningEffortPreference()
                : !string.IsNullOrWhiteSpace(chat.LastReasoningEffortUsed)
                    ? chat.LastReasoningEffortUsed
                    : _dataStore.Data.Settings.ReasoningEffort;

            return string.IsNullOrWhiteSpace(nativeStoredEffort)
                ? null
                : ResolveReasoningEffortForModel(nativeStoredEffort, modelId);
        }

        if (!string.IsNullOrWhiteSpace(chat.LastReasoningEffortUsed))
            return ResolveReasoningEffortForModel(chat.LastReasoningEffortUsed, modelId);

        if (_modelDefaultEfforts.TryGetValue(modelId!, out var byokDefaultEffort))
        {
            return ResolveReasoningEffortForModel(byokDefaultEffort, modelId);
        }

        var isCurrentModel = CurrentChat?.Id == chat.Id
            && string.Equals(SelectedModel, modelId, StringComparison.Ordinal);
        var storedEffort = isCurrentModel
            ? GetPersistedReasoningEffortPreference()
            : _dataStore.Data.Settings.ReasoningEffort;

        if (string.IsNullOrWhiteSpace(storedEffort))
            return null;

        return ResolveReasoningEffortForModel(storedEffort, modelId);
    }

    // Resolves a reasoning effort against a model's capabilities. ModelSelectionHelper.NormalizeEffort returns
    // null in three very different situations: (a) a known model has no reasoning-effort support (e.g.
    // claude-sonnet-4.5), (b) a BYOK model unknown to the already-applied local catalog — that catalog is
    // synchronous and authoritative, so unknown genuinely means no efforts — and (c) a native model unknown to
    // this surface, which can only mean the authoritative SDK catalog has not been applied yet (startup injects
    // BYOK entries first, so a non-empty map is not proof it loaded). Only (c) preserves the stored effort, and
    // only until the SDK catalog arrives; afterwards a native model absent from the catalog is retired/pinned.
    // Anywhere else we drop the effort rather than forward an unsupported value to the SDK: forwarding it errors
    // the turn on session setup and, on a mid-session model switch, is swallowed and silently keeps the previous
    // model — which would defeat a manage_chats model override.
    internal string? ResolveReasoningEffortForModel(string? storedEffort, string? modelId)
    {
        if (CopilotModelCatalog.IsAutoSelection(modelId))
            return null;
        // An agent's efforts can be unknown until its session opens, which then checks the stored one.
        if (AgentRuntimeRegistry.IsAgentModel(modelId))
            return EffortsFor(modelId) is { } efforts ? MatchEffort(efforts, storedEffort) : storedEffort;
        var normalized = ModelSelectionHelper.NormalizeEffort(
            storedEffort,
            modelId,
            _modelReasoningEfforts,
            _modelDefaultEfforts);
        if (normalized is not null)
            return normalized;

        if (!string.IsNullOrWhiteSpace(modelId)
            && (_modelReasoningEfforts.ContainsKey(modelId)
                || (Lumi.Services.ByokConfigHelper.IsByokModel(modelId) && _byokModelCatalogLoaded)))
        {
            return null;
        }

        return _nativeModelCatalogLoaded ? null : storedEffort;
    }

    // Resolves a context-window tier against a specific model, mirroring ResolveReasoningEffortForModel.
    // Unlike ResolveSelectedContextWindowTierForChat this never consults the live composer selection, so a
    // caller that is acting on a model OTHER than the one currently displayed (a manage_chats per-send model
    // override, where SelectedModel still holds the pre-override model) resolves against the model the SDK
    // will actually use. Routing such a call through the composer would normalize the stored tier against the
    // displayed model first, collapsing an explicit long-context selection to null and then to Default.
    internal string? ResolveContextWindowTierForModel(string? storedTier, string? modelId)
        => ModelSelectionHelper.NormalizeContextWindowTier(storedTier, modelId, _modelsWithLongContext);

    internal string? ResolveSelectedContextWindowTierForChat(Chat chat, string? modelId)
    {
        var storedTier = CurrentChat?.Id == chat.Id
            ? GetSelectedContextWindowTier()
            : !string.IsNullOrWhiteSpace(chat.LastContextWindowTierUsed)
                ? chat.LastContextWindowTierUsed
                : _dataStore.Data.Settings.ContextWindowTier;

        return ModelSelectionHelper.NormalizeContextWindowTier(storedTier, modelId, _modelsWithLongContext);
    }

    private void SyncSelectedQualityFromState(string? modelId = null, string? preferredEffort = null)
    {
        if (QualityLevels is null)
        {
            SetSelectedQualityValue(null);
            return;
        }

        var selectedModelId = modelId ?? SelectedModel;
        if (EffortsFor(selectedModelId) is { } efforts)
        {
            var preferred = preferredEffort ?? StoredAgentEffort;
            var selected = MatchEffort(efforts, preferred) ?? efforts.Current;
            SetSelectedQualityValue(selected is null ? null : ModelSelectionHelper.EffortToDisplay(selected));
            return;
        }
        if (GetAutoTierQualityFor(selectedModelId) is { } tierQuality)
        {
            SetSelectedQualityValue(tierQuality);
            return;
        }
        var effectiveEffort = preferredEffort;
        if (string.IsNullOrWhiteSpace(effectiveEffort)
            && Lumi.Services.ByokConfigHelper.IsByokModel(selectedModelId)
            && string.IsNullOrWhiteSpace(CurrentChat?.LastReasoningEffortUsed)
            && _modelDefaultEfforts.TryGetValue(selectedModelId!, out var byokDefaultEffort))
        {
            effectiveEffort = byokDefaultEffort;
        }

        var display = ModelSelectionHelper.ResolveSelectedQualityDisplay(
            effectiveEffort ?? GetStoredReasoningEffortPreference(),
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
            preferredTier ?? GetStoredContextWindowTierPreference(),
            modelId ?? SelectedModel,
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

    internal void ApplyModelSelection(string? modelId, string? reasoningEffort, string? contextWindowTier = null)
    {
        // The agent may still have to say which efforts the model offers.
        if (CurrentChat is null && AgentRuntimeRegistry.IsAgentModel(modelId))
            _draftAgentEffort = reasoningEffort;
        _suppressModelSelectionSideEffects = true;
        try
        {
            SetSelectedModelValue(modelId);
            SyncSelectedQualityFromState(modelId, reasoningEffort);
            SyncSelectedContextWindowTierFromState(modelId, contextWindowTier);
        }
        finally
        {
            _suppressModelSelectionSideEffects = false;
        }
    }

    partial void OnSelectedQualityChanged(string? value)
    {
        if (_suppressSelectedQualitySync || _suppressModelSelectionSideEffects || IsEditingMessage)
            return;

        if (AgentRuntimeRegistry.IsAgentModel(SelectedModel))
        {
            if (CurrentChat is { } chat)
            {
                chat.LastReasoningEffortUsed = SelectedAgentEffort;
                if (chat.Messages.Count == 0)
                    QueueSaveChatIndex(chat);
                else
                    QueueModelSelectionSave(chat);
            }
            else
                _draftAgentEffort = SelectedAgentEffort;
            return;
        }

        if (CopilotModelCatalog.GetAutoTierQualityLevels(SelectedModel, _modelOptionMetadata.Keys) is not null)
        {
            var selection = CopilotModelCatalog.ResolveAutoTierQuality(SelectedModel, value, _modelOptionMetadata.Keys);
            if (selection is not null)
            {
                if (IsLaunchpadSetupApplied && CurrentChat is null or { Messages.Count: 0 })
                {
                    ApplyModelSelection(selection, GetStoredReasoningEffortPreference(), GetSelectedContextWindowTier());
                    if (CurrentChat is { } draft)
                        draft.LastModelUsed = selection;
                }
                else
                    SelectedModel = selection;
            }
            else
            {
                Debug.WriteLine($"[Lumi] Unsupported Fusion effort selection: {value}");
                SyncSelectedQualityFromState();
            }
            return;
        }

        var effort = GetPersistedReasoningEffortPreference();
        var persistedEffort = effort ?? string.Empty;

        if (CurrentChat is null || CurrentChat.Messages.Count == 0)
        {
            // Tuning a launchpad setup must not overwrite global defaults.
            if (IsLaunchpadSetupApplied)
                return;

            var shouldSave = false;
            if (_dataStore.Data.Settings.ReasoningEffort != persistedEffort)
            {
                _dataStore.Data.Settings.ReasoningEffort = persistedEffort;
                shouldSave = true;
            }

            if (CurrentChat is { } emptyChat
                && Lumi.Services.ByokConfigHelper.IsByokModel(SelectedModel)
                && !string.IsNullOrWhiteSpace(effort)
                && emptyChat.LastReasoningEffortUsed != effort)
            {
                emptyChat.LastReasoningEffortUsed = effort;
                shouldSave = true;
            }

            if (shouldSave)
                _dataStore.Save();

            DefaultModelSelectionChanged?.Invoke(SelectedModel ?? string.Empty, effort, GetSelectedContextWindowTier());
            return;
        }

        if (CurrentChat.LastReasoningEffortUsed != effort)
            CurrentChat.LastReasoningEffortUsed = effort;

        QueueModelSelectionSave();
        QueueMidSessionModelSelectionSync();
    }

    partial void OnSelectedContextWindowTierChanged(string? value)
    {
        if (_suppressSelectedContextWindowTierSync || _suppressModelSelectionSideEffects || IsEditingMessage)
            return;

        var contextTier = GetSelectedContextWindowTier();
        if (contextTier is null)
            return;

        if (CurrentChat is { } activeChat)
        {
            var runtime = GetOrCreateRuntimeState(activeChat.Id);
            InvalidateContextForSelectionChange(activeChat, SelectedModel, contextTier);
            ApplySelectedContextTokenLimit(
                activeChat,
                runtime,
                ResolveSelectedModelForChat(activeChat),
                contextTier,
                updateDisplayed: true);
        }

        if (CurrentChat is null || CurrentChat.Messages.Count == 0)
        {
            if (IsLaunchpadSetupApplied)
                return;

            if (_dataStore.Data.Settings.ContextWindowTier != contextTier)
            {
                _dataStore.Data.Settings.ContextWindowTier = contextTier;
                _dataStore.Save();
            }

            var defaultEffort = Lumi.Services.ByokConfigHelper.IsByokModel(SelectedModel)
                ? _dataStore.Data.Settings.ReasoningEffort
                : GetPersistedReasoningEffortPreference();
            DefaultModelSelectionChanged?.Invoke(SelectedModel ?? string.Empty, defaultEffort, contextTier);
            return;
        }

        if (CurrentChat.LastContextWindowTierUsed != contextTier)
            CurrentChat.LastContextWindowTierUsed = contextTier;

        QueueModelSelectionSave();
        QueueMidSessionModelSelectionSync();
    }

    private void InitializeMvvmUiState()
    {
        SendWithEnter = _dataStore.Data.Settings.SendWithEnter;
        ShowAmbientPresence = _dataStore.Data.Settings.ShowAmbientPresence;
        AnimatePresenceWhileWorking = _dataStore.Data.Settings.AnimatePresenceWhileWorking;
        PresenceBrightness = SettingsViewModel.PresenceBrightnessMultiplier(_dataStore.Data.Settings.PresenceBrightness);

        ActiveSkillChips.CollectionChanged += OnActiveSkillChipsCollectionChanged;
        ActiveMcpChips.CollectionChanged += OnActiveMcpChipsCollectionChanged;
        // With no connectors at all, the connector button invites the user to find some.
        AvailableMcpChips.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ConnectorsButtonToolTip));
        PendingAttachmentItems.CollectionChanged += OnPendingAttachmentItemsCollectionChanged;

        RefreshComposerCatalogs();
        SyncComposerAgentSelectionFromState();
        SyncComposerProjectSelectionFromState();
        RefreshProjectBadge();
        RefreshAgentBadge();
        UpdateQualityLevels(SelectedModel);
        UpdateContextWindowTiers(SelectedModel);
        QueueRefreshCodingProjectState();
    }

    public void RefreshComposerCatalogs(bool syncProjectContextMcpSelections = true)
    {
        if (CurrentChat is null && _pendingProjectId.HasValue && GetCurrentProject() is null)
        {
            _pendingProjectId = null;
            ApplyDraftProjectWorkspaceDefault(ActiveProjectFilterId);
            OnPropertyChanged(nameof(CurrentChat));
            NotifyPermissionPropertiesChanged();
            QueueRefreshCodingProjectState();
        }

        var query = BuildCapabilityQuery();
        var capabilities = _capabilityCatalog.GetSnapshot(query);
        RefreshComposerCatalogs(capabilities, syncProjectContextMcpSelections);
    }

    private void RefreshComposerCatalogs(
        CapabilitySnapshot capabilities,
        bool syncProjectContextMcpSelections = true)
    {
        ReplaceCollection(AvailableAgentChips, BuildCapabilityChips(capabilities, CapabilityKind.Agent));
        ReplaceCollection(AvailableSkillChips, BuildCapabilityChips(capabilities, CapabilityKind.Skill));
        RefreshComposerMcpCatalog(capabilities, syncProjectContextMcpSelections);
        RefreshActiveSkillChipsFromState();

        ReplaceCollection(AvailableProjectChips,
            _dataStore.Data.Projects
                .OrderBy(p => p.Name)
                .Select(p => new StrataComposerChip(
                    p.Name,
                    "📁",
                    SecondaryText: BuildProjectInlineCompletionSecondaryText(p),
                    Value: p.Id.ToString())));

        SyncComposerProjectSelectionFromState();
        RefreshProjectBadge();
    }

    private void RefreshComposerMcpCatalog(CapabilitySnapshot capabilities, bool syncProjectContextMcpSelections)
    {
        var mcpChips = capabilities
            .UserInvocable(CapabilityKind.McpServer)
            .Select(capability => ToMcpChip(capability))
            .ToList();
        ReplaceCollection(AvailableMcpChips, mcpChips);
        IsConnectorCatalogLoading = !capabilities.IsComplete;

        var discoveredMcpNames = DefaultDiscoveredMcpNames(capabilities).ToList();

        // Drop discovered MCPs that are no longer offered here (a previous project's servers), then
        // auto-select newly discovered ones. Auto-selection only applies while the selection has no
        // explicit choice behind it: once the user curates the list — on the chat, or on a draft
        // that has no chat yet — a later refresh must not resurrect a server they deselected.
        var autoSelectDiscovered = CurrentChat is { } currentChat
            ? !currentChat.HasExplicitMcpServerSelection
            : !_draftMcpSelectionCurated;
        List<StrataComposerChip> staleProjectContextMcps;
        var addedProjectContextMcps = false;
        _suppressActiveMcpCollectionSync = true;
        try
        {
            // Only prune against a complete snapshot: while Copilot discovery is still in flight the
            // list is empty, and pruning then would wipe (and persist away) the chat's saved servers.
            // A selection is stale when the resolved catalog no longer offers it at all — including a
            // saved name that never resolved, which otherwise stays checked forever because it has no
            // source hint to recognise it by.
            staleProjectContextMcps = capabilities.IsComplete
                ? ActiveMcpChips.OfType<StrataComposerChip>()
                    .Where(chip => capabilities.FindMcpServer(chip.Name) is null
                                   || (IsDiscoveredMcpChip(chip)
                                       && !discoveredMcpNames.Contains(chip.Name, NameComparer)))
                    .ToList()
                : [];
            foreach (var stale in staleProjectContextMcps)
            {
                ActiveMcpServerNames.Remove(stale.Name);
                ActiveMcpChips.Remove(stale);
            }

            if (autoSelectDiscovered)
            {
                foreach (var name in discoveredMcpNames)
                {
                    if (!ActiveMcpServerNames.Contains(name))
                    {
                        ActiveMcpServerNames.Add(name);
                        ActiveMcpChips.Add(mcpChips.First(chip => NameComparer.Equals(chip.Name, name)));
                        addedProjectContextMcps = true;
                    }
                }
            }
        }
        finally
        {
            _suppressActiveMcpCollectionSync = false;
        }

        // Persist discovered MCPs to the chat so they survive reload. This is auto-population, not
        // user curation, so it must not stop a later refresh from offering newly discovered servers.
        if (syncProjectContextMcpSelections
            && (addedProjectContextMcps || staleProjectContextMcps.Count > 0)
            && !IsLoadingChat)
            SyncActiveMcpsToChat(userCurated: false);

        // A chat restored before discovery landed holds selections as bare names. Re-resolving them
        // against the current snapshot upgrades those placeholders to real capabilities — giving
        // them their source hint and description, and making them eligible for pruning once the
        // snapshot is complete and the capability is genuinely gone.
        UpgradeActiveMcpChips(capabilities);
    }

    private static IEnumerable<string> DefaultDiscoveredMcpNames(CapabilitySnapshot capabilities)
        => capabilities.UserInvocable(CapabilityKind.McpServer)
            .Where(static capability => !capability.Origin.IsLumi)
            .Select(static capability => capability.Name);

    private void QueueCapabilityRefresh(CapabilityQuery query, bool forceRefresh = false)
    {
        if (_isDisposed)
            return;

        _ = LoadCapabilitiesAndRefreshAsync(
            new WeakReference<ChatViewModel>(this),
            _capabilityCatalog,
            query,
            forceRefresh);
    }

    private static async Task LoadCapabilitiesAndRefreshAsync(
        WeakReference<ChatViewModel> target,
        CapabilityCatalog catalog,
        CapabilityQuery query,
        bool forceRefresh)
    {
        try
        {
            await catalog
                .LoadAsync(query, forceRefresh)
                .ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (!target.TryGetTarget(out var viewModel)
                    || viewModel._isDisposed
                    || !query.Equals(viewModel.BuildCapabilityQuery()))
                {
                    return;
                }

                viewModel.RefreshComposerCatalogs(catalog.GetSnapshot(query));
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Capabilities] Composer refresh failed: {ex.Message}");
        }
    }

    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// True for an MCP chip Lumi did not configure itself — it was discovered by the Copilot
    /// runtime (workspace config, user profile or a plugin) and is auto-selected for the chat.
    /// </summary>
    private static bool IsDiscoveredMcpChip(StrataComposerChip chip)
        => chip.SourceLabel is { Length: > 0 }
           && !string.Equals(chip.SourceLabel, CapabilityOrigin.Lumi.Label, StringComparison.Ordinal);

    /// <summary>
    /// Replaces active MCP chips that were built from a name alone with the resolved capability, so
    /// a selection restored before discovery landed ends up indistinguishable from one made after.
    /// </summary>
    private void UpgradeActiveMcpChips(CapabilitySnapshot capabilities)
    {
        _suppressActiveMcpCollectionSync = true;
        try
        {
            for (var i = 0; i < ActiveMcpChips.Count; i++)
            {
                if (ActiveMcpChips[i] is not StrataComposerChip { SourceLabel: null or "" } chip)
                    continue;

                if (capabilities.FindMcpServer(chip.Name) is { } resolved)
                    ActiveMcpChips[i] = WithMcpIssue(ToMcpChip(resolved));
            }
        }
        finally
        {
            _suppressActiveMcpCollectionSync = false;
        }
    }

    /// <summary>
    /// Projects capabilities onto composer chips. Lumi entries carry their configured glyph and
    /// Copilot-discovered entries carry a kind glyph; both expose a source hint so the picker can
    /// tell the user where a capability came from.
    /// </summary>
    private static List<StrataComposerChip> BuildCapabilityChips(CapabilitySnapshot capabilities, CapabilityKind kind)
        => capabilities
            .UserInvocable(kind)
            .Select(capability => new StrataComposerChip(
                capability.Name,
                string.IsNullOrWhiteSpace(capability.Glyph) ? DefaultGlyph(kind) : capability.Glyph!,
                SecondaryText: BuildChipSearchText(capability.DisplayDescription ?? capability.Description, capability.Content),
                Value: capability.LumiId?.ToString(),
                SourceLabel: capability.SourceLabel))
            .ToList();

    private static string DefaultGlyph(CapabilityKind kind) => kind switch
    {
        CapabilityKind.Agent => CopilotSdkCapabilityProvider.AgentGlyph,
        CapabilityKind.Skill => CopilotSdkCapabilityProvider.SkillGlyph,
        CapabilityKind.McpServer => CopilotSdkCapabilityProvider.McpGlyph,
        _ => "✦",
    };

    private static string? BuildChipSearchText(string? summary, string? fallback, int maxLength = 140)
    {
        if (!string.IsNullOrWhiteSpace(summary))
            return CollapseInlineCompletionText(summary, maxLength);

        if (string.IsNullOrWhiteSpace(fallback))
            return null;

        return CollapseInlineCompletionText(fallback, maxLength);
    }

    private static string? CollapseInlineCompletionText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var collapsed = string.Join(
            " ",
            value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        if (collapsed.Length <= maxLength)
            return collapsed;

        return collapsed[..(maxLength - 3)] + "...";
    }

    public void HandleFileQueryChanged(string query)
    {
        _fileSearchCts?.Cancel();
        _fileSearchCts?.Dispose();

        var cts = new CancellationTokenSource();
        _fileSearchCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                // A small debounce avoids filesystem churn while the user is still typing.
                await Task.Delay(90, token);
                if (token.IsCancellationRequested)
                    return;

                var results = SearchFiles(query, cancellationToken: token);
                if (token.IsCancellationRequested)
                    return;

                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested)
                        return;

                    AvailableFileSuggestions = results;
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException)
            {
                // Expected when query changes quickly.
            }
        }, token);
    }

    public void HandleFileSelected(string filePath)
    {
        AddAttachment(filePath);
    }

    partial void OnCurrentChatChanged(Chat? value)
    {
        _pickedDraftAgent = false;
        _draftAgentEffort = null;
        if (HasAgentChoices(value) || HasAgentChoices(_currentChatTitleSource))
            RebuildModelOptions();
        // The surface's builder lays out the chat it shows from now on, a new chat's first message included.
        _transcriptBuilder.IsCompanionChat = value?.IsCompanion == true;
        RefreshChatConfiguration();
        RefreshComposerRunOptions();
        CancelVoice();
        OnPropertyChanged(nameof(IsPreparingEditedResend));
        if (value is null)
        {
            _draftApprovalMode = null;
            _draftSandboxDisabled = false;
        }
        RefreshPermissionRequests(showInTranscript: false);
        NotifyPermissionPropertiesChanged();
        Workspace.Chat = value;
        RefreshWorkspaceJobs();
        OnPropertyChanged(nameof(IsAwaitingInput));
        _launchpadBaseline = null;
        ResetContextDetailsForChatChange(value);
        OnPropertyChanged(nameof(SessionCostDisplay));
        NotifyCopilotCreditUsageChanged();
        IsSessionActive = value?.IsSessionActive == true;
        NotifyChatPausePropertiesChanged();
        SyncQueuedSends();
        ApplyMcpWaitAction();
        BackgroundActivityText = Loc.Get("Chat_BackgroundActivity");
        ResetBackgroundActivityItems();

        if (_currentChatTitleSource is not null)
            _currentChatTitleSource.PropertyChanged -= OnCurrentChatPropertyChanged;

        _currentChatTitleSource = value;
        if (_currentChatTitleSource is not null)
            _currentChatTitleSource.PropertyChanged += OnCurrentChatPropertyChanged;

        NotifyCompanionChanged();
        OnPropertyChanged(nameof(IsWelcomeVisible));
        OnPropertyChanged(nameof(IsChatVisible));
        NotifyCheckoutChanged();
        NotifyTokenPropertiesChanged();
        SyncComposerProjectSelectionFromState();
        RefreshProjectBadge();

        if (value is null)
        {
            _suggestionDisplayChatId = null;
            // Returning to welcome — clear transcript suggestions
            ClearSuggestions();
            RefreshComposerCatalogs(); // Re-scan for welcome state (no project)
        }
        else
        {
            _suggestionDisplayChatId = value.Id;
        }
    }

    private void OnCurrentChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Chat.Title))
            OnPropertyChanged(nameof(CurrentChatTitle));
        else if (e.PropertyName == nameof(Chat.SessionCost))
            OnPropertyChanged(nameof(SessionCostDisplay));
        else if (e.PropertyName == nameof(Chat.IsSessionActive))
        {
            IsSessionActive = CurrentChat?.IsSessionActive == true;
            if (CurrentChat is { } chat && _runtimeStates.TryGetValue(chat.Id, out var runtime))
                RefreshChatPauseState(runtime);
        }
        else if (e.PropertyName is nameof(Chat.IsPaused) or nameof(Chat.IsPausePending))
        {
            if (CurrentChat is { } chat && _runtimeStates.TryGetValue(chat.Id, out var runtime))
                runtime.PauseGate.SetPaused(chat.IsPaused);
            NotifyChatPausePropertiesChanged();
        }
        else if (e.PropertyName == nameof(Chat.UnfinishedTurn))
            OnPropertyChanged(nameof(ShowContinuationStatus));
    }

    partial void OnActiveAgentChanged(LumiAgent? value)
    {
        SyncComposerAgentSelectionFromState();
        RefreshAgentBadge();
    }

    partial void OnHasUsedBrowserChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowBrowserToggle));
        Workspace.HasBrowser = value;
    }

    partial void OnGitChangedFileCountChanged(int value)
    {
        OnPropertyChanged(nameof(GitChangesLabel));
    }

    partial void OnGitBranchChanged(string? value)
    {
        OnPropertyChanged(nameof(GitBranchLabel));
        OnPropertyChanged(nameof(GitFolderName));
    }

    partial void OnIsRefreshingGitStatusChanged(bool value)
    {
        OnPropertyChanged(nameof(GitChangesLabel));
        OnPropertyChanged(nameof(GitBranchLabel));
        if (!value)
            RefreshWorkspaceGit();
    }

    partial void OnSelectedAgentNameChanged(string? value)
    {
        if (_suppressComposerAgentSync)
            return;

        ApplyComposerAgentSelection(value);
    }

    public void ApplyComposerAgentSelection(string? value)
    {
        if (IsLoadingChat)
        {
            SyncComposerAgentSelectionFromState();
            return;
        }

        if (string.Equals(ActiveAgent?.Name, value, StringComparison.Ordinal)
            && string.Equals(SelectedSdkAgentName, value, StringComparison.Ordinal))
            return;

        if (string.IsNullOrWhiteSpace(value))
        {
            SetActiveAgent(null);
            SelectedSdkAgentName = null;
            return;
        }

        // Resolve against the capability snapshot rather than the composer's chips: a background or
        // remote-driven surface may not have painted a picker yet, and the snapshot also matches
        // case- and slug-insensitively so a caller need not know the exact authored spelling.
        // Only a capability the user may pick counts — an agent marked subagent-only is delegable
        // but must not become the active persona.
        var capability = GetCapabilities().FindAgent(value);
        if (capability is not { IsEnabled: true, IsUserInvocable: true })
        {
            SyncComposerAgentSelectionFromState();
            return;
        }

        if (capability.LumiId is { } lumiId
            && _dataStore.Data.Agents.FirstOrDefault(a => a.Id == lumiId) is { } lumiAgent)
        {
            SelectedSdkAgentName = null; // Clear SDK agent when switching to Lumi agent
            SetActiveAgent(lumiAgent);
            return;
        }

        SetActiveAgent(null); // Clear Lumi agent when switching to a Copilot agent
        // Persist the canonical name so the session and the picker agree on one spelling.
        SelectedSdkAgentName = capability.Name;
    }

    partial void OnSelectedProjectNameChanged(string? value)
    {
        if (_suppressComposerProjectSync)
            return;

        if (string.IsNullOrWhiteSpace(value))
        {
            ClearProjectId();
            ComposerProjectFilterRequested?.Invoke(null);
            return;
        }

        var project = _dataStore.Data.Projects.FirstOrDefault(p => p.Name == value);
        if (project is null)
        {
            SyncComposerProjectSelectionFromState();
            return;
        }

        // A started chat moves to the project, as Move to Project does: its next turn resumes the same
        // session with the project's instructions and folder. A filtered sidebar follows it, unless a send
        // reserved for the chat kept it where it was.
        SetProjectId(project.Id);
        if (CurrentChat is null || CurrentChat.ProjectId == project.Id)
            ComposerProjectFilterRequested?.Invoke(project.Id);
    }

    private void SyncComposerAgentSelectionFromState()
    {
        _suppressComposerAgentSync = true;
        try
        {
            // Prefer SDK agent name if set, otherwise use Lumi agent
            SelectedAgentName = SelectedSdkAgentName ?? ActiveAgent?.Name;
            SelectedAgentGlyph = SelectedSdkAgentName is not null ? ExternalAgentGlyph : (ActiveAgent?.IconGlyph ?? "◉");
        }
        finally
        {
            _suppressComposerAgentSync = false;
        }
    }

    /// <summary>Keeps the project label and suggestion-filtering identity aligned with chat context.</summary>
    public void SyncComposerProjectSelectionFromState()
    {
        _suppressComposerProjectSync = true;
        try
        {
            var project = GetCurrentProject();
            SelectedProjectValue = project?.Id.ToString();
            SelectedProjectName = project?.Name;
        }
        finally
        {
            _suppressComposerProjectSync = false;
        }
    }

    private void RefreshProjectBadge()
    {
        var projectName = GetCurrentProjectName();
        ProjectBadgeText = string.IsNullOrWhiteSpace(projectName) ? null : projectName;
        RefreshHeaderMark();
    }

    private void RefreshAgentBadge()
    {
        if (SelectedSdkAgentName is not null)
            AgentBadgeText = SelectedSdkAgentName;
        else
            AgentBadgeText = ActiveAgent?.Name;
        RefreshHeaderMark();
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> values)
    {
        target.Clear();
        foreach (var value in values)
            target.Add(value);
    }

    private static string? BuildProjectInlineCompletionSecondaryText(Project project)
    {
        if (!string.IsNullOrWhiteSpace(project.WorkingDirectory))
            return CollapseInlineCompletionText(project.WorkingDirectory, 80);

        if (project.AdditionalContextDirectories.Count > 0)
            return CollapseInlineCompletionText(ProjectContextDirectoryHelper.FormatFolderList(project.AdditionalContextDirectories), 80);

        return BuildChipSearchText(project.Instructions, null);
    }

    private void OnPendingAttachmentItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasPendingAttachments));
    }

    private void OnActiveSkillChipsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (IsLoadingChat)
            return;

        if (args.Action == NotifyCollectionChangedAction.Add && args.NewItems is not null)
        {
            foreach (var item in args.NewItems)
            {
                if (item is StrataComposerChip chip)
                    RegisterSkillIdByName(chip.Name);
            }
        }
    }

    private void OnActiveMcpChipsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        OnMcpIssuesChanged();

        if (IsLoadingChat || _suppressActiveMcpCollectionSync)
            return;

        if (args.Action == NotifyCollectionChangedAction.Add && args.NewItems is not null)
        {
            foreach (var item in args.NewItems)
            {
                if (item is StrataComposerChip chip)
                    RegisterMcpByName(chip.Name);
            }
            return;
        }

        if (args.Action == NotifyCollectionChangedAction.Remove && args.OldItems is not null)
        {
            var removed = args.OldItems.OfType<StrataComposerChip>().Select(chip => chip.Name).ToList();
            foreach (var name in removed)
            {
                ActiveMcpServerNames.Remove(name);
                _ = SetMcpEnabledOnSessionAsync(name, enabled: false);
            }
            ForgetMcpIssues(removed);
            SyncActiveMcpsToChat();
            return;
        }

        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var name in ActiveMcpServerNames.ToList())
                _ = SetMcpEnabledOnSessionAsync(name, enabled: false);

            ForgetMcpIssues(null);
            ActiveMcpServerNames.Clear();
            SyncActiveMcpsToChat();
        }
    }

    /// <summary>Raised when the composer should receive focus (e.g., after attaching files or voice toggle).</summary>
    public event Action? FocusComposerRequested;

    /// <summary>Raised when entering host-owned edit mode so the input focuses at the end once.</summary>
    public event Action? FocusComposerAtEndRequested;

    // ── Attach files (requires view interaction for file picker) ──

    /// <summary>Raised when user requests file attachment. The view handles the file picker dialog.</summary>
    public event Action? AttachFilesRequested;

    [RelayCommand]
    private void RequestAttachFiles()
    {
        AttachFilesRequested?.Invoke();
    }

    // ── Chip removal commands (bound via Strata ICommand properties) ──

    [RelayCommand]
    private void RemoveAgent()
    {
        ApplyComposerAgentSelection(null);
    }

    [RelayCommand]
    private void RemoveProject()
    {
        SelectedProjectName = null;
    }

    [RelayCommand]
    private void RemoveSkill(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
            RemoveSkillByName(name);
    }

    [RelayCommand]
    private void RemoveMcp(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
            RemoveMcpByName(name);
    }

    // ── File autocomplete commands ──

    [RelayCommand]
    private void HandleFileQuery(string? query)
    {
        HandleFileQueryChanged(query ?? "");
    }

    [RelayCommand]
    private void HandleFileSelection(string? filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            HandleFileSelected(filePath);
            FocusComposerRequested?.Invoke();
        }
    }

    // ── Clipboard paste (View handles actual clipboard access, ViewModel handles attachment) ──

    /// <summary>Raised when the composer detects a clipboard image paste.
    /// The view should read the clipboard, save the image, and call <see cref="AddAttachment"/>.</summary>
    public event Action? ClipboardPasteRequested;

    [RelayCommand]
    private void RequestClipboardPaste()
    {
        ClipboardPasteRequested?.Invoke();
    }

    // ── Session Mode commands ──

    [RelayCommand]
    private async Task RefreshPlan()
    {
        if (_activeSession is not { } session) return;
        try
        {
            var (exists, content) = await session.ReadSessionPlanAsync();
            if (_activeSession != session) return;
            HasPlan = exists;
            PlanContent = content;
        }
        catch { /* best effort */ }
    }

    // ── SDK-discovered agent commands ──

    partial void OnSelectedSdkAgentNameChanged(string? value)
    {
        SyncComposerAgentSelectionFromState();
        RefreshAgentBadge();

        if (_suppressAgentSelectionSideEffects || IsEditingMessage)
            return;

        if (CurrentChat is not null)
        {
            if (string.Equals(CurrentChat.SdkAgentName, value, StringComparison.Ordinal))
                return;

            CurrentChat.SdkAgentName = value;
            QueueSaveChat(CurrentChat, saveIndex: true);

            // A Copilot agent is applied by the runtime, not by rewriting the system prompt, so an
            // agent change is a live session operation. Recreating the session here would discard
            // the model's real conversation state and replay the transcript back to it as text.
            if (_activeSession is not null)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    _ = SelectAgentOnSessionAsync(value);
                else if (ActiveAgent is null)
                    _ = DeselectAgentOnSessionAsync();
            }
        }
    }

    [RelayCommand]
    private void ClearSdkAgent()
    {
        SelectedSdkAgentName = null;
    }

    // ── Account Quota ──

    public Task RefreshQuotaAsync() => _agentRuntimes.Default.Service is { } service
        ? RefreshQuotaAsync(service) : Task.CompletedTask;

    private async Task RefreshQuotaAsync(IAgentService service)
    {
        try
        {
            var quota = await service.GetAccountQuotaAsync();
            if (quota?.QuotaSnapshots is not { Count: > 0 }) return;

            // Use the first (primary) quota snapshot
            var snapshot = quota.QuotaSnapshots.Values.First();

            Dispatcher.UIThread.Post(() =>
            {
                QuotaRemainingPercent = snapshot.RemainingPercentage;
                IsQuotaLow = QuotaRemainingPercent < 20;

                var used = snapshot.UsedRequests;
                var total = snapshot.EntitlementRequests;
                var reset = snapshot.ResetDate;

                if (total > 0)
                    QuotaDisplayText = Loc.Get(nameof(Loc.Chat_QuotaRequestsRemaining), used, total, QuotaRemainingPercent);
                else
                    QuotaDisplayText = Loc.Get(nameof(Loc.Chat_QuotaRemaining), QuotaRemainingPercent);

                // Cache in settings for display
                var settings = _dataStore.Data.Settings;
                settings.QuotaRemainingPercentage = snapshot.RemainingPercentage;
                settings.QuotaUsedRequests = snapshot.UsedRequests;
                settings.QuotaEntitlementRequests = snapshot.EntitlementRequests;
                settings.QuotaResetDate = reset?.ToString("O");
            });
        }
        catch { /* best effort */ }
    }

    // ── Git / Coding project helpers ──────────────────────

    /// <summary>Gets the project's original directory, or an unassigned chat's saved workspace.</summary>
    private string GetProjectWorkingDirectory() => GetProjectWorkingDirectory(GetCurrentProject(), CurrentChat);

    /// <summary>The same for <paramref name="chat"/>, whichever chat is on screen.</summary>
    private string GetProjectWorkingDirectory(Chat chat)
        => GetProjectWorkingDirectory(
            chat.ProjectId is { } projectId ? _dataStore.Data.Projects.FirstOrDefault(p => p.Id == projectId) : null,
            chat);

    private static string GetProjectWorkingDirectory(Project? project, Chat? chat)
    {
        if (project is { WorkingDirectory: { Length: > 0 } dir } && Directory.Exists(dir))
            return dir;
        if (project is null
            && chat?.WorktreePath is { Length: > 0 } workspace
            && Directory.Exists(workspace))
            return workspace;
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>Detects whether the current project is a coding project and refreshes git state.</summary>
    public async Task RefreshCodingProjectState()
    {
        if (_isDisposed)
            return;
        // Increment version so any in-flight async refresh is discarded on completion.
        var version = Interlocked.Increment(ref _gitRefreshVersion);
        var cancellationToken = _gitRefreshCts.Token;

        try
        {
            // Always use the original project dir for git detection (not worktree)
            var projectDir = GetProjectWorkingDirectory();
            var isGit = GitService.IsGitRepo(projectDir);
            IsCodingProject = isGit;

            // Existing chats use their persisted worktree. Drafts preserve the user's pre-chat
            // selection, including the project's default-to-worktree preference.
            string? savedWorktreePath = null;
            if (CurrentChat?.WorktreePath is { Length: > 0 } savedWt && Directory.Exists(savedWt))
            {
                savedWorktreePath = savedWt;
                WorktreePath = savedWt;
                IsWorktreeMode = true;
            }
            else if (CurrentChat is not null || !isGit)
            {
                WorktreePath = null;
                IsWorktreeMode = false;
            }
            else if (WorktreePath is { Length: > 0 } draftWt && Directory.Exists(draftWt))
            {
                savedWorktreePath = draftWt;
                IsWorktreeMode = true;
            }
            else
            {
                WorktreePath = null;
            }

            if (!isGit)
            {
                GitBranch = null;
                GitChangedFileCount = 0;
                GitChangedFiles.Clear();
                _gitStatusDirectory = null;
                AvailableWorktrees.Clear();
                OnPropertyChanged(nameof(HasAvailableWorktrees));
                return;
            }

            // Use the effective dir (worktree or project) for status
            var workDir = savedWorktreePath ?? projectDir;
            var normalizedWorkDir = Path.GetFullPath(workDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var folderChanged = !string.Equals(_gitStatusDirectory, normalizedWorkDir, StringComparison.OrdinalIgnoreCase);
            if (folderChanged)
                GitBranch = null;
            _gitStatusDirectory = normalizedWorkDir;

            // Reset stale change data immediately; keep the branch visible while refreshing
            // the same coding context so the git pill does not flicker blank. Mark the refresh first:
            // the Workspace and the git pill keep showing the last git answer until this one settles,
            // unless that answer was about another folder.
            IsRefreshingGitStatus = true;
            GitChangedFileCount = 0;
            GitChangedFiles.Clear();
            if (folderChanged)
                RefreshWorkspaceGit();

            var branchTask = GitService.GetCurrentBranchAsync(workDir, cancellationToken);
            var changesTask = GitService.GetChangedFilesAsync(workDir, cancellationToken);
            var worktreesTask = GitService.ListWorktreeInfoAsync(projectDir, cancellationToken);

            await Task.WhenAll(branchTask, changesTask, worktreesTask).ConfigureAwait(false);

            var branch = await branchTask;
            var changes = await changesTask;
            var worktrees = await worktreesTask;

            // Exclude the main repo worktree (it's the "Local" option). git reports the main
            // worktree as the repository root, which differs from the project working directory
            // when that directory is a subfolder — so exclude by git root, not just project dir.
            // Normalize paths to handle forward/backward slash differences from git output.
            static string NormalizePath(string p) =>
                Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedProjectDir = NormalizePath(projectDir);
            var gitRoot = GitService.FindRepoRoot(projectDir);
            var normalizedGitRoot = gitRoot is not null ? NormalizePath(gitRoot) : normalizedProjectDir;
            worktrees.RemoveAll(w =>
            {
                var normalizedWorktree = NormalizePath(w.Path);
                return string.Equals(normalizedWorktree, normalizedProjectDir, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalizedWorktree, normalizedGitRoot, StringComparison.OrdinalIgnoreCase);
            });

            // A newer refresh was started while we were awaiting — discard these stale results.
            if (_isDisposed || cancellationToken.IsCancellationRequested || version != Volatile.Read(ref _gitRefreshVersion))
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Double-check inside the UI dispatch in case another refresh snuck in.
                if (_isDisposed || cancellationToken.IsCancellationRequested || version != Volatile.Read(ref _gitRefreshVersion))
                    return;

                GitBranch = branch;
                GitChangedFileCount = changes.Count;
                GitChangedFiles.Clear();
                foreach (var c in changes)
                    GitChangedFiles.Add(new GitFileChangeViewModel(c));

                AvailableWorktrees.Clear();
                foreach (var wt in worktrees)
                    AvailableWorktrees.Add(wt);
                OnPropertyChanged(nameof(HasAvailableWorktrees));
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (!_isDisposed && version == Volatile.Read(ref _gitRefreshVersion))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!_isDisposed && version == Volatile.Read(ref _gitRefreshVersion))
                        IsRefreshingGitStatus = false;
                });
            }
        }
    }

    private void QueueRefreshCodingProjectState()
    {
        _ = RefreshCodingProjectStateSafelyAsync();
    }

    /// <summary>Refreshes the git pill's status shortly after the agent edits
    /// workspace files, so the change count stays live while a turn is still running —
    /// independent of the IsBusy turn lifecycle. Throttled with a leading edge plus a
    /// trailing refresh: rapid successive edits update promptly but at most once per
    /// <see cref="GitRefreshMinInterval"/>. Must be called on the UI thread.</summary>
    private void QueueLiveGitRefresh()
    {
        if (!IsCodingProject)
            return;

        _gitRefreshThrottleCts?.Cancel();
        _gitRefreshThrottleCts?.Dispose();
        _gitRefreshThrottleCts = null;

        var sinceLast = DateTime.UtcNow - _lastLiveGitRefreshUtc;
        if (sinceLast >= GitRefreshMinInterval)
        {
            // Leading edge: nothing refreshed recently, so update immediately.
            _lastLiveGitRefreshUtc = DateTime.UtcNow;
            QueueRefreshCodingProjectState();
            return;
        }

        // Within the throttle window: schedule a single trailing refresh.
        var delay = GitRefreshMinInterval - sinceLast;
        var cts = new CancellationTokenSource();
        _gitRefreshThrottleCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_isDisposed || token.IsCancellationRequested)
                return;

            // Marshal back to the UI thread so the synchronous prefix of the refresh
            // (which mutates bound observable state) does not run off-thread.
            Dispatcher.UIThread.Post(() =>
            {
                if (_isDisposed || token.IsCancellationRequested)
                    return;
                _lastLiveGitRefreshUtc = DateTime.UtcNow;
                QueueRefreshCodingProjectState();
            });
        }, token);
    }

    private async Task RefreshCodingProjectStateSafelyAsync()
    {
        try
        {
            await RefreshCodingProjectState().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Lumi] Git status refresh failed: {ex}");
        }
    }

    /// <summary>Toggles worktree mode. Only works before a chat is created (on the welcome screen).
    /// The actual worktree is created lazily when the first message is sent.</summary>
    [RelayCommand]
    private async Task ToggleWorktreePreChat()
    {
        await SetWorktreeModePreChatAsync(!IsWorktreeMode);
    }

    [RelayCommand]
    private async Task SwitchToLocalPreChat()
    {
        await SetWorktreeModePreChatAsync(false);
    }

    [RelayCommand]
    private async Task SwitchToWorktreePreChat()
    {
        await SetWorktreeModePreChatAsync(true);
    }

    private async Task SetWorktreeModePreChatAsync(bool useWorktree)
    {
        // Locked once a chat exists
        if (CurrentChat is not null) return;

        var projectDir = GetProjectWorkingDirectory();
        if (useWorktree && !GitService.IsGitRepo(projectDir)) return;

        if (IsWorktreeMode == useWorktree) return;

        IsWorktreeMode = useWorktree;
        if (!IsWorktreeMode)
        {
            WorktreePath = null;
            // Refresh branch display back to the main repo
            var branch = await GitService.GetCurrentBranchAsync(projectDir).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                GitBranch = branch;
                RefreshCapabilities();
            });
        }
        else
        {
            RefreshCapabilities();
        }
    }

    internal readonly record struct ExternalWorktreeCreationResult(
        string? Error,
        string? WorktreePath,
        string? ProjectDirectory,
        bool CreatedByThisCall);

    internal Task<ExternalWorktreeCreationResult> CreateWorktreeForExternalChatAsync(Chat targetChat) =>
        CreateWorktreeForChatAsync(
            targetChat,
            attachments: null,
            userMessage: null,
            announceProgress: false);

    internal async Task<string?> ClearWorktreeForExternalChatAsync(Chat targetChat)
    {
        if (targetChat.WorktreePath is not { Length: > 0 } previousPath)
            return null;

        try
        {
            // Detach this chat without deleting the directory. Worktrees may be shared by a fork,
            // and even an unshared worktree can contain user changes that must never be discarded
            // just because the phone switches the first turn back to the local checkout.
            targetChat.WorktreePath = null;
            if (CurrentChat?.Id == targetChat.Id)
            {
                WorktreePath = null;
                IsWorktreeMode = false;
            }

            _dataStore.MarkChatChanged(targetChat);
            await _dataStore.SaveChatAsync(targetChat).ConfigureAwait(true);
            await _dataStore.SaveAsync().ConfigureAwait(true);
            QueueRefreshCodingProjectState();
            return null;
        }
        catch (Exception ex)
        {
            _dataStore.TrySetChatWorktreePath(targetChat, previousPath);
            if (CurrentChat?.Id == targetChat.Id)
            {
                WorktreePath = previousPath;
                IsWorktreeMode = true;
            }
            Trace.TraceWarning($"[Chat] Worktree removal failed for {targetChat.Id}: {ex}");
            return Loc.Get(nameof(Loc.Git_WorktreeRemoveFailed), ex.Message);
        }
    }

    internal async Task<string?> RemoveCreatedWorktreeForExternalChatAsync(
        Chat targetChat,
        string worktreePath,
        string projectDirectory)
    {
        DataStore.WorktreeCleanupReservation? cleanupReservation = null;
        var worktreeRemoved = false;
        try
        {
            cleanupReservation = _dataStore.TryReserveWorktreeCleanup(
                targetChat,
                worktreePath,
                out var isShared);
            if (cleanupReservation is null)
            {
                if (isShared)
                    return Loc.Git_CanceledSharedWorktreeKept;

                return Loc.Git_CanceledWorktreeCleaningUpKept;
            }

            if (CurrentChat?.Id == targetChat.Id)
            {
                WorktreePath = null;
                IsWorktreeMode = false;
            }

            // Persist the detachment before touching the directory. If this fails, the worktree is
            // preserved and the in-memory association is restored.
            _dataStore.MarkChatChanged(targetChat);
            await _dataStore.SaveChatAsync(targetChat).ConfigureAwait(true);
            await _dataStore.SaveAsync().ConfigureAwait(true);

            if (!await GitService
                    .RemoveWorktreeIfCleanAsync(projectDirectory, worktreePath)
                    .ConfigureAwait(true))
            {
                await RestoreTargetAssociationAsync().ConfigureAwait(true);
                return Loc.Git_CanceledChangedWorktreeKept;
            }

            worktreeRemoved = true;
            QueueRefreshCodingProjectState();
            return null;

            async Task RestoreTargetAssociationAsync()
            {
                if (cleanupReservation?.RestoreOwnerAssociation() != true)
                    return;

                if (CurrentChat?.Id == targetChat.Id)
                {
                    WorktreePath = worktreePath;
                    IsWorktreeMode = true;
                }

                _dataStore.MarkChatChanged(targetChat);
                await _dataStore.SaveChatAsync(targetChat).ConfigureAwait(true);
                await _dataStore.SaveAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            if (!worktreeRemoved && cleanupReservation?.RestoreOwnerAssociation() == true)
            {
                if (CurrentChat?.Id == targetChat.Id)
                {
                    WorktreePath = worktreePath;
                    IsWorktreeMode = true;
                }

                _dataStore.MarkChatChanged(targetChat);
                try
                {
                    await _dataStore.SaveChatAsync(targetChat).ConfigureAwait(true);
                    await _dataStore.SaveAsync().ConfigureAwait(true);
                }
                catch (Exception saveEx)
                {
                    Trace.TraceWarning($"[Chat] Restored worktree persistence failed for {targetChat.Id}: {saveEx}");
                }
            }

            Trace.TraceWarning($"[Chat] Canceled worktree cleanup failed for {targetChat.Id}: {ex}");
            return Loc.Get(nameof(Loc.Git_CanceledWorktreeRemoveFailed), ex.Message);
        }
        finally
        {
            cleanupReservation?.Dispose();
        }
    }

    private async Task<ExternalWorktreeCreationResult> CreateWorktreeForChatAsync(
        Chat targetChat,
        List<Attachment>? attachments,
        ChatMessage? userMessage,
        bool announceProgress)
    {
        if (targetChat.WorktreePath is { Length: > 0 } existingPath
            && Directory.Exists(existingPath))
        {
            if (CurrentChat?.Id == targetChat.Id)
            {
                WorktreePath = existingPath;
                IsWorktreeMode = true;
            }

            return new ExternalWorktreeCreationResult(
                null,
                existingPath,
                null,
                CreatedByThisCall: false);
        }

        var project = targetChat.ProjectId is { } projectId
            ? _dataStore.Data.Projects.FirstOrDefault(candidate => candidate.Id == projectId)
            : null;
        var projectDir = project?.WorkingDirectory;
        if (!GitService.IsGitRepo(projectDir ?? ""))
            return new ExternalWorktreeCreationResult(
                Loc.Git_WorktreeRequiresRepository,
                null,
                null,
                CreatedByThisCall: false);

        if (announceProgress)
        {
            var runtime = GetOrCreateRuntimeState(targetChat.Id);
            MarkRuntimeActive(runtime, Loc.Status_CreatingWorktree);
            if (CurrentChat?.Id == targetChat.Id)
                ApplyDisplayedRuntimeState(runtime);
        }

        try
        {
            var branchName = $"lumi/{targetChat.Id:N}"[..13];
            var creation = await GitService.CreateWorktreeWithOwnershipAsync(projectDir!, branchName);
            var path = creation.Path;
            if (path is null)
            {
                return new ExternalWorktreeCreationResult(
                    Loc.Git_WorktreeCreateFailedForChat,
                    null,
                    null,
                    CreatedByThisCall: false);
            }

            if (!IsExternalProjectContextCurrent(targetChat, project?.Id, projectDir))
            {
                if (creation.CreatedByThisCall)
                {
                    using var cleanupReservation = _dataStore.TryReserveWorktreeCleanup(
                        targetChat,
                        path,
                        out var isShared);
                    if (cleanupReservation is null || isShared)
                    {
                        return new ExternalWorktreeCreationResult(
                            Loc.Get(nameof(Loc.Git_ProjectChangedSharedWorktreeKept), path),
                            path,
                            projectDir,
                            CreatedByThisCall: true);
                    }

                    var removed = await GitService
                        .RemoveWorktreeIfCleanAsync(projectDir!, path)
                        .ConfigureAwait(true);
                    if (!removed)
                    {
                        return new ExternalWorktreeCreationResult(
                            Loc.Get(nameof(Loc.Git_ProjectChangedWorktreeWithChangesKept), path),
                            path,
                            projectDir,
                            CreatedByThisCall: true);
                    }
                }

                return new ExternalWorktreeCreationResult(
                    Loc.Git_ProjectChangedDuringWorktreeCreate,
                    null,
                    null,
                    CreatedByThisCall: false);
            }

            if (!_dataStore.TrySetChatWorktreePath(targetChat, path))
            {
                if (creation.CreatedByThisCall)
                {
                    using var cleanup = _dataStore.TryReserveWorktreeCleanup(
                        targetChat,
                        path,
                        out _);
                    if (cleanup is not null)
                        await GitService.RemoveWorktreeIfCleanAsync(projectDir!, path).ConfigureAwait(true);
                }
                return new ExternalWorktreeCreationResult(
                    Loc.Git_WorktreeCleaningUpAttachBlocked,
                    null,
                    null,
                    CreatedByThisCall: false);
            }
            if (CurrentChat?.Id == targetChat.Id)
            {
                WorktreePath = path;
                IsWorktreeMode = true;
            }

            if (attachments is { Count: > 0 } && userMessage is not null)
            {
                var effectiveWorktreeDir =
                    GitService.ResolveWorktreeWorkingDirectory(path, projectDir!);
                RebaseAttachmentPaths(attachments, userMessage, projectDir!, effectiveWorktreeDir);
            }

            _dataStore.MarkChatChanged(targetChat);
            if (announceProgress)
            {
                // Preserve the desktop send path's AutoSaveChats contract. The user message has
                // already been appended by this point, so direct persistence would save a chat
                // even when automatic chat persistence is disabled.
                QueueSaveChat(targetChat, saveIndex: false);
            }
            else
            {
                // A remote-created chat was already persisted before its first turn. Persist its
                // newly-created worktree metadata before acknowledging the remote send.
                try
                {
                    await _dataStore.SaveChatAsync(targetChat).ConfigureAwait(true);
                    await _dataStore.SaveAsync().ConfigureAwait(true);
                }
                catch (Exception saveException)
                {
                    _dataStore.TrySetChatWorktreePath(targetChat, null);
                    if (CurrentChat?.Id == targetChat.Id)
                    {
                        WorktreePath = null;
                        IsWorktreeMode = false;
                    }

                    var removed = false;
                    if (creation.CreatedByThisCall)
                    {
                        using var cleanup = _dataStore.TryReserveWorktreeCleanup(
                            targetChat,
                            path,
                            out _);
                        if (cleanup is not null)
                        {
                            removed = await GitService
                                .RemoveWorktreeIfCleanAsync(projectDir!, path)
                                .ConfigureAwait(true);
                        }
                    }

                    return new ExternalWorktreeCreationResult(
                        removed
                            ? Loc.Get(nameof(Loc.Git_WorktreePersistFailed), saveException.Message)
                            : Loc.Get(nameof(Loc.Git_WorktreePersistFailedKept), path, saveException.Message),
                        removed ? null : path,
                        removed ? null : projectDir,
                        CreatedByThisCall: !removed && creation.CreatedByThisCall);
                }
            }

            QueueRefreshCodingProjectState();
            return new ExternalWorktreeCreationResult(
                null,
                path,
                projectDir,
                creation.CreatedByThisCall);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Chat] Worktree creation failed for {targetChat.Id}: {ex}");
            if (CurrentChat?.Id == targetChat.Id)
            {
                WorktreePath = null;
                IsWorktreeMode = false;
            }

            return new ExternalWorktreeCreationResult(
                Loc.Get(nameof(Loc.Git_WorktreeCreateFailed), ex.Message),
                null,
                null,
                CreatedByThisCall: false);
        }
    }

    /// <summary>Selects an existing worktree. Sets worktree mode with the given path
    /// so no new worktree is created on first message.</summary>
    [RelayCommand]
    private async Task SelectExistingWorktree(string path)
    {
        if (CurrentChat is not null) return;
        if (!Directory.Exists(path)) return;
        if (_dataStore.IsWorktreeCleanupReserved(path)) return;

        IsWorktreeMode = true;
        WorktreePath = path;

        // Update branch display to reflect the selected worktree
        var branch = await GitService.GetCurrentBranchAsync(path).ConfigureAwait(false);
        Dispatcher.UIThread.Post(() =>
        {
            GitBranch = branch;
            RefreshCapabilities();
        });
    }

    [RelayCommand]
    private void ShowGitChanges() => RequestGitChanges(openFilePath: null);

    /// <summary>
    /// Opens the git changes page, optionally drilled straight into one file's diff. It lists the changes the
    /// Workspace and the git pill show, which stay while git refreshes.
    /// </summary>
    private void RequestGitChanges(string? openFilePath)
    {
        if (WorkspaceGit is not { } git)
            return;

        GitChangesShowRequested?.Invoke(new GitChangesViewModel(
            git.AllFiles.Select(static f => f.Change),
            ResolveGitRootPath(),
            GitBranch,
            IsWorktreeMode)
        {
            InitialFilePath = openFilePath,
        });
    }

    [RelayCommand]
    private async Task RefreshGitStatus()
    {
        await RefreshCodingProjectState();
    }

    // ── Branch flyout actions ──────────────────────────────

    /// <summary>Raised when text needs to be copied to clipboard. View handles actual clipboard access.</summary>
    public event Action<string>? CopyToClipboardRequested;

    [RelayCommand]
    private void OpenInTerminal()
    {
        var dir = GetEffectiveWorkingDirectory().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (OperatingSystem.IsWindows())
        {
            // Windows Terminal, falling back to cmd if it isn't installed.
            if (TryStartTerminal("wt", $"-d \"{dir}\"", null)) return;
            TryStartTerminal("cmd.exe", null, dir);
        }
        else if (OperatingSystem.IsMacOS())
        {
            TryStartTerminal("open", $"-a Terminal \"{dir}\"", null);
        }
        else
        {
            // Linux: try the common terminal emulators in order until one launches.
            foreach (var (file, args) in new (string, string?)[]
                     {
                         ("x-terminal-emulator", $"--working-directory=\"{dir}\""),
                         ("gnome-terminal", $"--working-directory=\"{dir}\""),
                         ("konsole", $"--workdir \"{dir}\""),
                         ("xfce4-terminal", $"--working-directory=\"{dir}\""),
                         ("xterm", null),
                     })
            {
                if (TryStartTerminal(file, args, args is null ? dir : null)) return;
            }
        }
    }

    /// <summary>Launches a terminal process. UseShellExecute is true only on Windows (to resolve the
    /// `wt` execution alias); on Linux/macOS the terminal binary is exec'd directly from PATH.</summary>
    private static bool TryStartTerminal(string fileName, string? arguments, string? workingDirectory)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = OperatingSystem.IsWindows(),
            };
            if (arguments is not null) psi.Arguments = arguments;
            if (workingDirectory is not null) psi.WorkingDirectory = workingDirectory;
            return Process.Start(psi) is not null;
        }
        catch
        {
            return false;
        }
    }

    [RelayCommand]
    private void OpenInExplorer()
    {
        var dir = GetEffectiveWorkingDirectory();
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch { /* ignore */ }
    }

    [RelayCommand]
    private void OpenInIDE()
    {
        var dir = GetEffectiveWorkingDirectory();
        if (OperatingSystem.IsWindows())
        {
            OpenInIdeCore(dir);
            return;
        }

        // Login-shell PATH discovery is bounded but can take several seconds. Keep it off the UI
        // thread when launching an IDE immediately after startup.
        _ = Task.Run(() => OpenInIdeCore(dir));
    }

    private static void OpenInIdeCore(string dir)
    {
        try
        {
            // On Windows, UseShellExecute resolves the "code" launcher via App Paths. On macOS/Linux
            // UseShellExecute would try to *open a file* named "code"; instead exec the CLI directly
            // from the (PATH-augmented) environment so it resolves like it does in the user's terminal.
            var psi = new ProcessStartInfo
            {
                FileName = "code",
                Arguments = $"\"{dir}\"",
            };
            if (OperatingSystem.IsWindows())
            {
                psi.UseShellExecute = true;
            }
            else
            {
                psi.UseShellExecute = false;
                Lumi.Services.UnixShellPath.ApplyTo(psi);
            }
            Process.Start(psi);
        }
        catch { /* ignore */ }
    }

    [RelayCommand]
    private void CopyBranchName()
    {
        if (GitBranch is { Length: > 0 } branch)
            CopyToClipboardRequested?.Invoke(branch);
    }

    [RelayCommand]
    private void CopyDirectoryPath()
    {
        var dir = GetEffectiveWorkingDirectory();
        CopyToClipboardRequested?.Invoke(dir);
    }
}
