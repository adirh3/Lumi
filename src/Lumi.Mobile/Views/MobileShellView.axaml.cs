using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Layout;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Behaviors;
using Lumi.UI;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using StrataTheme.Animation;

namespace Lumi.Mobile.Views;

/// <summary>
/// The adaptive shell. Owns three things the shared Strata controls deliberately do not know about:
/// display size classes, OS safe-area insets, and the soft keyboard.
/// </summary>
public partial class MobileShellView : UserControl
{
    private IInsetsManager? _insets;
    private IInputPane? _inputPane;
    private TopLevel? _topLevel;
    private Thickness _safeArea;
    private bool _hasHostInsets;
    private double _keyboardInset;
    private double _keyboardTop = double.NaN;
    private int _keyboardMotionVersion;
    private bool _isApplicationActive = true;
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
    private double _smoothnessKeyboardTarget;
    internal double SmoothnessKeyboardInset => _keyboardInset;
    internal bool IsSmoothnessKeyboardSettled => Math.Abs(_keyboardInset - _smoothnessKeyboardTarget) < 1;
    internal event Action<double, double>? SmoothnessKeyboardReported;

    private void ReportSmoothnessKeyboard(double target, TimeSpan duration = default)
    {
        _smoothnessKeyboardTarget = target;
        SmoothnessKeyboardReported?.Invoke(target, duration.TotalMilliseconds);
    }
#endif
    private readonly Dictionary<Control, MobileEntrance> _pageEntrances = [];
    private readonly HashSet<StrataBottomSheet> _presentedSheets = [];
    private readonly StrataNavigationDrawer? _navigationDrawer;
    private readonly Border? _navigationSpacer;
    private readonly Island? _chatIsland;
    private Control? _retainedPage;

    /// <summary>Posture pushed in by the host (Android hinge info, or the desktop simulator).</summary>
    public static readonly StyledProperty<FoldPosture> PostureProperty =
        AvaloniaProperty.Register<MobileShellView, FoldPosture>(nameof(Posture));

    public static readonly StyledProperty<double> HingeSizeProperty =
        AvaloniaProperty.Register<MobileShellView, double>(nameof(HingeSize));

    public static readonly StyledProperty<double> HingePositionProperty =
        AvaloniaProperty.Register<MobileShellView, double>(nameof(HingePosition));

    /// <summary>Where a form in a file or a plan opens its pickers: over all of the app, among its sheets.</summary>
    public Panel InteractivePickerHost => this.GetControl<Panel>("ShellSheets");

    static MobileShellView()
    {
        PostureProperty.Changed.AddClassHandler<MobileShellView>((view, _) => view.PushLayout());
        HingeSizeProperty.Changed.AddClassHandler<MobileShellView>((view, _) => view.PushLayout());
        HingePositionProperty.Changed.AddClassHandler<MobileShellView>((view, _) => view.PushLayout());
    }

    public MobileShellView() : this(retainCoveredPages: OperatingSystem.IsBrowser()) { }

    internal MobileShellView(bool retainCoveredPages)
    {
        InitializeComponent();
        FollowMotionPreference();
        // Every picture in a chat opens full screen with the phone's own Share and Save.
        StrataMarkdown.SetImageActionHost(this, new MobileImageActions());
        AddHandler(StrataBottomSheet.PresentationChangedEvent, OnSheetPresentationChanged);
        AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) => (DataContext as MobileShellViewModel)?.NoteScrolling(), handledEventsToo: true);
        AddHandler(KeyDownEvent, OnShellKeyDown, RoutingStrategies.Bubble);
        AddHandler(PointerPressedEvent, (_, e) => _pressedBeforePlaceDrawn =
            !e.Handled && _placeDrawn is { IsCompleted: false } ? e.GetPosition(this) : null,
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnReleased);
        _navigationDrawer = this.FindControl<StrataNavigationDrawer>("NavDrawer");
        _navigationSpacer = this.FindControl<Border>("NavigationSpacer");
        if (_navigationDrawer is { } drawer)
            drawer.PropertyChanged += OnDrawerPropertyChanged;
        if (this.FindControl<TextBox>("RenameChatBox") is { } renameBox)
            renameBox.PropertyChanged += OnRenameBoxPropertyChanged;
        foreach (var name in new[] { "ConnectHost", "LibraryHost", "SettingsPage", "SearchPage", "ChatSettingsOverlay" })
        {
            if (this.FindControl<Control>(name) is { } page)
                page.PropertyChanged += OnPageVisibilityChanged;
        }
        foreach (var name in new[] { "ModelSheet", "RunSettingsSheet" })
        {
            if (this.FindControl<StrataBottomSheet>(name) is { } sheet)
                sheet.PropertyChanged += OnChatSettingsSheetPropertyChanged;
        }
        if (retainCoveredPages)
        {
            var chat = this.GetControl<ChatDetailView>("ChatSurface");
            _chatIsland = chat.GetControl<Island>("ChatIsland");
            chat.GetControl<Panel>("MessageMenuLayer").PropertyChanged += OnPageVisibilityChanged;
        }
    }

    /// <summary>
    /// For a host that covers the app while it starts: completes once the app's first frame is drawn, with the chat it
    /// opens on in it unless that would keep the user waiting for the PC.
    /// </summary>
    public async Task WaitForFirstFrameAsync()
    {
        if (this.FindControl<ChatDetailView>("ChatSurface") is { } chat)
            await chat.WaitForStartupChatAsync();

        // Having a surface to draw on doesn't mean that anything has been drawn on it.
        if (ElementComposition.GetElementVisual(this) is { } visual)
            await visual.Compositor.RequestCompositionBatchCommitAsync().Rendered;
    }

    /// <summary>
    /// For a desktop window that keeps showing one computer until another's chats are there: completes once they are,
    /// with the chat that was open on it, or after <paramref name="limit"/>, when the app's own loading and connection
    /// states say more than waiting would.
    /// </summary>
    public async Task WaitForChatsAsync(TimeSpan limit)
    {
        if (DataContext is not MobileShellViewModel shell || this.FindControl<ChatDetailView>("ChatSurface") is not { } chat)
            return;
        var started = Stopwatch.GetTimestamp();
        await shell.WaitForChatsAsync(limit);
        // On a first visit, which chat is open on that computer is only known now.
        if (limit - Stopwatch.GetElapsedTime(started) is { Ticks: > 0 } left)
            await chat.WaitForStartupChatAsync(left);
    }

    private void OnChatSettingsSheetPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != StrataBottomSheet.IsOpenProperty
            || sender is not StrataBottomSheet { IsOpen: true } sheet)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!sheet.IsOpen || !sheet.IsEffectivelyVisible)
                return;

            if (sheet.Name == "ModelSheet")
            {
                if (DataContext is MobileShellViewModel shell
                    && this.FindControl<ItemsControl>("ModelSheetList") is { } list)
                {
                    var selectedRow = shell.Chat.ModelOptions.FirstOrDefault(row => row.IsSelected);
                    if (selectedRow is not null)
                        list.ScrollIntoView(shell.Chat.ModelRows.IndexOf(selectedRow));
                }
                var selected = sheet.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.DataContext is ModelPickerOption { IsSelected: true }
                                              && button.Classes.Contains("model-option"));
                selected?.BringIntoView();
                selected?.Focus();
            }
            else
            {
                this.FindControl<Button>("RunSettingsModelButton")?.Focus();
            }
        }, DispatcherPriority.Loaded);
    }

    private void PlaceModelSettings()
    {
        if (this.FindControl<Border>("ModelSheetSettings") is not { } settings
            || this.FindControl<DockPanel>("ModelSheetLayout") is not { } docked
            || this.FindControl<StackPanel>("ModelSheetScrollContent") is not { } scrolled)
            return;

        var target = DataContext is MobileShellViewModel { Layout.IsShortHeight: true }
            ? (Panel)scrolled : docked;
        if (ReferenceEquals(settings.Parent, target))
            return;

        (settings.Parent as Panel)?.Children.Remove(settings);
        if (ReferenceEquals(target, docked))
            docked.Children.Insert(0, settings);
        else
            scrolled.Children.Add(settings);
    }

    private void OnDrawerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // A different conversation already has its own entrance. As with a change of place,
        // don't queue it behind a second, full-screen slide of the list over an empty canvas.
        if (e.Property == StrataNavigationDrawer.IsOpenProperty
            && sender is StrataNavigationDrawer landing
            && (_landPlaceChange || landing is { IsModal: true, IsOpen: false }
                && DataContext is MobileShellViewModel { IsChatPage: true, Chat.IsInitialLoading: true }))
            landing.CompleteMotion();

        // A docked list starts sliding from where it is: the chat's island follows it from there, not
        // from where the list is going, so it never jumps ahead of the first frame. A list sent back
        // before its first frame never moved at all.
        if (e.Property == StrataNavigationDrawer.IsOpenProperty
            && sender is StrataNavigationDrawer settling
            && DataContext is MobileShellViewModel moving)
        {
            moving.NavigationProgress = settling.Progress;
            if (Math.Abs(settling.Progress - (settling.IsOpen ? 1 : 0)) > 0.001)
                moving.IsDrawerMoving = true;
            else if (moving.IsDrawerMoving)
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(DataContext, moving)
                        && (settling.Progress <= 0.001 || settling.Progress >= 0.999))
                        moving.IsDrawerMoving = false;
                }, DispatcherPriority.Loaded);
        }

        if (e.Property == StrataNavigationDrawer.ProgressProperty
            && sender is StrataNavigationDrawer drawer
            && DataContext is MobileShellViewModel shell)
        {
            shell.NavigationProgress = drawer.Progress;
            shell.IsDrawerPresented = drawer.Progress > 0.001;
            if (drawer.Progress is > 0.001 and < 0.999)
                shell.IsDrawerMoving = true;
            else if (shell.IsDrawerMoving)
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(DataContext, shell)
                        && (drawer.Progress <= 0.001 || drawer.Progress >= 0.999))
                        shell.IsDrawerMoving = false;
                }, DispatcherPriority.Loaded);
        }

        if (e.Property == StrataNavigationDrawer.ProgressProperty
            || e.Property == StrataNavigationDrawer.PanelWidthProperty
            || e.Property == StrataNavigationDrawer.IsModalProperty)
            UpdateNavigationLayout();
    }

    private void UpdateNavigationLayout()
    {
        if (_navigationDrawer is not { } drawer || _navigationSpacer is not { } spacer)
            return;

        // Resize the mounted conversation, including its native editor, rather than translating a
        // fixed-width surface and exposing its trailing edge. Only a physical hinge reserves a pane
        // independently of motion, and not while a file preview has the chat on the hinge's leading
        // side. The layout engine coalesces updates; no visual is recreated.
        spacer.Width = DataContext is MobileShellViewModel shell
            ? shell.ReservesHingeForNavigation ? shell.Layout.HingePosition
                : drawer.IsModal ? 0 : drawer.PanelWidth * drawer.Progress
            : 0;

        // The phone's opaque, full-width list covers the chat completely at rest. Keep its layout
        // mounted, but do not paint the chat's glass and shadows through an opaque page.
        if (this.FindControl<ChatDetailView>("ChatSurface") is { } chat)
            chat.Opacity = drawer.IsModal && drawer.Progress >= 1
                && Bounds.Width > 0 && drawer.PanelWidth >= Bounds.Width ? 0 : 1;
        UpdateRetainedPage();
    }

    private void OnSheetPresentationChanged(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not StrataBottomSheet sheet)
            return;
        if (!sheet.IsPresented)
            ForgetSheet(sheet);
        else if (_presentedSheets.Add(sheet))
            sheet.DetachedFromVisualTree += OnPresentedSheetDetached;
        UpdateSheetPresentation();
    }

    // A sheet removed while presented, such as an interactive answer's picker, cannot report its
    // dismissal from outside the tree, so leaving the tree ends its presentation.
    private void OnPresentedSheetDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is StrataBottomSheet sheet)
            ForgetSheet(sheet);
        UpdateSheetPresentation();
    }

    private void ForgetSheet(StrataBottomSheet sheet)
    {
        if (_presentedSheets.Remove(sheet))
            sheet.DetachedFromVisualTree -= OnPresentedSheetDetached;
    }

    private void UpdateSheetPresentation()
    {
        // A side panel sits beside the chat rather than over it, so it never suspends the page.
        if (DataContext is MobileShellViewModel shell)
            shell.IsModalSheetPresented = _presentedSheets.Any(sheet =>
                sheet.IsEffectivelyVisible && !sheet.Classes.Contains("side-panel"));
        UpdateRetainedPage();
    }

    // Cache only the stationary page under moving glass, never the glass or a scroll extent.
    private void UpdateRetainedPage()
    {
        if (_chatIsland is null)
            return;

        var page = CoveredPage();
        if (ReferenceEquals(page, _retainedPage))
            return;

        // Avalonia 12.2.2 doesn't invalidate on CacheMode changes, including removal.
        if (_retainedPage is { } previous)
        {
            previous.ClearValue(CacheModeProperty);
            previous.InvalidateVisual();
        }

        _retainedPage = page;
        if (page is not null)
        {
            page.CacheMode = new Avalonia.Media.BitmapCache { EnableClearType = true, SnapsToDevicePixels = true };
            page.InvalidateVisual();
        }
    }

    private Control? CoveredPage()
    {
        // Docked panes reflow as they move. Only flat, opaque pages keep their usual subpixel text.
        if (_topLevel is null || _navigationDrawer is not { IsModal: true } drawer
            || DataContext is not MobileShellViewModel { IsPaired: true, IsSinglePane: true } shell)
            return null;

        if (drawer.Progress >= 1)
            return shell.IsModalSheetPresented ? this.FindControl<Border>("DrawerPane") : null;

        // A closing preview has already left the view model, but still covers the chat until it lands.
        if (shell.IsChatPage && shell.IsFilePreviewMoving)
            return _previewBeside ? null : _chatIsland;
        if (shell.IsFilePreviewCoveringChat)
            return null;

        if (!shell.IsModalSheetPresented && drawer.Progress <= 0 && !shell.Chat.IsMessageMenuOpen)
            return null;

        return shell.Page switch
        {
            MobilePage.Chat when shell.ChatIslandFrame == 0 => _chatIsland,
            MobilePage.Library => this.FindControl<LibraryView>("LibraryPage")?.FindControl<ListDetailPanel>("LibraryPanes"),
            MobilePage.Settings => this.FindControl<MobileSettingsView>("SettingsPage")?.FindControl<ListDetailPanel>("SettingsPanes"),
            MobilePage.Search => this.FindControl<MobileSearchView>("SearchPage"),
            _ => null
        };
    }

    private void OnPageVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty)
            return;
        UpdateSheetPresentation();
        if (sender is not Control page)
            return;

        if (page.IsVisible)
        {
            switch (page.Name)
            {
                case "ConnectHost":
                    this.FindControl<ConnectView>("ConnectPage")?.EnsureInitialized();
                    return;
                case "LibraryHost":
                    this.FindControl<LibraryView>("LibraryPage")?.EnsureInitialized();
                    break;
                case "SettingsPage":
                    this.FindControl<MobileSettingsView>("SettingsPage")?.EnsureInitialized();
                    break;
                case "SearchPage":
                    this.FindControl<MobileSearchView>("SearchPage")?.EnsureInitialized();
                    break;
            }
        }

        Control? content = page.Name switch
        {
            "LibraryHost" => this.FindControl<LibraryView>("LibraryPage")?.FindControl<StackPanel>("LibraryListContent"),
            "SettingsPage" => this.FindControl<MobileSettingsView>("SettingsPage")?.FindControl<StackPanel>("SettingsContent"),
            "SearchPage" => this.FindControl<MobileSearchView>("SearchPage")?.FindControl<StackPanel>("SearchResultsContent"),
            _ => null
        };
        if (content is null)
            return;

        if (!page.IsVisible)
        {
            if (_pageEntrances.TryGetValue(content, out var previous))
                previous.Stop();
            return;
        }

        PlayPageEntrance(content);
    }

    /// <summary>What a page shows rises into place, in a desktop window as far and as fast as the window's own pages do.</summary>
    private void PlayPageEntrance(Control content)
    {
        if (!_pageEntrances.TryGetValue(content, out var entrance))
            _pageEntrances[content] = entrance = DataContext is MobileShellViewModel { IsDesktopHub: true }
                ? new MobileEntrance(content, offsetY: 10, duration: TimeSpan.FromMilliseconds(240))
                : new MobileEntrance(content);
        entrance.Play();
    }

    /// <summary>The phone's own setting. A desktop window's reaches another computer's chats through their host.</summary>
    private void FollowMotionPreference()
    {
        if (MobilePlatformServices.IsMotionReduced?.Invoke() == true)
            UIMotion.SetIsOff(this, true);
        else
            ClearValue(UIMotion.IsOffProperty);
    }

    private void OnRenameBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || sender is not TextBox { IsVisible: true } box)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (box.IsEffectivelyVisible && DataContext is MobileShellViewModel { IsRenamingChat: true })
            {
                box.Focus();
                box.SelectAll();
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnChatRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MobileShellViewModel shell)
            return;

        if (e.Key == Key.Enter && shell.SaveChatNameCommand.CanExecute(null))
        {
            shell.SaveChatNameCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            // Escape steps back to the actions, matching system Back, before the sheet can close.
            shell.CancelChatActionCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>A key pressed while nothing in the shell has the focus.</summary>
    public void TakeShortcut(KeyEventArgs e) => OnShellKeyDown(this, e);

    /// <summary>
    /// A tablet with a keyboard answers the desktop's shortcuts: Ctrl+K search, Ctrl+N new chat, Ctrl+L the
    /// composer, Ctrl+B the chat list, Ctrl+, Settings and Ctrl+1–4 the places, in the desktop's order. On a
    /// new chat Ctrl+Alt+L and Ctrl+Alt+W choose its checkout.
    /// </summary>
    private void OnShellKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && _topLevel is not null)
        {
            var back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            _topLevel.RaiseEvent(back);
            e.Handled = back.Handled;
            return;
        }

        if (e.Handled || DataContext is not MobileShellViewModel { IsPaired: true } shell)
            return;

        if (e.KeyModifiers is (KeyModifiers.Control | KeyModifiers.Alt) or (KeyModifiers.Meta | KeyModifiers.Alt)
            && shell is { Page: MobilePage.Chat, Chat.Header.ShowComposerCheckout: true } && e.Key is Key.L or Key.W)
        {
            (e.Key == Key.L ? shell.Chat.Header.UseLocalCheckoutCommand : shell.Chat.Header.UseNewWorktreeCommand).Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Meta))
            return;

        switch (e.Key)
        {
            case Key.K:
                shell.OpenSearchCommand.Execute(null);
                break;
            case Key.N:
                shell.ChatList.NewChatCommand.Execute(null);
                break;
            case Key.L:
                if (shell.Page != MobilePage.Chat)
                    shell.SelectPlace(MobilePlace.Chats);
                // With one pane the list lies over the chat.
                if (!shell.CanDockDrawer)
                    shell.IsDrawerOpen = false;
                shell.Chat.FocusComposer();
                break;
            case Key.B:
                if (shell.Page != MobilePage.Chat)
                    shell.SelectPlace(MobilePlace.Chats);
                else
                    shell.ToggleDrawerCommand.Execute(null);
                break;
            case Key.OemComma:
            case Key.D4:
                shell.SelectPlace(MobilePlace.Settings);
                break;
            case Key.D1:
                shell.SelectPlace(MobilePlace.Chats);
                break;
            case Key.D2:
                shell.SelectPlace(MobilePlace.Jobs);
                break;
            case Key.D3:
                shell.SelectPlace(MobilePlace.Customize);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    public FoldPosture Posture
    {
        get => GetValue(PostureProperty);
        set => SetValue(PostureProperty, value);
    }

    public double HingeSize
    {
        get => GetValue(HingeSizeProperty);
        set => SetValue(HingeSizeProperty, value);
    }

    public double HingePosition
    {
        get => GetValue(HingePositionProperty);
        set => SetValue(HingePositionProperty, value);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is null)
            return;

        // Avalonia sets Padding on the TopLevel's content child itself when AutoSafeAreaPadding is
        // on (it defaults to true). We need the insets split across our own surfaces — the drawer
        // and scrim must run edge to edge under the bars while only the content is inset — so we
        // take ownership. Leaving the automatic one on meant two mechanisms writing the same
        // property, ours silently winning on priority, and no way to tell which value was live.
        TopLevel.SetAutoSafeAreaPadding(this, false);

        _insets = _topLevel.InsetsManager;
        if (_insets is not null)
        {
            // Draw behind the status/navigation bars and pad manually: that is what makes the
            // transcript feel like it belongs to the device rather than sitting in a letterbox.
            _insets.DisplayEdgeToEdgePreference = true;
            _insets.SafeAreaChanged += OnSafeAreaChanged;
            if (!_hasHostInsets)
                _safeArea = _insets.SafeAreaPadding;
        }

        _inputPane = _topLevel.InputPane;
        if (_inputPane is not null)
            _inputPane.StateChanged += OnInputPaneStateChanged;

        // RenderScaling starts at 1 and only becomes the real display density once the surface is
        // created, and the Android backend divides the raw insets by it. A safe-area report that
        // lands before that is therefore in the wrong scale, and nothing re-sends it — so re-read
        // on every scaling change, which is what Avalonia's own PageNavigationHost does.
        _topLevel.ScalingChanged += OnScalingChanged;
        _topLevel.BackRequested += OnBackRequested;

        ApplyInsets();
        PushLayout();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachFilePreview();
        foreach (var entrance in _pageEntrances.Values)
            entrance.Dispose();
        _pageEntrances.Clear();
        foreach (var sheet in _presentedSheets.ToList())
            ForgetSheet(sheet);

        if (_insets is not null)
            _insets.SafeAreaChanged -= OnSafeAreaChanged;

        if (_inputPane is not null)
            _inputPane.StateChanged -= OnInputPaneStateChanged;

        if (_topLevel is not null)
        {
            _topLevel.BackRequested -= OnBackRequested;
            _topLevel.ScalingChanged -= OnScalingChanged;
        }

        _insets = null;
        _inputPane = null;
        _topLevel = null;
        UpdateRetainedPage();

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);

        // RenderScaling is only correct once the surface exists, and ApplyInsets depends on it —
        // the very first safe-area report arrives before that, at a placeholder scale of 1.
        ApplyInsets();
        PushLayout();
    }

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e)
        => ApplyNativeInsets(e.SafeAreaPadding);

    internal void ApplyNativeInsets(Thickness safeArea)
    {
        if (_hasHostInsets)
            return;
        _safeArea = safeArea;
        ApplyInsets();
    }

    /// <summary>
    /// Applies host-owned safe-area and viewport geometry. Tests can also supply insets when the
    /// headless platform reports none.
    /// </summary>
    internal void ApplyPlatformInsets(
        Thickness safeArea,
        double keyboardInset = 0,
        double? viewportHeight = null)
    {
        // The browser host measures CSS insets correctly. Avalonia.Browser 12.1.4 swaps right and
        // bottom, so native resize/scaling notifications must not replace the host's geometry.
        _hasHostInsets = true;
        _safeArea = safeArea;
        ApplyKeyboardInset(keyboardInset, viewportHeight);
    }

    private void ApplyKeyboardInset(double keyboardInset, double? viewportHeight = null)
    {
        _keyboardMotionVersion++;
        _keyboardInset = _isApplicationActive ? keyboardInset : 0;
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        ReportSmoothnessKeyboard(_keyboardInset);
#endif
        // Browser viewport events can arrive before Avalonia's ResizeObserver. Keep the keyboard
        // edge in the measured host's coordinates rather than combining it with a stale height.
        var fullHeight = viewportHeight ?? (DataContext is MobileShellViewModel shell && shell.Layout.Height > 0
            ? shell.Layout.Height
            : _topLevel?.ClientSize.Height ?? Bounds.Height);
        _keyboardTop = _keyboardInset > 0 ? Math.Max(0, fullHeight - _keyboardInset) : double.NaN;
        ApplyInsets();
    }

    /// <summary>Clears transient IME geometry when the platform backgrounds the app.</summary>
    public void NotifyApplicationDeactivated()
    {
        _isApplicationActive = false;
        LifecycleOpacityPulse.SetIsPaused(this, true);
        _keyboardMotionVersion++;
        _keyboardInset = 0;
        _keyboardTop = double.NaN;
        ApplyInsets();
        if (DataContext is MobileShellViewModel shell)
            _ = shell.NotifyApplicationDeactivatedAsync();
    }

    public void NotifyApplicationActivated()
    {
        _isApplicationActive = true;
        FollowMotionPreference();
        LifecycleOpacityPulse.SetIsPaused(this, false);
        _keyboardMotionVersion++;
        _keyboardInset = 0;
        _keyboardTop = double.NaN;
        ApplyInsets();

        if (DataContext is MobileShellViewModel shell)
            _ = shell.NotifyApplicationActivatedAsync();
    }

    private void OnScalingChanged(object? sender, EventArgs e)
    {
        if (_insets is not null)
            ApplyNativeInsets(_insets.SafeAreaPadding);
        else
            ApplyInsets();
    }

    private void OnInputPaneStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        if (!_hasHostInsets)
            ApplyInputPaneGeometry(e.NewState, e.EndRect, e.AnimationDuration, e.Easing);
    }

    /// <param name="duration">
    /// The keyboard's own slide. Android reports it once, as the slide starts; the composer and the
    /// conversation then follow it frame by frame, as in native apps, instead of jumping to where it
    /// ends. Only the chat's height changes on those frames, so its messages keep their measurements.
    /// </param>
    internal void ApplyInputPaneGeometry(
        InputPaneState state, Rect occludedRect, TimeSpan duration = default, IEasing? easing = null)
    {
        if (!_isApplicationActive)
            return;
        // Lift the composer above the keyboard.
        //
        // The rect is NOT a height measured from the bottom: it is a client-space rectangle whose
        // Top already accounts for the navigation bar (the reported height is the IME inset MINUS
        // the navbar, because the navbar is separately part of the safe area). Measuring from the
        // bottom of the client area to that Top is therefore the whole occluded strip, and matches
        // the pattern in Avalonia's own SafeAreaDemo. Treating EndRect.Height as the inset — which
        // is what this did — dropped the navigation bar's worth of padding and left the composer
        // partly under the keyboard.
        var rect = state == InputPaneState.Open && occludedRect.Top > _safeArea.Top
            ? occludedRect
            : default;
        var target = rect.Height > 0 && _topLevel is { } top
            ? Math.Max(0, top.ClientSize.Height - rect.Top)
            : 0;
#if DEBUG || LUMI_MOBILE_SMOOTHNESS
        ReportSmoothnessKeyboard(target, duration);
#endif

        var version = ++_keyboardMotionVersion;
        var from = _keyboardInset;
        if (duration <= TimeSpan.Zero || _topLevel is not { } topLevel || Math.Abs(target - from) < 1)
        {
            SetKeyboardInset(target);
            return;
        }

        var curve = easing ?? new CubicEaseOut();
        var clock = Stopwatch.StartNew();
        void OnFrame(TimeSpan _)
        {
            if (version != _keyboardMotionVersion || !_isApplicationActive)
                return;
            var progress = Math.Min(1, clock.Elapsed / duration);
            SetKeyboardInset(from + (target - from) * curve.Ease(progress));
            if (progress < 1)
                topLevel.RequestAnimationFrame(OnFrame);
        }
        topLevel.RequestAnimationFrame(OnFrame);
    }

    private void SetKeyboardInset(double inset)
    {
        _keyboardInset = inset;
        _keyboardTop = inset > 0 && _topLevel is { } top ? top.ClientSize.Height - inset : double.NaN;
        ApplyInsets();
    }

    internal void ApplyPlatformKeyboardInset(double keyboardInset)
    {
        if (_isApplicationActive)
            ApplyKeyboardInset(keyboardInset);
    }

    private void ApplyInsets()
    {
        // The Android InsetsManager already divides by RenderScaling — SafeAreaPadding, OccludedRect
        // and EndRect are all in device-independent units. This used to divide by RenderScaling a
        // SECOND time, which on a 2.625x device left only 38% of the real inset: the top bar rode up
        // under the status bar and the composer sat under the keyboard. Apply the values as given.
        var safe = _safeArea;

        // A hosted viewport can be smaller than its enclosing desktop simulator window.
        var fullHeight = _hasHostInsets ? Bounds.Height
            : _topLevel?.ClientSize.Height
              ?? (DataContext as MobileShellViewModel)?.Layout.Height
              ?? Bounds.Height;
        var activeHeight = DataContext is MobileShellViewModel shellWithLayout
            ? shellWithLayout.UsableContentHeight
            : fullHeight;
        if (activeHeight <= 0)
            activeHeight = fullHeight;

        // In tabletop posture the app occupies the upper pane. An IME wholly inside the lower pane
        // does not occlude that content, and neither does the bottom system bar.
        var keyboardOverlap = double.IsNaN(_keyboardTop)
            ? Math.Min(_keyboardInset, activeHeight)
            : Math.Max(0, activeHeight - _keyboardTop);
        var reachesWindowBottom = activeHeight >= fullHeight - 0.5;
        var safeBottom = reachesWindowBottom ? safe.Bottom : 0;
        var bottom = Math.Max(safeBottom, keyboardOverlap);

        // Published rather than applied as Padding here. Padding the shell inset every surface —
        // drawer, top bar, conversation background — so the app sat in a letterbox with a dead band
        // under the status bar. The views take these insets on their own CONTENT while their
        // backgrounds run to the edges, which is what makes it look full-screen.
        var target = new Thickness(safe.Left, safe.Top, safe.Right, bottom);
        if (DataContext is MobileShellViewModel shell)
        {
            shell.SafeArea = target;
            shell.IsKeyboardOpen = keyboardOverlap > 1;
            // The browser composer's own gap and inner padding clear the home indicator.
            // Keep native bar clearance and the existing gap above an overlapping IME.
            var composerBottom = _hasHostInsets && !shell.IsKeyboardOpen ? 0 : bottom;
            shell.ComposerSafeAreaBottom = new Thickness(0, 0, 0, composerBottom);
        }

        if (_lastInsets == target)
            return;

        _lastInsets = target;
        PushLayout();
    }

    private Thickness _lastInsets = new(double.NaN);

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        // The Android system back gesture must dismiss our own overlays before leaving the app.
        if (!e.Handled && this.FindControl<ChatDetailView>("ChatSurface") is { } chat
            && (chat.TryCloseSendMenu() || chat.TryMinimizeSideChat()))
        {
            e.Handled = true;
            return;
        }

        if (!e.Handled && DataContext is MobileShellViewModel { CanGoBack: true } shell)
        {
            shell.GoBackCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void PushLayout()
    {
        if (DataContext is not MobileShellViewModel shell)
            return;

        // Size classes are decided on the space content actually gets, which is the window minus
        // the safe area — not the raw window. Reading Padding here was correct only while the shell
        // itself was padded; the insets now live on the view model.
        var insets = _lastInsets;
        if (double.IsNaN(insets.Left))
            insets = default;

        var width = Bounds.Width - insets.Left - insets.Right;
        // Surfaces stay edge-to-edge; safe areas are applied by their own content. Width loses side
        // cutouts for adaptive columns, but height must remain the full window or the root is
        // letterboxed by the status/navigation insets.
        var height = Bounds.Height;

        shell.UpdateLayout(width, height, Posture, HingeSize, HingePosition);
        UpdateNavigationLayout();
        UpdateSheetPresentation();
        ApplyInsets();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        var isAnotherComputer = _placeSource is not null && DataContext is MobileShellViewModel;
        if (_placeSource is not null)
        {
            _placeSource.PropertyChanged -= OnShellPlaceChanged;
            _placeSource.ChatList.ScopeChanged -= ResetDrawerScroll;
            _placeSource.ChatList.Rebuilt -= RevealFirstChats;
        }
        _placeSource = DataContext as MobileShellViewModel;
        if (_placeSource is not null)
        {
            _lastPlace = _placeSource.Place;
            _placeSource.PropertyChanged += OnShellPlaceChanged;
            _placeSource.ChatList.ScopeChanged += ResetDrawerScroll;
            _placeSource.ChatList.Rebuilt += RevealFirstChats;
        }

        // A fresh view model has no insets yet; re-publish whatever the OS already told us.
        ApplyInsets();
        PushLayout();
        if (DataContext is MobileShellViewModel shell)
        {
            if (!shell.IsPaired)
                this.FindControl<ConnectView>("ConnectPage")?.EnsureInitialized();
            else if (shell.IsLibraryPage)
                this.FindControl<LibraryView>("LibraryPage")?.EnsureInitialized();
            else if (shell.IsSettingsPage)
                this.FindControl<MobileSettingsView>("SettingsPage")?.EnsureInitialized();
            else if (shell.IsSearchPage)
                this.FindControl<MobileSearchView>("SearchPage")?.EnsureInitialized();

            if (this.FindControl<StrataNavigationDrawer>("NavDrawer") is { } drawer)
            {
                shell.NavigationProgress = drawer.Progress;
                shell.IsDrawerPresented = drawer.Progress > 0.001;
                shell.IsDrawerMoving = drawer.Progress is > 0.001 and < 0.999;
            }
        }
        AttachFilePreview(DataContext as MobileShellViewModel);
        UpdateNavigationLayout();
        UpdateSheetPresentation();
        PlaceModelSettings();
        // A phone that starts on chats it has shows them at once.
        _awaitsFirstChats = isAnotherComputer || _placeSource?.ChatList.HasFirstPage == false;
        RevealFirstChats();
    }

    private bool _awaitsFirstChats;

    /// <summary>A computer's chats rise into the list as a page does, once they come in.</summary>
    private void RevealFirstChats()
    {
        if (!_awaitsFirstChats || _placeSource is not { ChatList.HasFirstPage: true })
            return;
        _awaitsFirstChats = false;
        if (this.FindControl<MobileDrawerView>("DrawerContent")?.FindControl<StackPanel>("DrawerHistory") is { } chats)
            PlayPageEntrance(chats);
    }

    private MobileShellViewModel? _placeSource;
    private MobilePlace _lastPlace;
    private bool _landPlaceChange;

    private void ResetDrawerScroll() =>
        this.FindControl<MobileDrawerView>("DrawerContent")?.FindControl<ScrollViewer>("DrawerScroll")?.ScrollToHome();

    /// <summary>
    /// Moving between places swaps the page in place, as a tab bar does, while the places' highlight
    /// glides to the new place. On a phone the chat list is the drawer, so going to or from Chats would
    /// otherwise slide the whole list across the screen; it lands at once instead. The same applies
    /// when loading a different chat. Returning to the mounted chat and swiping keep their movement.
    /// </summary>
    private void OnShellPlaceChanged(object? sender, PropertyChangedEventArgs e)
    {

        if (e.PropertyName == nameof(MobileShellViewModel.IsNeedsYouSheetOpen) && sender is MobileShellViewModel { IsNeedsYouSheetOpen: true })
        {
            this.FindControl<InboxPanel>("InboxPanel")?.ScrollToTop();
            return;
        }

        if (e.PropertyName == nameof(MobileShellViewModel.Layout))
        {
            PlaceModelSettings();
            return;
        }

        if (e.PropertyName != nameof(MobileShellViewModel.Place)
            || sender is not MobileShellViewModel shell
            || shell.Place == _lastPlace)
            return;

        _lastPlace = shell.Place;
        _placeDrawn = Dispatcher.UIThread.CheckAccess()
            ? ElementComposition.GetElementVisual(this)?.Compositor.RequestCompositionBatchCommitAsync().Rendered
            : null;
        // The drawer's open state follows the place later in this same update; it lands the moment it
        // changes (OnDrawerPropertyChanged), before a frame can show the list sliding.
        _landPlaceChange = true;
        Dispatcher.UIThread.Post(() => _landPlaceChange = false);
    }

    private Task? _placeDrawn;
    private Point? _pressedBeforePlaceDrawn;
    private readonly List<(Point Pressed, Point Released)> _tapsBeforePlaceDrawn = [];

    /// <summary>
    /// A page takes touches once it has been drawn, and each has its own places at the same spot. To a finger that moves
    /// on before that they never went away, so its tap goes to the place under it as soon as there is one. The tapped
    /// event wouldn't do: a quick tap beside the last one is a double tap to it, and it isn't raised for either.
    /// </summary>
    private async void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressedBeforePlaceDrawn is not { } pressed || e.InitialPressMouseButton != MouseButton.Left)
            return;
        _pressedBeforePlaceDrawn = null;
        _tapsBeforePlaceDrawn.Add((pressed, e.GetPosition(this)));
        if (_tapsBeforePlaceDrawn.Count > 1)
            return;

        while (_placeDrawn is { IsCompleted: false } drawn)
        {
            await drawn;
            // On a single thread the wait ends inside the drawing itself.
            await Task.Yield();
        }
        // Of several taps the last one on a place counts: nobody waits for the pages between.
        var place = _tapsBeforePlaceDrawn
            .Select(tap => PlaceAt(tap.Pressed) is { } button && button == PlaceAt(tap.Released) ? button : null)
            .LastOrDefault(button => button is not null);
        _tapsBeforePlaceDrawn.Clear();
        place?.Command?.Execute(place.CommandParameter);
    }

    private Button? PlaceAt(Point point) =>
        (this.InputHitTest(point) as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is { } button
        && button.FindAncestorOfType<PlacesBarView>() is not null ? button : null;
}
