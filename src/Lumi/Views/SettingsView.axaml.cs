using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views.Settings;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class SettingsView : UserControl, IDisposable
{
    private static readonly string?[] PageNames =
        ["PageProfile", "PageGeneral", "PageMobile", "PageAppearance", "PageChat",
         "PageAI", "PagePrivacy", "PageAbout", null, "PagePermissions", "PageAiFeatures"];
    private static readonly int[] PageOrder = [0, 1, 2, 3, 4, 9, 5, 10, 6, 7];
    private readonly Control?[] _pages = new Control?[PageNames.Length];
    private StackPanel? _pagesHost;
    private StackPanel? _allPagesStack;
    private SettingsViewModel? _viewModel;
    private bool _isDisposed;
    private Control? _searchResultsHeader;
    private TextBlock? _searchCountText;
    private TextBlock? _searchQueryText;
    private StackPanel? _noResultsPanel;
    private TextBlock? _noResultsQueryText;
    private ScrollViewer? _mainScrollViewer;
    private Button? _clearSearchButton;
    private Button? _noResultsClearButton;
    private Button? _hotkeyRecorderButton;
    private Slider? _uiScaleSlider;
    private StrataSetting? _debugTransparencySetting;
    private TextBlock? _debugTransparencyValue;
    private StrataSetting? _debugFpsOverlaySetting;
    private ToggleSwitch? _debugFpsOverlayToggle;
#if DEBUG
    private TopLevel? _topLevel;
#endif
    private bool _isRecordingHotkey;
    private bool _hotkeyRecordingCooldown;
    private Interactive? _hotkeyEventSource;

    // Cookie import dialog
    private StrataDialog? _cookieImportDialog;
    private StackPanel? _cookieProfilePicker;
    private StackPanel? _cookieImportProgress;
    private TextBlock? _cookieImportStatusText;
    private StackPanel? _cookieImportActions;
    private Button? _cookieImportButton;
    private Button? _cookieImportCancelButton;

    // Search opens what holds a match and remembers how each was, so clearing the search puts it back.
    private readonly Dictionary<Expander, bool> _expandedBeforeSearch = new();

    // Search hides what doesn't match above any visibility a control has of its own (platform
    // availability, phone setup progress), then lets go so those bindings rule again.
    private readonly Dictionary<Control, IDisposable> _searchHidden = new();

    // The search on screen or under way, and the cards of the pages it built that still have to be laid out.
    private PageSearch? _search;
    private readonly HashSet<Control> _notLaidOut = [];

    public bool IsRecordingHotkey => _isRecordingHotkey;

    private void OnMobileTransportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is UniformGrid choices)
            choices.Columns = e.NewSize.Width < 400 ? 2 : 4;
    }

    private void OnInvitationSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid panel)
            return;
        var stacked = e.NewSize.Width < 390;
        Grid.SetColumnSpan(panel.Children[0], stacked ? 2 : 1);
        Grid.SetColumn(panel.Children[1], stacked ? 0 : 1);
        Grid.SetColumnSpan(panel.Children[1], stacked ? 2 : 1);
        Grid.SetRow(panel.Children[1], stacked ? 1 : 0);
        panel.RowSpacing = stacked ? 12 : 0;
    }

    private async void OnByokApiKeyModeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel
            && sender is ComboBox { SelectedItem: ByokApiKeyModeOption option })
        {
            await viewModel.ChangeByokApiKeyModeCommand.ExecuteAsync(option);
        }
    }

    /// <summary>Reads the account's image models when their picker opens, so the list is current without a page visit costing a request.</summary>
    private void OnImageModelPickerOpened(object? sender, EventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel && viewModel.RefreshImageModelsCommand.CanExecute(null))
            viewModel.RefreshImageModelsCommand.Execute(null);
    }

    private async void OnBrowsePersonalSkillFoldersClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = true,
            Title = Loc.Setting_SkillFolders_SelectTitle,
        });
        if (folders.Count > 0)
            viewModel.AddPersonalSkillDirectories(folders.Select(folder => folder.Path.LocalPath));
    }

    private async void OnBrowseSandboxFoldersClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = true,
            Title = Loc.Projects_SandboxSelectFoldersTitle,
        });
        if (folders.Count > 0)
            viewModel.AddSandboxFolders(folders.Select(folder => folder.Path.LocalPath));
    }

    private void OnPersonalSkillFolderKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not SettingsViewModel viewModel
                               || !viewModel.AddPersonalSkillDirectoryCommand.CanExecute(null))
            return;

        viewModel.AddPersonalSkillDirectoryCommand.Execute(null);
        e.Handled = true;
    }

    // Page header elements for search mode styling
    private readonly (TextBlock Title, TextBlock Description)?[] _pageHeaders = new (TextBlock, TextBlock)?[PageNames.Length];

    public SettingsView()
    {
        InitializeComponent();

        // Handle StrataSetting.Reverted events bubbling up from any page
        AddHandler(StrataSetting.RevertedEvent, OnSettingReverted);
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);

        _pagesHost = this.FindControl<StackPanel>("SettingsPagesHost");
        _allPagesStack = this.FindControl<StackPanel>("AllPagesStack");

        _searchResultsHeader = this.FindControl<Control>("SearchResultsHeader");
        _searchCountText = this.FindControl<TextBlock>("SearchCountText");
        _searchQueryText = this.FindControl<TextBlock>("SearchQueryText");
        _noResultsPanel = this.FindControl<StackPanel>("NoResultsPanel");
        _noResultsQueryText = this.FindControl<TextBlock>("NoResultsQueryText");
        _mainScrollViewer = this.FindControl<ScrollViewer>("MainScrollViewer");
        _clearSearchButton = this.FindControl<Button>("ClearSearchButton");
        _noResultsClearButton = this.FindControl<Button>("NoResultsClearButton");

        if (_clearSearchButton is not null)
            _clearSearchButton.Click += (_, _) => ClearSearch();
        if (_noResultsClearButton is not null)
            _noResultsClearButton.Click += (_, _) => ClearSearch();

        // Cookie import dialog
        _cookieImportDialog = this.FindControl<StrataDialog>("CookieImportDialog");
        _cookieProfilePicker = this.FindControl<StackPanel>("CookieProfilePicker");
        _cookieImportProgress = this.FindControl<StackPanel>("CookieImportProgress");
        _cookieImportStatusText = this.FindControl<TextBlock>("CookieImportStatusText");
        _cookieImportActions = this.FindControl<StackPanel>("CookieImportActions");
        _cookieImportButton = this.FindControl<Button>("CookieImportButton");
        _cookieImportCancelButton = this.FindControl<Button>("CookieImportCancelButton");

#if !WINDOWS
        if (OperatingSystem.IsLinux() && this.FindControl<TextBlock>("CookieCopiedHint") is { } hint)
            hint.Text = Loc.Browser_LinuxTabSessionHint;
#endif

        if (_cookieImportButton is not null)
            _cookieImportButton.Click += OnCookieImportClick;
        if (_cookieImportCancelButton is not null)
            _cookieImportCancelButton.Click += OnCookieImportCancelClick;
    }

    internal T? FindSettingsControl<T>(string name) where T : Control
        => this.FindControl<T>(name)
           ?? _pages.OfType<Control>().Select(page => page.FindControl<T>(name)).FirstOrDefault(control => control is not null);

    private void EnsurePage(int index)
    {
        if (index == SettingsViewModel.MemoriesPageIndex)
            return;
        if (index < 0 || index >= PageNames.Length || PageNames[index] is not { } name)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (_pages[index] is not null)
            return;
        if (_pagesHost is null || _allPagesStack is null || _viewModel is null)
            throw new InvalidOperationException("Settings page host is not initialized.");
        if (!_allPagesStack.TryFindResource(name, out var resource) || resource is not IControlTemplate template)
            throw new InvalidOperationException($"Settings template '{name}' was not found.");

        var built = template.Build(this)
            ?? throw new InvalidOperationException($"Settings template '{name}' did not build content.");
        var page = built.Result as StackPanel
            ?? throw new InvalidOperationException($"Settings template '{name}' must build a StackPanel.");
        NameScope.SetNameScope(page, built.NameScope);
        page.DataContext = _viewModel;
        page.IsVisible = true;
        _pages[index] = page;
        var position = PageOrder.TakeWhile(other => other != index).Count(other => _pages[other] is not null);
        _pagesHost.Children.Insert(position, page);

        if (page.Children.FirstOrDefault() is Grid header)
        {
            var texts = header.GetLogicalDescendants().OfType<TextBlock>().ToList();
            var title = texts.FirstOrDefault(text => text.Classes.Contains("mg-page-title"));
            var description = texts.FirstOrDefault(text => text.Classes.Contains("mg-page-lede"));
            if (title is not null && description is not null)
                _pageHeaders[index] = (title, description);
        }

        if (index == 1)
        {
            _hotkeyRecorderButton = page.FindControl<Button>("HotkeyRecorderButton");
            if (_hotkeyRecorderButton is not null)
            {
                _hotkeyRecorderButton.Focusable = false;
                _hotkeyRecorderButton.Click += OnHotkeyRecorderButtonClick;
                UpdateHotkeyButtonText();
            }
        }
        else if (index == 3)
        {
            _uiScaleSlider = page.FindControl<Slider>("UiScaleSlider");
            if (_uiScaleSlider is not null)
            {
                _uiScaleSlider.AddHandler(InputElement.PointerReleasedEvent, OnUiScaleSliderPointerReleased,
                    RoutingStrategies.Bubble, handledEventsToo: true);
                _uiScaleSlider.AddHandler(InputElement.KeyUpEvent, OnUiScaleSliderKeyUp,
                    RoutingStrategies.Bubble, handledEventsToo: true);
                _uiScaleSlider.LostFocus += OnUiScaleSliderLostFocus;
            }
        }
        else if (index == SettingsViewModel.AboutPageIndex)
        {
            _debugTransparencySetting = page.FindControl<StrataSetting>("DebugTransparencySetting");
            _debugTransparencyValue = page.FindControl<TextBlock>("DebugTransparencyValue");
            _debugFpsOverlaySetting = page.FindControl<StrataSetting>("DebugFpsOverlaySetting");
            _debugFpsOverlayToggle = page.FindControl<ToggleSwitch>("DebugFpsOverlayToggle");
            InitializeDebugTransparencyInfo();
            InitializeDebugFpsOverlay();
        }
    }

    private void ReleasePage(int index)
    {
        if (_pages[index] is not { } page)
            return;
        if (index == 1 && _hotkeyRecorderButton is not null)
        {
            if (_isRecordingHotkey)
                StopHotkeyRecording();
            _hotkeyRecorderButton.Click -= OnHotkeyRecorderButtonClick;
            _hotkeyRecorderButton = null;
        }
        if (index == 3 && _uiScaleSlider is not null)
        {
            CommitUiScaleSliderPreview();
            _uiScaleSlider.RemoveHandler(InputElement.PointerReleasedEvent, OnUiScaleSliderPointerReleased);
            _uiScaleSlider.RemoveHandler(InputElement.KeyUpEvent, OnUiScaleSliderKeyUp);
            _uiScaleSlider.LostFocus -= OnUiScaleSliderLostFocus;
            _uiScaleSlider = null;
        }
        if (index == SettingsViewModel.AboutPageIndex)
        {
            if (_debugFpsOverlayToggle is not null)
                _debugFpsOverlayToggle.IsCheckedChanged -= OnDebugFpsOverlayToggled;
            _debugFpsOverlayToggle = null;
            _debugFpsOverlaySetting = null;
            _debugTransparencySetting = null;
            _debugTransparencyValue = null;
        }

        // Unbind before detaching: bound value changes can start theme animations that
        // would otherwise miss the detach event and keep the discarded tree alive.
        page.DataContext = null;
        page.IsVisible = false;
        _pagesHost?.Children.Remove(page);
        _pages[index] = null;
        _pageHeaders[index] = null;
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _search = null;
        ReleaseSearchVisibility();
        CloseOpenedBySearch();
        for (var index = 0; index < _pages.Length; index++)
            ReleasePage(index);
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.CookieImportDialogRequested -= OnCookieImportDialogRequested;
            _viewModel = null;
        }
        DataContext = null;
        Content = null;
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

#if DEBUG
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
            _topLevel.PropertyChanged += OnTopLevelPropertyChanged;
        UpdateDebugTransparencyInfo();
#endif
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        // Settings is built the first time it opens, which can be for a search typed on Memories. Its
        // rows know their bound choices and visibility only once they are in the window.
        if (!_isDisposed && DataContext is SettingsViewModel { IsSearching: true } vm)
            ApplySearch(vm.SearchQuery);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
#if DEBUG
        if (_topLevel is not null)
            _topLevel.PropertyChanged -= OnTopLevelPropertyChanged;
        _topLevel = null;
#endif

        base.OnDetachedFromVisualTree(e);
    }

    private void InitializeDebugTransparencyInfo()
    {
#if DEBUG
        if (_debugTransparencySetting is not null)
            _debugTransparencySetting.IsVisible = true;
        UpdateDebugTransparencyInfo();
#else
        if (_debugTransparencySetting is not null)
            _debugTransparencySetting.IsVisible = false;
#endif
    }

    private void InitializeDebugFpsOverlay()
    {
#if DEBUG
        if (_debugFpsOverlaySetting is not null)
            _debugFpsOverlaySetting.IsVisible = true;
        if (_debugFpsOverlayToggle is not null)
            _debugFpsOverlayToggle.IsCheckedChanged += OnDebugFpsOverlayToggled;
#else
        if (_debugFpsOverlaySetting is not null)
            _debugFpsOverlaySetting.IsVisible = false;
#endif
    }

    private void OnDebugFpsOverlayToggled(object? sender, RoutedEventArgs e)
    {
#if DEBUG
        var topLevel = _topLevel ?? TopLevel.GetTopLevel(this);
        if (topLevel is not Window window) return;
        var enabled = _debugFpsOverlayToggle?.IsChecked == true;
        window.RendererDiagnostics.DebugOverlays = enabled
            ? Avalonia.Rendering.RendererDebugOverlays.Fps
            : Avalonia.Rendering.RendererDebugOverlays.None;
#endif
    }

#if DEBUG
    private void OnTopLevelPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TopLevel.ActualTransparencyLevelProperty)
            UpdateDebugTransparencyInfo();
    }
#endif

    private void UpdateDebugTransparencyInfo()
    {
#if DEBUG
        if (_debugTransparencyValue is null) return;

        var topLevel = _topLevel ?? TopLevel.GetTopLevel(this);
        if (topLevel is not Window window)
        {
            _debugTransparencyValue.Text = Loc.Settings_DebugUnavailable;
            return;
        }

        var hints = window.TransparencyLevelHint;
        var hintText = hints is { Count: > 0 }
            ? string.Join(", ", hints.Select(static x => x.ToString()))
            : Loc.Settings_DebugNoTransparencyHints;

        _debugTransparencyValue.Text = Loc.Get("Settings_DebugTransparencyDetails", window.ActualTransparencyLevel, hintText);
#endif
    }

    private void OnSettingReverted(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not StrataSetting setting) return;
        if (DataContext is not SettingsViewModel vm) return;

        // AI features share one row template, so each row reverts its own feature rather than a named setting.
        if (setting.DataContext is AiFeatureViewModel feature)
        {
            feature.RevertCommand.Execute(null);
            return;
        }

        if (_revertActions.TryGetValue(setting.Name ?? "", out var action)
            || _revertActions.TryGetValue(setting.Header ?? "", out action))
            action(vm);
    }

    private static readonly Dictionary<string, Action<SettingsViewModel>> _revertActions = new()
    {
        [Loc.Setting_LaunchAtStartup] = vm => vm.RevertLaunchAtStartupCommand.Execute(null),
        [Loc.Setting_StartMinimized] = vm => vm.RevertStartMinimizedCommand.Execute(null),
        [Loc.Setting_MinimizeToTray] = vm => vm.RevertMinimizeToTrayCommand.Execute(null),
        [Loc.Setting_GlobalHotkey] = vm => vm.RevertGlobalHotkeyCommand.Execute(null),
        [Loc.Setting_EnableNotifications] = vm => vm.RevertNotificationsEnabledCommand.Execute(null),
        [Loc.Setting_OfferCopiedCapabilities] = vm => vm.RevertOfferCopiedCapabilitiesCommand.Execute(null),
        ["IncludePrereleasesSetting"] = vm => vm.RevertIncludePrereleasesCommand.Execute(null),
        [Loc.Setting_Theme] = vm => vm.RevertThemeCommand.Execute(null),
        [Loc.Setting_AccentColor] = vm => vm.RevertAccentColorCommand.Execute(null),
        [Loc.Setting_WindowMaterial] = vm => vm.RevertWindowMaterialCommand.Execute(null),
        [Loc.Setting_Density] = vm => vm.RevertIsCompactDensityCommand.Execute(null),
        [Loc.Setting_FontSize] = vm => vm.RevertUiScaleCommand.Execute(null),
        [Loc.Setting_AmbientPresence] = vm => vm.RevertShowAmbientPresenceCommand.Execute(null),
        [Loc.Setting_PresenceBrightness] = vm => vm.RevertPresenceBrightnessCommand.Execute(null),
        [Loc.Setting_AnimatePresenceWhileWorking] = vm => vm.RevertAnimatePresenceWhileWorkingCommand.Execute(null),
        [Loc.Setting_ShowAnimations] = vm => vm.RevertShowAnimationsCommand.Execute(null),
        [Loc.Setting_SendKey] = vm => vm.RevertSendWithEnterCommand.Execute(null),
        [Loc.Setting_ShowTimestamps] = vm => vm.RevertShowTimestampsCommand.Execute(null),
        [Loc.Setting_ShowToolCalls] = vm => vm.RevertShowToolCallsCommand.Execute(null),
        [Loc.Setting_ShowReasoning] = vm => vm.RevertShowReasoningCommand.Execute(null),
        [Loc.Setting_ExpandReasoningWhileStreaming] = vm => vm.RevertExpandReasoningWhileStreamingCommand.Execute(null),
        ["IdleSessionTimeoutSetting"] = vm => vm.RevertIdleSessionTimeoutCommand.Execute(null),
        ["ProgrammaticToolCallingSetting"] = vm => vm.RevertEnableProgrammaticToolCallingCommand.Execute(null),
        [Loc.Setting_PersonalSkillFolders] = vm => vm.RevertPersonalSkillDirectoriesCommand.Execute(null),
        [Loc.Get("Permissions_DefaultMode")] = vm => vm.RevertDefaultApprovalModeCommand.Execute(null),
        [Loc.Get("Permissions_OnItsOwn")] = vm => vm.RevertAwayApprovalBehaviorCommand.Execute(null),
        ["SandboxDefaultSetting"] = vm => vm.RevertSandboxEnabledCommand.Execute(null),
        ["SandboxInternetSetting"] = vm => vm.RevertSandboxAllowInternetCommand.Execute(null),
        [Loc.Setting_GlobalCustomInstructions] = vm => vm.RevertGlobalCustomInstructionsCommand.Execute(null),
        [Loc.Setting_PreferredModel] = vm => vm.RevertDefaultModelSelectionCommand.Execute(null),
        ["ResponseDetailSetting"] = vm => vm.RevertResponseDetailCommand.Execute(null),
        [Loc.Setting_BackgroundModel] = vm => vm.RevertBackgroundModelCommand.Execute(null),
        [Loc.Setting_UseMcpProxy] = vm => vm.RevertUseMcpProxyCommand.Execute(null),
        ["ImageGenerationSetting"] = vm => vm.RevertEnableImageGenerationCommand.Execute(null),
        [Loc.Setting_UseLazyMcpInitialization] = vm => vm.RevertUseLazyMcpInitializationCommand.Execute(null),
        [Loc.Setting_McpToolTimeout] = vm => vm.RevertMcpToolTimeoutCommand.Execute(null),
        [Loc.Setting_AutoMaintainMemories] = vm => vm.RevertEnableMemoryAutoMaintenanceCommand.Execute(null),
        [Loc.Setting_AutoSaveChats] = vm => vm.RevertAutoSaveChatsCommand.Execute(null),
        ["DeviceNameSetting"] = vm => vm.RevertDeviceNameCommand.Execute(null),
        ["PhoneNotificationsSetting"] = vm => vm.RevertPhoneNotificationsEnabledCommand.Execute(null),
        ["PhoneNotificationAwaySetting"] = vm => vm.RevertPhoneNotificationAwayCommand.Execute(null),
        ["MyLumiModelSetting"] = vm => vm.RevertMyLumiModelCommand.Execute(null),
    };

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.CookieImportDialogRequested -= OnCookieImportDialogRequested;
        }
        _search = null;
        ReleaseSearchVisibility();
        CloseOpenedBySearch();
        for (var index = 0; index < _pages.Length; index++)
            ReleasePage(index);
        _viewModel = _isDisposed ? null : DataContext as SettingsViewModel;
        if (_viewModel is not { } vm)
            return;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.CookieImportDialogRequested += OnCookieImportDialogRequested;
        if (vm.IsSearching)
        {
            if (VisualRoot is not null)
                ApplySearch(vm.SearchQuery);
        }
        else
            ShowPage(vm.SelectedPageIndex);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_isDisposed || _viewModel is not { } vm)
            return;
        if (args.PropertyName == nameof(SettingsViewModel.SelectedPageIndex))
            ShowPage(vm.SelectedPageIndex);
        else if (args.PropertyName == nameof(SettingsViewModel.SearchQuery) && VisualRoot is not null)
            ApplySearch(vm.SearchQuery);
        else if (args.PropertyName == nameof(SettingsViewModel.GlobalHotkey))
            UpdateHotkeyButtonText();
        else if (args.PropertyName == nameof(SettingsViewModel.ShowPhoneInvitation))
            RevealMobileSetup();
        else if (args.PropertyName is nameof(SettingsViewModel.HubEnabled) or nameof(SettingsViewModel.DeviceNetwork))
            RefreshDeviceList();
        else if (args.PropertyName == nameof(SettingsViewModel.PendingRevealSetting))
            RevealPendingSetting();
        else if (args.PropertyName == nameof(SettingsViewModel.IsAddingApprovalRule) && vm.IsAddingApprovalRule)
            RevealApprovalRuleBuilder();
        else if (args.PropertyName is nameof(SettingsViewModel.IsCookieImportInProgress)
                 or nameof(SettingsViewModel.CookieImportStatus) or nameof(SettingsViewModel.CookieImportSucceeded))
        {
            UpdateCookieImportUi();
            if (args.PropertyName == nameof(SettingsViewModel.CookieImportSucceeded) && vm.CookieImportSucceeded)
                CloseCookieDialog();
        }
    }

    private void OnCookieImportDialogRequested()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed)
                OpenCookieDialog();
        });
    }

    private void OnUiScaleSliderPointerReleased(object? sender, PointerReleasedEventArgs e)
        => CommitUiScaleSliderPreview();

    private void OnUiScaleSliderKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down
            or Key.PageUp or Key.PageDown or Key.Home or Key.End)
        {
            CommitUiScaleSliderPreview();
        }
    }

    private void OnUiScaleSliderLostFocus(object? sender, RoutedEventArgs e)
        => CommitUiScaleSliderPreview();

    private void CommitUiScaleSliderPreview()
    {
        if (_uiScaleSlider is null || _viewModel is not { } vm)
            return;

        vm.UiScaleLevelIndex = vm.UiScalePreviewLevelIndex;
    }

    public void ShowPage(int index)
    {
        if (_isDisposed)
            return;
        // Don't switch pages while search is active
        if (DataContext is SettingsViewModel vm && !string.IsNullOrWhiteSpace(vm.SearchQuery))
            return;

        for (int i = 0; i < _pages.Length; i++)
        {
            if (i != index)
                ReleasePage(i);
        }
        EnsurePage(index);
        if (_pages[index] is { } page)
            page.IsVisible = true;

        _mainScrollViewer?.ScrollToHome();
        if (index == SettingsViewModel.MobilePageIndex)
        {
            RefreshDeviceList();
            RevealMobileSetup();
        }
        RevealPendingSetting();
    }

    private void RefreshDeviceList()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed && IsEffectivelyVisible && _viewModel is
                { IsSearching: false, SelectedPageIndex: SettingsViewModel.MobilePageIndex, HubEnabled: true,
                    Devices: { IsOpen: false } devices } vm && (!devices.IsSearching || devices.Network != vm.DeviceNetwork))
                devices.RefreshCommand.Execute(null);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Scrolls to the setting another part of Lumi sent the user to (<see cref="SettingsViewModel.ShowSetting"/>), with
    /// its header at the top, once its page has been laid out.
    /// </summary>
    private void RevealPendingSetting()
    {
        if (DataContext is not SettingsViewModel { PendingRevealSetting: not null })
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed || !IsEffectivelyVisible
                || DataContext is not SettingsViewModel { PendingRevealSetting: { } name } vm
                || vm.IsSearching)
                return;

            vm.PendingRevealSetting = null;
            if (FindSettingsControl<Control>(name) is not { } target)
                return;

            if (_mainScrollViewer?.Content is Visual content && target.TranslatePoint(default, content) is { } top)
                _mainScrollViewer.Offset = new Vector(_mainScrollViewer.Offset.X, Math.Max(0, top.Y - 28));
            else
                target.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void RevealMobileSetup()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed || !IsEffectivelyVisible
                || _viewModel is not { SelectedPageIndex: SettingsViewModel.MobilePageIndex, ShowPhoneInvitation: true, IsSearching: false }
                || FindSettingsControl<Border>("MobileSetupPanel") is not { } panel)
                return;

            if (panel.Bounds.Height > _mainScrollViewer?.Viewport.Height)
                FindSettingsControl<Control>("MobileSetupQrCode")?.BringIntoView();
            else
                panel.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>A rule started elsewhere, such as from a project, opens the builder wherever the page was scrolled.</summary>
    private void RevealApprovalRuleBuilder()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed && IsEffectivelyVisible && DataContext is SettingsViewModel { IsAddingApprovalRule: true })
                FindSettingsControl<Border>("ApprovalRuleBuilder")?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void ApplySearch(string? query)
    {
        if (_isDisposed)
            return;
        if (string.IsNullOrWhiteSpace(query))
        {
            // Restore normal paged mode
            _search = null;
            RestoreAllVisibility();
            _searchResultsHeader!.IsVisible = false;
            _noResultsPanel!.IsVisible = false;
            _mainScrollViewer!.IsVisible = true;

            if (DataContext is SettingsViewModel vm)
            {
                vm.SearchResultSummary = "";
                ShowPage(vm.SelectedPageIndex);
            }
            return;
        }

        // A page opened just before the search, as going back to a search does, isn't laid out yet.
        if (_search is null)
            UpdateLayout();
        _search = new PageSearch(query.Trim());
        SearchLaidOutCards(_search);
    }

    /// <summary>
    /// Results are the pages' own rows, so the first search needs every page. Building them takes a while, so each card
    /// waits for a turn of its own behind input and drawing: a typed letter shows at once and waits for one card at most.
    /// What was on screen stays until there is a result, and later results only ever join the end of the list.
    /// </summary>
    private void SearchLaidOutCards(PageSearch search)
    {
        while (search.NextPage < PageOrder.Length && _pages[PageOrder[search.NextPage]] is StackPanel page)
        {
            while (search.NextCard < page.Children.Count && !_notLaidOut.Contains(page.Children[search.NextCard]))
                FindOnCard(search, page, page.Children[search.NextCard++]);
            if (search.NextCard < page.Children.Count)
                break;

            search.NextPage++;
            search.NextCard = 0;
        }

        var isComplete = search.NextPage == PageOrder.Length;
        if (search.MatchCount > 0 || isComplete)
            ShowMatches(search);
        if (!isComplete)
            WaitForNextCard(search);
    }

    private void WaitForNextCard(PageSearch search)
        => Dispatcher.UIThread.Post(() => LayOutNextCard(search), DispatcherPriority.Background);

    // A page that hasn't been shown isn't laid out, so its rows aren't in the window and their bindings
    // (text, choices, visibility) haven't run.
    private void LayOutNextCard(PageSearch search)
    {
        if (_isDisposed || _search != search || VisualRoot is null)
            return;
        if (!IsEffectivelyVisible)
        {
            // Nothing is laid out while the window is hidden, so the search goes on with the first layout after that.
            LayoutUpdated += OnLayoutUpdated;
            return;

            void OnLayoutUpdated(object? sender, EventArgs e)
            {
                LayoutUpdated -= OnLayoutUpdated;
                WaitForNextCard(search);
            }
        }

        var index = PageOrder[search.NextPage];
        var wasVisible = _pages[index] is { IsVisible: true };
        if (_pages[index] is null)
        {
            EnsurePage(index);
            foreach (var waiting in ((StackPanel)_pages[index]!).Children.Where(child => !IsPageHeader(child)))
            {
                _notLaidOut.Add(waiting);
                HideForSearch(waiting);
            }
        }

        var page = (StackPanel)_pages[index]!;
        var card = page.Children[search.NextCard];
        _notLaidOut.Remove(card);
        ShowAfterSearch(card);
        page.IsVisible = true;
        UpdateLayout();
        SearchLaidOutCards(search);

        if (search.IsShown)
            return;
        page.IsVisible = wasVisible;
        if (search.Hidden.Contains(card))
            HideForSearch(card);
    }

    /// <summary>What a search has found so far. Nothing on screen changes until it is shown.</summary>
    private sealed class PageSearch(string terms)
    {
        public string Terms { get; } = terms;
        public int NextPage { get; set; }
        public int NextCard { get; set; }
        public int MatchCount { get; set; }
        public bool IsShown { get; set; }
        public HashSet<StackPanel> PagesWithMatches { get; } = [];
        public List<(StrataSetting Row, bool IsMatch)> Rows { get; } = [];
        public HashSet<Control> Hidden { get; } = [];
        public HashSet<Expander> Opened { get; } = [];
        public HashSet<Expander> Revealed { get; } = [];
    }

    private static bool IsPageHeader(Control child) => child is Grid && child.Classes.Contains("st-header");

    private void FindOnCard(PageSearch search, StackPanel page, Control card)
    {
        if (IsPageHeader(card))
            return;

        var terms = search.Terms;
        if (card is not StrataSettingGroup group)
        {
            // Previews, heroes and stats belong to browsing a page; the few that answer a search say so.
            if (IsShownOutsideSearch(card) && SettingsSearch.Matches(terms, SettingsChrome.GetSearchText(card)))
            {
                search.MatchCount++;
                search.PagesWithMatches.Add(page);
            }
            else
            {
                search.Hidden.Add(card);
            }
            return;
        }

        // Cards this computer can't use stay out of results.
        if (!IsShownOutsideSearch(group))
            return;

        // If the card itself matches, show all its settings
        bool groupHeaderMatches = SettingsSearch.Matches(terms, group.Header, group.Description);
        bool groupHasResults = false;
        var settings = SettingsIn(group).ToList();
        // A card without rows of its own, or the AI accounts' providers, is one result; a provider
        // match doesn't make the card's rows matches.
        if ((groupHeaderMatches && settings.Count == 0)
            || (group.Items.OfType<Controls.EasyConnectView>().Any() && MatchesAiAccount(terms)))
        {
            groupHasResults = true;
            search.MatchCount++;
        }

        foreach (var item in settings)
        {
            if (!IsShownOutsideSearch(item))
            {
                search.Rows.Add((item, false));
                continue;
            }

            bool matches = groupHeaderMatches || MatchesSetting(item, terms);
            search.Rows.Add((item, matches));
            if (!matches)
            {
                search.Hidden.Add(item);
                continue;
            }

            groupHasResults = true;
            search.MatchCount++;
            if (item.FindLogicalAncestorOfType<Expander>() is { } parent)
                search.Opened.Add(parent);
        }

        foreach (var disclosure in DisclosuresIn(group))
        {
            if (!IsShownOutsideSearch(disclosure) || !MatchesDisclosure(disclosure, terms))
                continue;

            search.Opened.Add(disclosure);
            groupHasResults = true;
            search.MatchCount++;
        }

        if (groupHasResults)
            search.PagesWithMatches.Add(page);
        else
            search.Hidden.Add(group);
    }

    private void ShowMatches(PageSearch search)
    {
        foreach (var control in _searchHidden.Keys
                     .Where(control => !search.Hidden.Contains(control) && !_notLaidOut.Contains(control)).ToList())
            ShowAfterSearch(control);
        foreach (var control in search.Hidden)
            HideForSearch(control);
        foreach (var (row, isMatch) in search.Rows)
            row.IsHighlighted = isMatch;
        // Once each: one folded again while later results arrive stays folded.
        foreach (var expander in search.Opened.Where(search.Revealed.Add))
            OpenForSearch(expander);
        // What a narrower query no longer needs open closes again.
        CloseOpenedBySearch(search.Opened);

        for (int i = 0; i < _pages.Length; i++)
        {
            if (_pages[i] is not StackPanel pageStack) continue;

            // The page that was open waits for its turn in the list.
            pageStack.IsVisible = search.PagesWithMatches.Contains(pageStack);
            pageStack.Classes.Set("searching", true);
            // Hide page descriptions during search — titles act as section dividers
            if (_pageHeaders[i] is { } searchedHeader)
                searchedHeader.Description.IsVisible = false;
        }

        var matchCount = search.MatchCount;
        var resultWord = matchCount == 1 ? Loc.Search_Result : Loc.Search_Results;

        if (matchCount > 0)
        {
            _searchResultsHeader!.IsVisible = true;
            _searchCountText!.Text = matchCount.ToString(Loc.Culture);
            _searchQueryText!.Text = string.Format(Loc.Search_ResultsFor, resultWord, search.Terms);
            _noResultsPanel!.IsVisible = false;
            _mainScrollViewer!.IsVisible = true;
            if (!search.IsShown)
                _mainScrollViewer.ScrollToHome();
        }
        else
        {
            _searchResultsHeader!.IsVisible = false;
            _noResultsPanel!.IsVisible = true;
            _noResultsQueryText!.Text = string.Format(Loc.Search_NoResultsFor, search.Terms);
            _mainScrollViewer!.IsVisible = false;
        }
        search.IsShown = true;

        if (DataContext is SettingsViewModel vm)
            vm.SearchResultSummary = matchCount switch
            {
                0 => Loc.Search_NoResults,
                1 => Loc.Search_ResultCountSingular,
                _ => Loc.Get("Search_ResultCount", matchCount),
            };
    }

    private void RestoreAllVisibility()
    {
        ReleaseSearchVisibility();

        for (int i = 0; i < _pages.Length; i++)
        {
            if (_pages[i] is not StackPanel pageStack) continue;

            pageStack.Classes.Set("searching", false);
            foreach (var group in pageStack.Children.OfType<StrataSettingGroup>())
            {
                foreach (var item in SettingsIn(group))
                    item.IsHighlighted = false;
            }

            // Restore page header descriptions
            if (i < _pageHeaders.Length && _pageHeaders[i] is { } restoredHeader)
                restoredHeader.Description.IsVisible = true;
        }
        CloseOpenedBySearch();
    }

    private void OpenForSearch(Expander expander)
    {
        _expandedBeforeSearch.TryAdd(expander, expander.IsExpanded);
        expander.IsExpanded = true;
    }

    private void CloseOpenedBySearch(HashSet<Expander>? keepOpen = null)
    {
        foreach (var (expander, wasExpanded) in _expandedBeforeSearch.ToList())
        {
            if (keepOpen?.Contains(expander) == true)
                continue;

            expander.IsExpanded = wasExpanded;
            _expandedBeforeSearch.Remove(expander);
        }
    }

    // A card's rows can sit inside a panel of its own (the AI accounts' privacy row), not only directly in it.
    private static IEnumerable<StrataSetting> SettingsIn(StrataSettingGroup group)
    {
        foreach (var item in group.Items.OfType<Control>())
        {
            if (item is StrataSetting setting)
            {
                yield return setting;
                continue;
            }

            foreach (var nested in item.GetLogicalDescendants().OfType<StrataSetting>())
                yield return nested;
        }
    }

    // The parts of a card that open to show a match: expanders outside its rows that say what finds them.
    private static IEnumerable<Expander> DisclosuresIn(StrataSettingGroup group)
        => group.Items.OfType<Control>()
            .Where(static item => item is not StrataSetting)
            .SelectMany(static item => item.GetSelfAndLogicalDescendants().OfType<Expander>())
            .Where(static expander => SettingsChrome.GetSearchText(expander) is not null
                                      && expander.FindLogicalAncestorOfType<StrataSetting>() is null);

    private static bool MatchesDisclosure(Expander disclosure, string query)
    {
        var names = new List<string?> { SettingsChrome.GetSearchText(disclosure) };
        var descriptions = new List<string?>();
        CollectOptionText(disclosure.Header, names, descriptions);
        return SettingsSearch.Matches(query, names, descriptions);
    }

    private void HideForSearch(Control control)
    {
        if (!_searchHidden.ContainsKey(control))
            _searchHidden[control] = control.Bind(Visual.IsVisibleProperty, new ConstantObservable<bool>(false), BindingPriority.Animation);
    }

    private void ShowAfterSearch(Control control)
    {
        if (_searchHidden.Remove(control, out var hidden))
            hidden.Dispose();
    }

    // Whether a control shows when no search hides it.
    private static bool IsShownOutsideSearch(Control control)
        => control.GetBaseValue(IsVisibleProperty).GetValueOrDefault(true);

    private void ReleaseSearchVisibility()
    {
        foreach (var binding in _searchHidden.Values)
            binding.Dispose();
        _searchHidden.Clear();
        _notLaidOut.Clear();
    }

    private sealed class ConstantObservable<T>(T value) : IObservable<T>
    {
        public IDisposable Subscribe(IObserver<T> observer)
        {
            observer.OnNext(value);
            return NoopDisposable.Instance;
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None
            && DataContext is SettingsViewModel { IsConfirmingDanger: true } vm)
        {
            vm.CancelDangerActionCommand.Execute(null);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    private void ClearSearch()
    {
        if (DataContext is SettingsViewModel vm)
            vm.SearchQuery = "";
    }

    private static bool MatchesSetting(StrataSetting setting, string query)
    {
        var names = new List<string?> { setting.Header, SettingsChrome.GetSearchText(setting) };
        var descriptions = new List<string?> { setting.Description };
        CollectOptionText(setting.SettingContent, names, descriptions);
        return SettingsSearch.Matches(query, names, descriptions);
    }

    // A row is also found by what it offers: "ocean" finds the accent colour, "compact" the density.
    private static void CollectOptionText(object? content, List<string?> names, List<string?> descriptions)
    {
        switch (content)
        {
            case string text:
                names.Add(text);
                break;
            case TextBlock block:
                names.Add(block.Text);
                break;
            case SettingsChoice choice:
                names.Add(choice.Label);
                descriptions.Add(choice.Description);
                break;
            case AccentOption accent:
                names.Add(accent.Name);
                break;
            case KeyboardShortcutItem shortcut:
                descriptions.Add(shortcut.Description);
                break;
            case ItemsControl items:
                foreach (var item in items.Items)
                    CollectOptionText(item, names, descriptions);
                break;
            case ContentControl control:
                CollectOptionText(control.Content, names, descriptions);
                break;
            case Decorator decorator:
                CollectOptionText(decorator.Child, names, descriptions);
                break;
            case Panel panel:
                foreach (var child in panel.Children)
                    CollectOptionText(child, names, descriptions);
                break;
        }
    }

    private static bool MatchesAiAccount(string query)
        => Lumi.Services.Byok.ProviderCatalog.All.Any(profile =>
            SettingsSearch.Matches(query, [profile.Name], [profile.Description, profile.Billing]));

    private void OnHotkeyRecorderButtonClick(object? sender, RoutedEventArgs e)
    {
        if (_isRecordingHotkey)
            return;

        StartHotkeyRecording();
    }

    // ── Hotkey recording ──

    private void StartHotkeyRecording()
    {
        if (_hotkeyRecorderButton is null || _hotkeyRecordingCooldown) return;
        _isRecordingHotkey = true;
        _hotkeyRecorderButton.Content = Loc.Setting_GlobalHotkeyRecording;
        _hotkeyRecorderButton.Classes.Add("accent");
        _hotkeyRecorderButton.Focusable = false;

        // Capture from top-level so recording works regardless of focused child control.
        _hotkeyEventSource = TopLevel.GetTopLevel(this) as Interactive ?? this;
        _hotkeyEventSource.AddHandler(KeyDownEvent, OnHotkeyKeyDown, RoutingStrategies.Tunnel);
        _hotkeyEventSource.AddHandler(KeyUpEvent, OnHotkeyKeyUp, RoutingStrategies.Tunnel);
        _hotkeyEventSource.AddHandler(PointerPressedEvent, OnHotkeyPointerPressed, RoutingStrategies.Tunnel);

        // Move focus off the button so Space release cannot trigger Click.
        Focusable = true;
        Focus();
    }

    private void StopHotkeyRecording()
    {
        _isRecordingHotkey = false;
        var eventSource = _hotkeyEventSource ?? this;
        eventSource.RemoveHandler(KeyDownEvent, OnHotkeyKeyDown);
        eventSource.RemoveHandler(KeyUpEvent, OnHotkeyKeyUp);
        eventSource.RemoveHandler(PointerPressedEvent, OnHotkeyPointerPressed);
        _hotkeyEventSource = null;
        _hotkeyRecorderButton?.Classes.Remove("accent");

        // Prevent the pending KeyUp (e.g. Space release) from re-triggering
        // the button Click → StartHotkeyRecording on the same frame
        _hotkeyRecordingCooldown = true;
        Dispatcher.UIThread.Post(() =>
        {
            _hotkeyRecordingCooldown = false;
        }, DispatcherPriority.Background);

        UpdateHotkeyButtonText();
    }

    private void OnHotkeyKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_isRecordingHotkey || _hotkeyRecorderButton is null) return;

        e.Handled = true;

        // Pure modifier press → show live preview ("Ctrl+…", "Ctrl+Alt+…")
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
        {
            // e.KeyModifiers may not yet include the just-pressed key, so merge it
            var mods = e.KeyModifiers | (e.Key switch
            {
                Key.LeftCtrl or Key.RightCtrl => KeyModifiers.Control,
                Key.LeftShift or Key.RightShift => KeyModifiers.Shift,
                Key.LeftAlt or Key.RightAlt => KeyModifiers.Alt,
                Key.LWin or Key.RWin => KeyModifiers.Meta,
                _ => KeyModifiers.None
            });
            _hotkeyRecorderButton.Content = BuildModifierPreview(mods);
            return;
        }

        // Escape cancels recording
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            StopHotkeyRecording();
            return;
        }

        // Delete/Backspace without modifiers clears the hotkey
        if ((e.Key == Key.Delete || e.Key == Key.Back) && e.KeyModifiers == KeyModifiers.None)
        {
            if (DataContext is SettingsViewModel vm)
                vm.GlobalHotkey = "";
            StopHotkeyRecording();
            return;
        }

        // Require at least one modifier
        if (e.KeyModifiers == KeyModifiers.None) return;

        var parts = new List<string>();
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Win");

        parts.Add(FormatKeyName(e.Key));

        var hotkey = string.Join("+", parts);

        if (GlobalHotkeyService.TryParseHotkey(hotkey, out _, out _))
        {
            if (DataContext is SettingsViewModel vm)
                vm.GlobalHotkey = hotkey;
        }

        StopHotkeyRecording();
    }

    private static string BuildModifierPreview(KeyModifiers mods)
    {
        var parts = new List<string>();
        if (mods.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (mods.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (mods.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        return parts.Count > 0 ? string.Join("+", parts) + "+\u2026" : Loc.Setting_GlobalHotkeyRecording;
    }

    private void OnHotkeyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_isRecordingHotkey)
            StopHotkeyRecording();
    }

    /// <summary>Suppress KeyUp during recording so the button doesn't fire Click on Space release.</summary>
    private void OnHotkeyKeyUp(object? sender, KeyEventArgs e)
    {
        if (_isRecordingHotkey)
            e.Handled = true;
    }

    private void UpdateHotkeyButtonText()
    {
        if (_hotkeyRecorderButton is null) return;
        if (DataContext is SettingsViewModel vm && !string.IsNullOrWhiteSpace(vm.GlobalHotkey))
            _hotkeyRecorderButton.Content = vm.GlobalHotkey;
        else
            _hotkeyRecorderButton.Content = Loc.Setting_GlobalHotkeyNotSet;
    }

    private static string FormatKeyName(Key key) => key switch
    {
        >= Key.A and <= Key.Z => key.ToString(),
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.F1 and <= Key.F12 => key.ToString(),
        Key.Space => "Space",
        Key.Return => "Enter",
        Key.Tab => "Tab",
        Key.Escape => "Escape",
        Key.Back => "Backspace",
        Key.Delete => "Delete",
        Key.Insert => "Insert",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Up => "Up",
        Key.Down => "Down",
        Key.Left => "Left",
        Key.Right => "Right",
        Key.OemTilde => "OemTilde",
        Key.OemMinus => "OemMinus",
        Key.OemPlus => "OemPlus",
        Key.OemPeriod => "OemPeriod",
        Key.OemComma => "OemComma",
        _ => key.ToString()
    };

    // ── Cookie import dialog ──

    private void OpenCookieDialog()
    {
        if (_cookieImportDialog is null || _cookieProfilePicker is null || _viewModel is not { } vm) return;

        var browsers = BrowserCookieService.GetInstalledBrowsers();
        var profilesByBrowser = browsers
            .Select(b => (Browser: b, Profiles: BrowserCookieService.GetProfiles(b)))
            .Where(x => x.Profiles.Count > 0)
            .ToList();

        if (profilesByBrowser.Count == 0) return;

        _cookieProfilePicker.Children.Clear();
        var selected = profilesByBrowser.SelectMany(item => item.Profiles)
            .FirstOrDefault(profile => profile == vm.CookieImportProfile)
            ?? profilesByBrowser.FirstOrDefault(item => item.Browser.Name.Contains("Edge", StringComparison.OrdinalIgnoreCase)).Profiles?.FirstOrDefault()
            ?? profilesByBrowser[0].Profiles[0];
        vm.CookieImportProfile = selected;

        foreach (var (browser, profiles) in profilesByBrowser)
        {
            foreach (var profile in profiles)
            {
                var rb = new RadioButton
                {
                    Content = $"{browser.Name} — {profile.Name}",
                    GroupName = "CookieProfile",
                    Padding = new Thickness(8, 8),
                    Tag = profile,
                    IsChecked = profile == selected,
                };
                rb.IsCheckedChanged += (_, _) =>
                {
                    if (rb.IsChecked == true)
                        vm.CookieImportProfile = profile;
                };

                _cookieProfilePicker.Children.Add(rb);
            }
        }

        UpdateCookieImportUi();
        _cookieImportDialog.IsDialogOpen = true;
    }

    private void UpdateCookieImportUi()
    {
        if (_viewModel is not { } vm)
            return;
        if (_cookieImportActions is not null)
            _cookieImportActions.IsVisible = !vm.IsCookieImportInProgress;
        if (_cookieImportProgress is not null)
            _cookieImportProgress.IsVisible = vm.IsCookieImportInProgress || !string.IsNullOrWhiteSpace(vm.CookieImportStatus);
        if (_cookieImportStatusText is not null)
            _cookieImportStatusText.Text = vm.CookieImportStatus;
    }

    private void OnCookieImportCancelClick(object? sender, RoutedEventArgs e) => CloseCookieDialog();

    private void CloseCookieDialog()
    {
        if (_cookieImportDialog is not null)
            _cookieImportDialog.IsDialogOpen = false;
    }

    private void OnCookieImportClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { } vm && vm.ImportBrowserCookiesCommand.CanExecute(vm.CookieImportProfile))
            vm.ImportBrowserCookiesCommand.Execute(vm.CookieImportProfile);
    }
}
