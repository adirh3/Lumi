using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.UI;
using StrataTheme.Animation;

namespace Lumi.Views.Controls;

/// <summary>
/// Where a new chat starts, on the composer it configures: the setups the user kept, by their names, then the places Lumi
/// learned they start in, each one click. The draft's own is lit; without one the row shows where the draft starts,
/// dashed, with a pin to keep it. It is never wider than the composer: what doesn't fit gathers into the stack, whose
/// shelf unfolds above the row. A right-click on a setup, or its ⋯, opens its card, and + opens that card for a new one.
/// Once the chat starts, the row folds into the composer.
/// </summary>
public partial class LaunchpadSetups : StackPanel
{
    public static readonly StyledProperty<ILaunchpadSetups?> LaunchpadProperty =
        AvaloniaProperty.Register<LaunchpadSetups, ILaunchpadSetups?>(nameof(Launchpad));

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<LaunchpadSetups, bool>(nameof(IsActive));

    // A capsule's chrome around its name (Styles/LaunchpadSetups.axaml): its host's margins (4 + 4), rim (1 + 1), padding
    // (5 + 15), badge (28) and the name's margin (9); a tell's icon (12 + 5) and text margin (6); the divider (1 + 4 + 4);
    // the new starter button (38 + 4 + 4); the stack's rim, padding and count margin (1 + 5 + 13 + 1 + 14), its margins
    // (4 + 4) and its badges, each 16 wide once overlapped.
    private const double Chrome = 67;
    private const double NameMax = 150;
    private const double TellIcon = 17;
    private const double TellGap = 6;
    private const double TellMax = 140;
    private const double Divider = 9;
    private const double NewStarterButton = 46;
    private const double StackChrome = 42;
    private const double StackBadge = 16;

    private readonly Control _row;
    private readonly ItemsControl _tiles;
    private readonly Control _draftChip;
    private readonly Button _stack;
    private readonly Button _newStarter;
    private readonly Popup _shelf;
    private readonly Control _shelfRoot;
    private readonly ItemsControl _shelfTiles;
    private readonly LaunchpadStarterCard _card;
    private readonly PopupFlyoutBase _cardFlyout;
    private ILaunchpadSetups? _followed;
    private bool _isAttached;
    private bool _isFitQueued;

    /// <summary>A setup's open card moves to another setup, which mustn't let go of what the card shows.</summary>
    private bool _isCardMoving;

    public LaunchpadSetups()
    {
        AvaloniaXamlLoader.Load(this);
        _row = this.FindControl<Control>("LaunchpadSetupRow")!;
        _tiles = this.FindControl<ItemsControl>("LaunchpadSetupTiles")!;
        _draftChip = this.FindControl<Control>("LaunchpadDraftChip")!;
        _stack = this.FindControl<Button>("LaunchpadStackButton")!;
        _newStarter = this.FindControl<Button>("LaunchpadNewStarterButton")!;
        _shelf = this.FindControl<Popup>("LaunchpadShelf")!;
        _shelfRoot = this.FindControl<Control>("LaunchpadShelfRoot")!;
        _shelfTiles = this.FindControl<ItemsControl>("LaunchpadShelfTiles")!;
        _card = this.FindControl<LaunchpadStarterCard>("LaunchpadStarterCard")!;
        _cardFlyout = (PopupFlyoutBase)FlyoutBase.GetAttachedFlyout(_row)!;

        // It is as wide as the composer: a new width fits the setups again.
        SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
                QueueFit();
        };

        // A right-click (or the context key) on a setup opens its card, as its ⋯ does.
        _row.AddHandler(ContextRequestedEvent, OnSetupContextRequested);
        _shelfTiles.AddHandler(ContextRequestedEvent, OnSetupContextRequested);

        // The name typed in the card is kept as it closes; the card lets go of its setup once closed. A new one's card
        // opens on its name, to type it first.
        _cardFlyout.Opened += (_, _) =>
        {
            if (_followed?.Editor.IsNew == true)
                Dispatcher.UIThread.Post(() => _card.FocusName(selectAll: false), DispatcherPriority.Loaded);
        };
        _cardFlyout.Closing += (_, _) => _followed?.Editor.CommitNameCommand.Execute(null);
        _cardFlyout.Closed += (_, _) =>
        {
            if (!_isCardMoving)
                _followed?.Editor.Close();
        };
        _shelf.Opened += (_, _) => UnfoldShelf();
        _shelf.Closed += (_, _) => _stack.Classes.Set("open", false);
    }

    protected override Type StyleKeyOverride => typeof(StackPanel);

    public ILaunchpadSetups? Launchpad
    {
        get => GetValue(LaunchpadProperty);
        set => SetValue(LaunchpadProperty, value);
    }

    /// <summary>A new chat is what shows. Otherwise the row folds, and follows nothing.</summary>
    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != LaunchpadProperty && change.Property != IsActiveProperty)
            return;

        Classes.Set("active", IsActive);
        Follow();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        Follow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        Follow();
    }

    private void Follow()
    {
        var launchpad = IsActive && _isAttached ? Launchpad : null;
        if (ReferenceEquals(launchpad, _followed))
            return;

        if (_followed is { } old)
        {
            CloseShelf();
            LaunchpadPopup.Close(_card);
            old.EditorRequested -= OnEditorRequested;
            old.PropertyChanged -= OnLaunchpadChanged;
            old.RowChanged -= QueueFit;
            if (old.Setups is INotifyCollectionChanged oldSetups)
                oldSetups.CollectionChanged -= OnSetupsChanged;
            old.Editor.PropertyChanged -= OnEditorChanged;
        }

        _followed = launchpad;
        if (launchpad is null)
            return;

        launchpad.EditorRequested += OnEditorRequested;
        launchpad.PropertyChanged += OnLaunchpadChanged;
        launchpad.RowChanged += QueueFit;
        if (launchpad.Setups is INotifyCollectionChanged setups)
            setups.CollectionChanged += OnSetupsChanged;
        launchpad.Editor.PropertyChanged += OnEditorChanged;
        QueueFit();
        Dispatcher.UIThread.Post(SettleIn, DispatcherPriority.Loaded);
    }

    /// <summary>The row settles onto the composer, after what the new chat offers has begun to rise.</summary>
    private void SettleIn()
    {
        if (_followed is not null && !UIMotion.GetIsOff(this))
            SlideFadeEntrance.Play(_row, offsetY: 6, duration: TimeSpan.FromMilliseconds(300), delay: TimeSpan.FromMilliseconds(120));
    }

    // ── Which setups the row shows ──

    private void OnLaunchpadChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The draft's setup may take a learned one's place on the row, and its dashed chip takes room of its own.
        if (e.PropertyName is nameof(ILaunchpadSetups.ActiveSetup) or nameof(ILaunchpadSetups.HasUnsavedDraft)
            or nameof(ILaunchpadSetups.DraftPlace))
        {
            QueueFit();
        }
    }

    private void OnSetupsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueFit();

    private void QueueFit()
    {
        if (_isFitQueued || _followed is null)
            return;

        _isFitQueued = true;
        Dispatcher.UIThread.Post(Fit, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Shows as many setups as fit the composer's width, in order, and the draft's always; the rest gather into the stack.
    /// Widths come from each one's words, so one hidden in the stack is measured too.
    /// </summary>
    private void Fit()
    {
        _isFitQueued = false;
        if (_followed is not { } launchpad || Bounds.Width <= 0)
            return;

        var setups = launchpad.Setups;
        var widths = new double[setups.Count];
        var kept = new bool[setups.Count];
        var lit = -1;
        for (var index = 0; index < setups.Count; index++)
        {
            widths[index] = Measure(setups[index]);
            kept[index] = setups[index].IsKept;
            if (ReferenceEquals(setups[index], launchpad.ActiveSetup))
                lit = index;
        }

        var draft = launchpad.HasUnsavedDraft
            ? _draftChip.DesiredSize.Width + _draftChip.Margin.Left + _draftChip.Margin.Right
            : 0;
        launchpad.ApplyRowFit(LaunchpadRow.Fit(
            widths, kept, Bounds.Width, draft, NewStarterButton, StackWidth(setups.Count), Divider, lit));
    }

    private double Measure(ILaunchpadSetup setup)
    {
        var width = Chrome + Math.Min(NameMax, MeasureText(setup.Title, 13, FontWeight.SemiBold));
        if (setup.TellsWorktree)
            width += TellIcon;
        if (setup.HasTellText)
            width += TellGap + Math.Min(TellMax, MeasureText(setup.TellText, 12, FontWeight.Normal));
        return width;
    }

    /// <summary>The stack's width at most: three badges and the count of every setup.</summary>
    private double StackWidth(int count)
        => StackChrome + StackBadge * Math.Min(3, count) + MeasureText("+" + count, 12.5, FontWeight.SemiBold);

    private double MeasureText(string text, double size, FontWeight weight)
    {
        using var layout = new TextLayout(text, new Typeface(TextElement.GetFontFamily(this), FontStyle.Normal, weight), size, null);
        return Math.Ceiling(layout.WidthIncludingTrailingWhitespace);
    }

    // ── The stack's shelf ──

    private void OnStackClick(object? sender, RoutedEventArgs e)
    {
        if (_followed is not { } launchpad)
            return;

        if (_shelf.IsOpen)
        {
            _shelf.IsOpen = false;
            return;
        }

        launchpad.OpenShelf();
        if (Bounds.Width > 0)
            _shelfRoot.MaxWidth = Bounds.Width;
        _stack.Classes.Set("open", true);
        _shelf.IsOpen = true;
    }

    /// <summary>The setups fold out of the stack, the nearest first.</summary>
    private void UnfoldShelf()
    {
        if (UIMotion.GetIsOff(this))
            return;

        Dispatcher.UIThread.Post(() =>
        {
            var delay = 0;
            foreach (var tile in _shelfTiles.GetRealizedContainers())
            {
                SlideFadeEntrance.Play(tile, offsetY: 8, duration: TimeSpan.FromMilliseconds(220),
                    delay: TimeSpan.FromMilliseconds(delay));
                delay += 22;
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Picking one on the shelf folds it back.</summary>
    private void OnShelfSetupClick(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(CloseShelf, DispatcherPriority.Background);

    /// <summary>The shelf's + opens the new one's card where the stack is.</summary>
    private void OnShelfNewStarterClick(object? sender, RoutedEventArgs e)
    {
        CloseShelf();
        Dispatcher.UIThread.Post(() => OpenNewStarterCard(_stack), DispatcherPriority.Background);
    }

    private void CloseShelf()
    {
        if (_shelf.IsOpen)
            _shelf.IsOpen = false;
    }

    // ── A setup's card ──

    private void OnSetupContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as StyledElement)?.DataContext is ILaunchpadSetup setup && _followed?.Setups.Contains(setup) == true)
        {
            e.Handled = true;
            setup.EditCommand.Execute(null);
        }
    }

    /// <summary>
    /// Opens a setup's card above it. The card hangs from the row, which outlives the setup's capsule (keeping or renaming
    /// one rebuilds the row), at the capsule's place, or the stack's for one on its shelf.
    /// </summary>
    private void OnEditorRequested(ILaunchpadSetup setup)
    {
        CloseShelf();
        var anchor = setup.IsInRow && _tiles.ContainerFromItem(setup) is Control container
            ? container.GetVisualDescendants().OfType<Panel>().FirstOrDefault(static host => host.Classes.Contains("launchpad-setup-host"))
              ?? container
            : _stack;
        // The card's glass keeps a 16px margin for its shadow; its rim lines up with the capsule's.
        ShowCard(PlacementMode.TopEdgeAlignedLeft, (anchor.TranslatePoint(default, _row)?.X ?? 0) - 16);
    }

    /// <summary>The + opens the new one's card above the row's end, its rim in line with the +.</summary>
    private void OnNewStarterClick(object? sender, RoutedEventArgs e) => OpenNewStarterCard(_newStarter);

    /// <summary>Opens the card filled from the draft, right-aligned with <paramref name="anchor"/> at the row's end.</summary>
    private void OpenNewStarterCard(Control anchor)
    {
        if (_followed is not { } launchpad)
            return;

        CloseShelf();
        launchpad.OpenNewStarterCommand.Execute(null);
        var right = anchor.IsEffectivelyVisible && anchor.TranslatePoint(new Point(anchor.Bounds.Width, 0), _row) is { } end
            ? end.X
            : _row.Bounds.Width;
        ShowCard(PlacementMode.TopEdgeAlignedRight, right - _row.Bounds.Width + 16);
    }

    /// <summary>Shows the card from the row, moving it if it is open for another setup.</summary>
    private void ShowCard(PlacementMode placement, double horizontalOffset)
    {
        _cardFlyout.Placement = placement;
        _cardFlyout.HorizontalOffset = horizontalOffset;
        if (_cardFlyout.IsOpen)
        {
            _isCardMoving = true;
            try
            {
                _cardFlyout.Hide();
            }
            finally
            {
                _isCardMoving = false;
            }
        }

        FlyoutBase.ShowAttachedFlyout(_row);
    }

    /// <summary>The card closes once its setup is gone: removed, no longer suggested, or a new one added.</summary>
    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ILaunchpadEditor.IsOpen) && _followed is { Editor.IsOpen: false })
            LaunchpadPopup.Close(_card);
    }
}
