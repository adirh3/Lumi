using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lumi.UI;
using StrataTheme.Animation;

namespace Lumi.Views.Controls;

/// <summary>
/// The card with what narrows a list of chats (<see cref="ChatFilterPanel"/>). Its opener opens it with a click, or in one
/// stroke: pressed and slid onto a choice, the choice is made as the press ends.
/// </summary>
public sealed partial class ChatFilterShelf : SidebarCard
{
    public const double WidestShelf = 536;

    private Button _opener = null!;
    private IPointer? _pointer;
    private Point _press;
    private bool _isSliding;
    private ChatFilterOption? _previewed;

    public ChatFilterShelf()
    {
        AvaloniaXamlLoader.Load(this);
        Choices.Done += () => SetOpen(false);
        // While a press slides, it keeps the card open wherever the focus goes.
        Dismissed += () =>
        {
            if (_pointer is null)
                SetOpen(false);
        };
    }

    public ChatFilterPanel Choices => this.GetControl<ChatFilterPanel>("ChatFilterChoices");

    public IChatFilter? Filter
    {
        get => Choices.Filter;
        set
        {
            if (Filter == value)
                return;
            SetOpen(false);
            Choices.Filter = value;
        }
    }

    public bool IsOpen => Choices.IsLive;

    /// <summary>It is about to show, so its holder puts it in place.</summary>
    public event Action? Opening;

    /// <summary>It showed, or went away.</summary>
    public event Action? OpenChanged;

    /// <summary>The choice under a press that slides over the card, then none.</summary>
    public event Action<ChatFilterOption?>? Previewing;

    protected override Control ReturnsFocusTo => _opener;

    /// <param name="around">What belongs to the opener. Turning to it leaves the card open.</param>
    public void OpenWith(Button opener, Control around)
    {
        _opener = opener;
        Trigger = around;
        opener.Click += (_, e) =>
        {
            SetOpen(!IsOpen);
            e.Handled = true;
        };
        opener.AddHandler(PointerPressedEvent, OnOpenerPressed, RoutingStrategies.Tunnel);
        // Once pressed, the stroke is the card's, though a phone's shell takes a release after a drag for a scroll.
        opener.AddHandler(PointerMovedEvent, OnOpenerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        opener.AddHandler(PointerReleasedEvent, OnOpenerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        opener.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.Pointer, _pointer))
                SetOpen(false);
        };
    }

    public void SetOpen(bool open)
    {
        if (IsOpen == open || Filter is null)
            return;

        if (!open)
        {
            ReleasePointer();
            Preview(null);
            Choices.IsLive = false;
            Close();
            Choices.Release();
            OpenChanged?.Invoke();
            return;
        }

        Opening?.Invoke();
        Choices.IsLive = true;
        OpenChanged?.Invoke();
        Open(animate: !UIMotion.GetIsOff(this));
        if (_pointer is null)
            FocusSearch();
    }

    private void FocusSearch() => Dispatcher.UIThread.Post(() =>
    {
        if (IsOpen && _pointer is null)
            Choices.FocusSearch();
    }, DispatcherPriority.Input);

    // ── One stroke: press the opener, slide onto a choice, let go ───────────

    private void OnOpenerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer is not null || e.GetCurrentPoint(_opener).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        e.Handled = true;
        if (IsOpen)
        {
            SetOpen(false);
            return;
        }
        _pointer = e.Pointer;
        _press = e.GetPosition(_opener);
        e.Pointer.Capture(_opener);
        SetOpen(true);
    }

    private void OnOpenerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pointer)
            return;
        if (!_isSliding)
        {
            var delta = e.GetPosition(_opener) - _press;
            if (delta.X * delta.X + delta.Y * delta.Y < 36)
                return;
            _isSliding = Choices.HoldsStill = true;
        }
        var option = Choices.OptionUnder(e);
        if (option is null && Choices.IsOverChoices(e))
            return;
        if (Equals(option, _previewed))
            return;
        if (_previewed is null)
            SlideFadeEntrance.StopComposited(this);
        Choices.Highlight(option);
        Preview(option);
    }

    private void OnOpenerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer)
            return;
        e.Handled = true;
        var option = Choices.OptionUnder(e);
        var slid = _isSliding;
        ReleasePointer();
        // At high zoom the shelf can cover its opener. A plain click still just opens it.
        if (slid && option is not null)
            Choices.Choose(option, isLast: true);
        else if (slid)
            SetOpen(false);
        else
            FocusSearch();
    }
    private void ReleasePointer()
    {
        var pointer = _pointer;
        _pointer = null;
        _isSliding = false;
        if (pointer?.Captured == _opener)
            pointer.Capture(null);
    }

    private void Preview(ChatFilterOption? option)
    {
        if (Equals(_previewed, option))
            return;
        _previewed = option;
        Previewing?.Invoke(option);
    }
}