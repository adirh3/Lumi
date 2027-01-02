using System;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Lumi.Presence;
using Lumi.Services;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Views;

/// <summary>
/// The chat surface shared by the main window and detached chat windows: the chat island plus the
/// Workspace panel beside it. The panel's pages, sizing and motion live in
/// <see cref="WorkspacePanelController"/>, recreated whenever the view is pointed at another chat.
/// </summary>
public partial class ChatWorkspaceView : UserControl, IDisposable
{
    public static readonly StyledProperty<bool> ShowInternalTitleProperty =
        AvaloniaProperty.Register<ChatWorkspaceView, bool>(nameof(ShowInternalTitle), true);

    public static readonly StyledProperty<bool> UseChatIslandChromeProperty =
        AvaloniaProperty.Register<ChatWorkspaceView, bool>(nameof(UseChatIslandChrome), true);

    public static readonly StyledProperty<bool> IsPresenceEnabledProperty =
        AvaloniaProperty.Register<ChatWorkspaceView, bool>(nameof(IsPresenceEnabled), true);

    public static readonly StyledProperty<bool> IsPageContentVisibleProperty =
        AvaloniaProperty.Register<ChatWorkspaceView, bool>(nameof(IsPageContentVisible), true);

    public static readonly StyledProperty<Thickness> WorkspacePanelMarginProperty =
        AvaloniaProperty.Register<ChatWorkspaceView, Thickness>(nameof(WorkspacePanelMargin), new Thickness(0));

    private WorkspacePanelController? _workspace;
    private ChatView? _chatView;
    private Border? _chatIsland;
    private Border? _chatIslandHighlight;
    private Border? _workspacePanel;
    private Control? _workspaceHeaderBar;
    private Panel? _workspacePageContent;
    private OverlayLayer? _overlayLayer;
    private bool _isFullScreenViewerPresented;
    private DataStore? _dataStore;
    private DataStore? _attachedDataStore;
    private ChatViewModel? _attachedChatViewModel;
    // Local dismissal survives rebinds without keeping evicted chat surfaces alive.
    private readonly ConditionalWeakTable<ChatViewModel, DesktopPreviewHostState> _desktopStates = new();
    private readonly HashSet<Guid> _closedStrategyPages = [];

    // The decoupled ambient-glow layer: a single self-contained controller owns the visual and
    // observes already-public view-model state. No production view pushes to it.
    private PresenceController? _presenceController;

    public ChatWorkspaceView()
    {
        OpenStrategyCommand = new RelayCommand(() => _workspace?.ShowStrategyPage());
        InitializeComponent();
        // Native pages (the browser, file previews) draw above the overlay layer, so they make way
        // while a full-screen image, chart or diagram viewer covers the window.
        LayoutUpdated += (_, _) => SyncFullScreenViewer();
    }

    public bool ShowInternalTitle
    {
        get => GetValue(ShowInternalTitleProperty);
        set => SetValue(ShowInternalTitleProperty, value);
    }

    public bool UseChatIslandChrome
    {
        get => GetValue(UseChatIslandChromeProperty);
        set => SetValue(UseChatIslandChromeProperty, value);
    }

    public bool IsPresenceEnabled
    {
        get => GetValue(IsPresenceEnabledProperty);
        set => SetValue(IsPresenceEnabledProperty, value);
    }

    /// <summary>
    /// Temporarily hides page content, including native views, beneath a host's overlay. The view also
    /// hides it by itself while a full-screen viewer is open.
    /// </summary>
    public bool IsPageContentVisible
    {
        get => GetValue(IsPageContentVisibleProperty);
        set => SetValue(IsPageContentVisibleProperty, value);
    }

    /// <summary>Insets the Workspace panel (the detached window keeps it off the window edges).</summary>
    public Thickness WorkspacePanelMargin
    {
        get => GetValue(WorkspacePanelMarginProperty);
        set => SetValue(WorkspacePanelMarginProperty, value);
    }

    public DataStore? DataStore
    {
        get => _dataStore;
        set
        {
            if (ReferenceEquals(_dataStore, value))
                return;

            _dataStore = value;
            ReconnectWorkspace();
        }
    }

    public Action? EnsureChatVisible { get; set; }

    public Func<Guid, bool>? CanShowBrowserPanel { get; set; }

    public Func<Guid, bool>? CanShowDesktopPanel { get; set; }

    public ChatView? ChatView => _chatView;

    public IRelayCommand OpenStrategyCommand { get; }

    public WorkspacePage WorkspacePage => _workspace?.Page ?? WorkspacePage.Overview;

    public bool IsWorkspaceOpen => _workspace?.IsOpen == true;

    public bool IsBrowserOpen => _workspace?.IsBrowserOpen == true;

    internal bool NativePageOverlaps(Visual overlay) =>
        IsWorkspaceOpen && WorkspacePanelController.IsNativePage(WorkspacePage)
        && _workspacePanel is { } panel && panel.TransformToVisual(overlay) is { } transform
        && new Rect(panel.Bounds.Size).TransformToAABB(transform).Intersects(new Rect(overlay.Bounds.Size));

    public void FocusComposer() => _chatView?.FocusComposer();

    public void ShowCurrentBrowserController() => _workspace?.ShowCurrentBrowserController();

    /// <summary>Closes any open page (chat switch, leaving the chat); the overview follows the user's preference.</summary>
    public void CloseWorkspacePages() => _workspace?.ClosePages();

    public void RestoreDesktopPanel() => _workspace?.RestoreDesktop();

    public void Dispose()
    {
        DisposeWorkspace();
        foreach (var state in _desktopStates)
            state.Value.Dispose();
        _desktopStates.Clear();
        GC.SuppressFinalize(this);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        ReconnectWorkspace();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ReconnectWorkspace();
        _overlayLayer = OverlayLayer.GetOverlayLayer(this);
        if (_overlayLayer is not null)
            _overlayLayer.Children.CollectionChanged += OnOverlayLayerChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_overlayLayer is not null)
            _overlayLayer.Children.CollectionChanged -= OnOverlayLayerChanged;
        _overlayLayer = null;
        DisposeWorkspace();
        DisposePresence();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == UseChatIslandChromeProperty)
            ApplyChatIslandChrome();
        else if (change.Property == IsPresenceEnabledProperty)
            _presenceController?.SetEnabled(change.GetNewValue<bool>());
        else if (change.Property == IsPageContentVisibleProperty)
            UpdatePageContentVisibility();
    }

    // A closing viewer leaves the overlay layer before it returns focus to its opener, which may be on
    // the page, so the page comes back then rather than at the next layout pass.
    private void OnOverlayLayerChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        SyncFullScreenViewer();

    private void SyncFullScreenViewer()
    {
        var presented = StrataFullScreenOverlay.IsPresented(this);
        if (presented == _isFullScreenViewerPresented)
            return;

        _isFullScreenViewerPresented = presented;
        UpdatePageContentVisibility();
    }

    private bool ShowsPageContent => IsPageContentVisible && !_isFullScreenViewerPresented;

    private void UpdatePageContentVisibility()
    {
        if (_workspacePageContent is null || _workspacePageContent.IsVisible == ShowsPageContent)
            return;

        _workspacePageContent.IsVisible = ShowsPageContent;
        if (ShowsPageContent)
            Dispatcher.UIThread.Post(UpdateNativePageVisibility, DispatcherPriority.Loaded);
        else
            UpdateNativePageVisibility();
    }

    private void UpdateNativePageVisibility()
    {
        if (_workspacePanel is null)
            return;

        foreach (var browser in _workspacePanel.GetVisualDescendants().OfType<BrowserView>())
        {
            if (ShowsPageContent)
            {
                browser.RefreshBounds();
                browser.ShowCurrentController();
            }
            else
                browser.HideCurrentController();
        }
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);

        _chatView = this.FindControl<ChatView>("PageChat");
        _chatIsland = this.FindControl<Border>("ChatIsland");
        _chatIslandHighlight = this.FindControl<Border>("ChatIslandHighlight");
        if (_chatIslandHighlight is not null)
        {
            // The rim must follow the whole rounded island, but the mask is fully clear
            // below its fade. Clip before Skia allocates a layer for the opacity mask.
            _chatIslandHighlight.SizeChanged += static (sender, e) =>
            {
                if (sender is Border { OpacityMask: LinearGradientBrush fade } rim)
                    rim.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, fade.EndPoint.ToPixels(e.NewSize).Y).Inflate(1));
            };
        }
        _workspacePanel = this.FindControl<Border>("WorkspacePanel");
        _workspaceHeaderBar = this.FindControl<Control>("WorkspaceHeaderBar");
        _workspacePageContent = this.FindControl<Panel>("WorkspacePageContent");

        SizeChanged += (_, _) => _workspace?.RefreshVisibility();
        _workspacePanel?.AddHandler(KeyDownEvent, OnWorkspaceKeyDown, RoutingStrategies.Bubble);

        AutomationProperties.SetName(this, "Page 0 Chat content grid");
        AutomationProperties.SetHelpText(this, "Stable Lumi chat workspace landmark for coding agents and MCP diagnostics.");
        if (_chatView is not null)
        {
            AutomationProperties.SetName(_chatView, "Page 0 Chat view");
            AutomationProperties.SetHelpText(_chatView, "Stable Lumi chat view landmark for coding agents and MCP diagnostics.");
        }

        ApplyChatIslandChrome();
    }

    private void ApplyChatIslandChrome()
    {
        if (_chatIsland is null)
            return;

        _chatIsland.Classes.Set("workspace-island", UseChatIslandChrome);
        _chatIsland.Classes.Set("workspace-flat", !UseChatIslandChrome);

        if (_chatIslandHighlight is not null)
            _chatIslandHighlight.IsVisible = UseChatIslandChrome;
    }

    private void OnWorkspaceBackClick(object? sender, RoutedEventArgs e) => _workspace?.GoBack();

    private void OnWorkspaceCloseClick(object? sender, RoutedEventArgs e) => _workspace?.Close();

    private void OnRefreshFilePreviewClick(object? sender, RoutedEventArgs e) => _workspace?.RefreshFilePreview();

    private void OnOpenFilePreviewClick(object? sender, RoutedEventArgs e) => _workspace?.OpenFilePreviewExternally();

    private void OnReloadAppClick(object? sender, RoutedEventArgs e) => _workspace?.ReloadApp();

    private void OnCloseCanvasClick(object? sender, RoutedEventArgs e) => _workspace?.CloseCanvas();

    private void OnPreviousGitFileClick(object? sender, RoutedEventArgs e) => _workspace?.ShowAdjacentGitFile(-1);

    private void OnNextGitFileClick(object? sender, RoutedEventArgs e) => _workspace?.ShowAdjacentGitFile(1);

    /// <summary>Escape steps back: out of a page, else from one kind back to everything.</summary>
    private void OnWorkspaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _workspace is null)
            return;

        // Alt+Up/Down steps through changed files while a git diff is open.
        if (e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Up or Key.Down)
        {
            if (_workspace.ShowAdjacentGitFile(e.Key == Key.Up ? -1 : 1))
                e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape)
            return;

        if (_workspace.Page != WorkspacePage.Overview)
            _workspace.GoBack();
        else if (DataContext is not ChatViewModel viewModel || !viewModel.Workspace.ShowEverything())
            return;

        e.Handled = true;
    }

    private void ReconnectWorkspace()
    {
        var chatViewModel = DataContext as ChatViewModel;

        if (ReferenceEquals(_attachedDataStore, _dataStore) &&
            ReferenceEquals(_attachedChatViewModel, chatViewModel))
        {
            return;
        }

        var previous = _workspace;
        DisposeWorkspace();

        if (_dataStore is null || chatViewModel is null)
            return;

        var contentGrid = this.FindControl<Grid>("WorkspaceGrid")
            ?? throw new InvalidOperationException("Chat workspace is missing WorkspaceGrid.");
        var parts = new WorkspacePanelParts(
            contentGrid,
            this.FindControl<Control>("ChatIsland")
                ?? throw new InvalidOperationException("Chat workspace is missing ChatIsland."),
            this.FindControl<GridSplitter>("WorkspaceSplitter"),
            _workspacePanel ?? throw new InvalidOperationException("Chat workspace is missing WorkspacePanel."),
            this.FindControl<Control>("WorkspaceOverview")
                ?? throw new InvalidOperationException("Chat workspace is missing WorkspaceOverview."),
            this.FindControl<ContentControl>("WorkspacePageHost")
                ?? throw new InvalidOperationException("Chat workspace is missing WorkspacePageHost."));

        _workspace = new WorkspacePanelController(
            this,
            _dataStore,
            chatViewModel,
            parts,
            ensureChatVisible: () => EnsureChatVisible?.Invoke(),
            canShowBrowserPanel: chatId => CanShowBrowserPanel?.Invoke(chatId) != false,
            canShowDesktopPanel: chatId => CanShowDesktopPanel?.Invoke(chatId) != false,
            desktopState: _desktopStates.GetValue(chatViewModel, static vm => new DesktopPreviewHostState(vm)),
            closedStrategyPages: _closedStrategyPages,
            previous: previous);

        if (_workspaceHeaderBar is not null)
            _workspaceHeaderBar.DataContext = _workspace.Header;

        _attachedDataStore = _dataStore;
        _attachedChatViewModel = chatViewModel;
        _workspace.RestoreDesktop();

        // Persistent ambient field: created ONCE for the lifetime of this (reused) workspace grid and
        // RE-POINTED at the new surface on a chat switch. ChatWorkspaceView is a single named element in
        // the shell whose DataContext is rebound when ChatVM swaps (each chat owns its own surface), so
        // the grid — and the glow living in it — survive the swap. Disposing + recreating the controller
        // here (as the workspace panel is) would destroy the welcome glow and spawn a fresh one
        // already at the chat state, so the field could never visibly GLIDE from the hero down to the
        // composer — it would just appear there. Keeping the SAME field and repointing it is what lets
        // the presence travel from welcome to an opened chat.
        if (_presenceController is null)
        {
            _presenceController = new PresenceController(contentGrid, IsPresenceEnabled);
            _presenceController.Attach(chatViewModel);
        }
        else
        {
            _presenceController.Repoint(chatViewModel);
        }
    }

    private void DisposeWorkspace()
    {
        // The presence controller is intentionally NOT disposed here: it persists across chat-surface
        // swaps (this method runs on every DataContext rebind) and is torn down only when the view
        // genuinely leaves the visual tree — see DisposePresence / OnDetachedFromVisualTree.
        _workspace?.Dispose();
        _workspace = null;
        if (_workspaceHeaderBar is not null)
            _workspaceHeaderBar.DataContext = null;
        _attachedDataStore = null;
        _attachedChatViewModel = null;
    }

    private void DisposePresence()
    {
        _presenceController?.Dispose();
        _presenceController = null;
    }
}
