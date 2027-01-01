using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Lumi.Mobile.Behaviors;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Views;

public partial class LiveBrowserView : UserControl
{
    private readonly Dictionary<IPointer, Point> _contacts = [];
    private readonly MatrixTransform _transform = new();
    private LiveBrowserViewModel? _browser;
    private IDisposable? _resize, _hold, _scroll, _mouseMove;
    private Point _start, _last;
    private Vector _pan, _wheel;
    private double _zoom = 1;
    private int _pressEpoch;
    private bool _moved, _dragging, _pinching;

    public LiveBrowserView() : this(null) { }

    internal LiveBrowserView(Control? desktopChrome)
    {
        InitializeComponent();
        if (desktopChrome is not null)
        {
            DesktopBrowserChrome.Child = desktopChrome;
            BrowserViewport.KeyDown += PageKeyDown;
            BrowserViewport.TextInput += PageTextInput;
        }
        BrowserImageTransform.RenderTransform = _transform;
        BrowserViewport.SizeChanged += (_, _) => QueueResize();
        BrowserViewport.PointerPressed += Press;
        BrowserViewport.PointerMoved += Move;
        BrowserViewport.PointerReleased += Release;
        BrowserViewport.PointerCaptureLost += (_, e) => CancelContact(e.Pointer);
        BrowserViewport.PointerWheelChanged += Wheel;
        DataContextChanged += (_, _) => Attach(DataContext as LiveBrowserViewModel);
        DetachedFromVisualTree += (_, _) => Attach(null);
    }

    private void Attach(LiveBrowserViewModel? next)
    {
        if (_browser is not null)
            _browser.PropertyChanged -= OnBrowserChanged;
        _resize?.Dispose();
        _scroll?.Dispose();
        _hold?.Dispose();
        CancelMouseMove();
        _browser = next;
        if (_browser is not null)
        {
            _browser.PropertyChanged += OnBrowserChanged;
            QueueResize();
        }
    }

    private void OnBrowserChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_browser is not { } browser)
            return;
        if (args.PropertyName == nameof(browser.Picking))
            BrowserSelection.IsVisible = false;
        if (args.PropertyName == nameof(browser.State) && _pressEpoch != browser.State.Epoch)
        {
            _hold?.Dispose();
            _scroll?.Dispose();
            CancelMouseMove();
            _scroll = null;
            _wheel = default;
            _contacts.Clear();
            _pinching = _dragging = false;
            _pressEpoch = browser.State.Epoch;
            SetZoom(1, default);
        }
        if (args.PropertyName == nameof(browser.KeyboardOpen) ||
            args.PropertyName == nameof(browser.State) && browser.KeyboardOpen &&
            browser.State.Editor is "text" or "password" &&
            (BrowserInput.PasswordChar != '\0') != (browser.State.Editor == "password"))
        {
            BrowserInput.Text = "";
            if (browser.KeyboardOpen)
            {
                var sensitive = browser.State.Editor == "password";
                BrowserInput.PasswordChar = sensitive ? '●' : '\0';
                TextInputOptions.SetIsSensitive(BrowserInput, sensitive);
                FocusAfterLayout(BrowserInput);
            }
            else
                NativeTextInputOverlay.Blur(BrowserInput);
        }
        if (args.PropertyName == nameof(browser.AddressOpen) && browser.AddressOpen)
        {
            if (browser.ShowsLikePc)
                Dispatcher.UIThread.Post(() =>
                {
                    if (DesktopBrowserAddress.IsEffectivelyVisible && DesktopBrowserAddress.Focus())
                        DesktopBrowserAddress.SelectAll();
                }, DispatcherPriority.Loaded);
            else
                FocusAfterLayout(BrowserAddressInput);
        }
        if (args.PropertyName == nameof(browser.DateOpen) && browser.DateOpen && browser.State.Date is { } date)
        {
            var min = date.Minimum?.ToDateTime(TimeOnly.MinValue);
            var max = date.Maximum?.ToDateTime(TimeOnly.MinValue);
            var selected = date.Value?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Today;
            if (selected < min) selected = min.Value;
            if (selected > max) selected = max.Value;
            BrowserDateHost.Content = new Avalonia.Controls.Calendar
            {
                DisplayDateStart = min, DisplayDateEnd = max, DisplayDate = selected, SelectedDate = selected
            };
        }
    }

    private static void FocusAfterLayout(TextBox input) => Dispatcher.UIThread.Post(() =>
    {
        if (input.IsEffectivelyVisible && !NativeTextInputOverlay.TryFocus(input))
            input.Focus();
    }, DispatcherPriority.Loaded);

    private void QueueResize()
    {
        _resize?.Dispose();
        _resize = DispatcherTimer.RunOnce(() =>
        {
            var size = BrowserViewport.Bounds.Size;
            _browser?.Resize((int)Math.Round(size.Width), (int)Math.Round(size.Height));
        }, TimeSpan.FromMilliseconds(120));
    }

    // Fit the image, not the pane: taps in letterboxing must never reach the page. The page keeps
    // physical left-to-right coordinates even when the browser controls read right-to-left.
    internal static Rect DisplayBounds(Size pane, Size content, double zoom, Vector pan)
    {
        if (content.Width <= 0 || content.Height <= 0 || pane.Width <= 0 || pane.Height <= 0)
            return default;
        var scale = Math.Min(pane.Width / content.Width, pane.Height / content.Height) * zoom;
        var size = content * scale;
        return new Rect((pane.Width - size.Width) / 2 + pan.X, (pane.Height - size.Height) / 2 + pan.Y,
            size.Width, size.Height);
    }

    private Rect PageBounds => DisplayBounds(BrowserViewport.Bounds.Size, _browser?.Picture?.Size ?? default, _zoom, _pan);
    private Rect Selection(Point end)
    {
        // Clip the endpoint, not the rectangle: a zero-area tap must keep its position.
        var visible = PageBounds.Intersect(new Rect(BrowserViewport.Bounds.Size));
        var clipped = new Point(Math.Clamp(end.X, visible.Left, visible.Right),
            Math.Clamp(end.Y, visible.Top, visible.Bottom));
        return new Rect(_start, clipped).Normalize();
    }

    private void SendPoint(string action, Point point, Vector delta = default)
    {
        var page = PageBounds;
        if (page.Width <= 0 || page.Height <= 0 || action is "tap" or "down" && !page.Contains(point))
            return;
        _browser?.Pointer(action, Math.Clamp((point.X - page.X) / page.Width, 0, 1),
            Math.Clamp((point.Y - page.Y) / page.Height, 0, 1), delta.X / page.Width, delta.Y / page.Height);
    }

    private void SetZoom(double zoom, Point anchor)
    {
        var center = new Point(BrowserViewport.Bounds.Width / 2, BrowserViewport.Bounds.Height / 2);
        var ratio = Math.Clamp(zoom, 1, 5) / _zoom;
        _zoom *= ratio;
        _pan = _pan * ratio + (anchor - center) * (1 - ratio);
        var page = PageBounds;
        var x = Math.Max(0, page.Width / 2 - center.X);
        var y = Math.Max(0, page.Height / 2 - center.Y);
        _pan = new Vector(Math.Clamp(_pan.X, -x, x), Math.Clamp(_pan.Y, -y, y));
        _transform.Matrix = Matrix.CreateScale(_zoom, _zoom) *
            Matrix.CreateTranslation(center.X * (1 - _zoom) + _pan.X, center.Y * (1 - _zoom) + _pan.Y);
    }

    private void ZoomClick(object? sender, RoutedEventArgs args) =>
        SetZoom(_zoom > 1 ? 1 : 2, new Point(BrowserViewport.Bounds.Width / 2, BrowserViewport.Bounds.Height / 2));

    private void Press(object? sender, PointerPressedEventArgs e)
    {
        if (_browser is not { HasPicture: true } browser || _contacts.Count >= 2)
            return;
        var mouse = browser.ShowsLikePc && e.Pointer.Type == PointerType.Mouse;
        if (mouse && !e.GetCurrentPoint(BrowserViewport).Properties.IsLeftButtonPressed)
            return;
        var point = e.GetPosition(BrowserViewport);
        if (_contacts.Count == 0 && !PageBounds.Contains(point))
            return;
        CancelMouseMove();
        if (browser.ShowsLikePc)
            BrowserViewport.Focus();
        e.Handled = true;
        e.Pointer.Capture(BrowserViewport);
        _contacts[e.Pointer] = point;
        _hold?.Dispose();
        if (_contacts.Count == 2)
        {
            if (_dragging)
                SendPoint("up", _last);
            _pinching = true;
            _dragging = false;
            return;
        }
        _start = _last = point;
        _moved = _pinching = _dragging = false;
        _pressEpoch = browser.State.Epoch;
        if (!mouse && browser.CanInteract && !browser.Picking)
        {
            _hold = DispatcherTimer.RunOnce(() =>
            {
                if (_contacts.Count == 1 && !_moved && browser.CanInteract && _pressEpoch == browser.State.Epoch)
                {
                    _dragging = true;
                    SendPoint("down", _start);
                }
            }, TimeSpan.FromMilliseconds(420));
        }
    }

    private void Move(object? sender, PointerEventArgs e)
    {
        var point = e.GetPosition(BrowserViewport);
        var mouse = _browser is { ShowsLikePc: true, CanInteract: true, Picking: false } && e.Pointer.Type == PointerType.Mouse;
        if (!_contacts.TryGetValue(e.Pointer, out var previous))
        {
            if (mouse && PageBounds.Contains(point))
                QueueMouseMove(point);
            return;
        }
        e.Handled = true;
        _contacts[e.Pointer] = point;
        if (_contacts.Count == 2)
        {
            var other = _contacts.First(p => p.Key != e.Pointer).Value;
            var distance = ((Vector)(previous - other)).Length;
            if (distance > 2)
                SetZoom(_zoom * ((Vector)(point - other)).Length / distance, other + (point - other) * 0.5);
            return;
        }
        if (_pinching || !_moved && !_dragging && ((Vector)(point - _start)).Length < 6)
            return;
        _hold?.Dispose();
        _moved = true;
        if (_browser?.Picking == true)
        {
            var area = Selection(point);
            BrowserSelection.IsVisible = true;
            Canvas.SetLeft(BrowserSelection, area.X);
            Canvas.SetTop(BrowserSelection, area.Y);
            BrowserSelection.Width = area.Width;
            BrowserSelection.Height = area.Height;
        }
        else if (mouse && _zoom == 1)
        {
            if (!_dragging)
            {
                _dragging = true;
                SendPoint("down", _start);
            }
            QueueMouseMove(point);
        }
        else if (_dragging)
            SendPoint("move", point);
        else if (_zoom > 1)
        {
            _pan += point - _last;
            SetZoom(_zoom, point);
        }
        else
            Scroll(_last - point);
        _last = point;
    }

    // Keep just the newest position between reports. A fast mouse must not fill the input queue.
    private void QueueMouseMove(Point point)
    {
        _last = point;
        _mouseMove ??= DispatcherTimer.RunOnce(() =>
        {
            _mouseMove = null;
            SendPoint("move", _last);
        }, TimeSpan.FromMilliseconds(24), DispatcherPriority.Input);
    }

    private void CancelMouseMove()
    {
        _mouseMove?.Dispose();
        _mouseMove = null;
    }

    private void Release(object? sender, PointerReleasedEventArgs e)
    {
        if (!_contacts.ContainsKey(e.Pointer))
            return;
        e.Handled = true;
        var point = e.GetPosition(BrowserViewport);
        if (!_pinching && _browser is { Picking: true } browser && PageBounds is { Width: > 0, Height: > 0 } page)
        {
            var area = Selection(point);
            var x = Math.Clamp((area.X - page.X) / page.Width, 0, 1);
            var y = Math.Clamp((area.Y - page.Y) / page.Height, 0, 1);
            browser.Pointer("comment", x, y, Math.Min(1 - x, area.Width / page.Width), Math.Min(1 - y, area.Height / page.Height));
        }
        else if (!_pinching && !_moved && !_dragging && ((Vector)(point - _start)).Length < 6)
            SendPoint("tap", point);
        _last = point;
        CancelContact(e.Pointer);
        e.Pointer.Capture(null);
    }

    private void CancelContact(IPointer pointer)
    {
        if (!_contacts.Remove(pointer))
            return;
        _hold?.Dispose();
        if (_dragging && _mouseMove is not null)
            SendPoint("move", _last);
        CancelMouseMove();
        if (_dragging)
            SendPoint("up", _last);
        _dragging = false;
    }

    private void Wheel(object? sender, PointerWheelEventArgs e)
    {
        e.Handled = true;
        _start = e.GetPosition(BrowserViewport);
        if (e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
            SetZoom(_zoom * Math.Pow(1.15, e.Delta.Y), _start);
        else if (PageBounds.Contains(_start))
            Scroll(e.Delta * -84);
    }

    private void Scroll(Vector distance)
    {
        _wheel += distance;
        _scroll ??= DispatcherTimer.RunOnce(() =>
        {
            _scroll = null;
            SendPoint("scroll", _start, _wheel);
            _wheel = default;
        }, TimeSpan.FromMilliseconds(24), DispatcherPriority.Input);
    }

    private void KeyboardClick(object? sender, RoutedEventArgs e)
    {
        if (_browser is { } browser)
            browser.KeyboardOpen = true;
    }

    private void PageTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text is not { Length: > 0 } text || _browser is not { CanInteract: true, Picking: false } browser)
            return;
        e.Handled = true;
        browser.Insert(text);
    }

    private async void PageKeyDown(object? sender, KeyEventArgs e)
    {
        if (_browser is not { CanInteract: true, Picking: false } browser)
            return;
        if (e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
        {
            if (e.Key == Key.L)
            {
                e.Handled = true;
                browser.OpenAddressCommand.Execute(null);
            }
            else if (e.Key == Key.V && browser.State is { Editor: "text" or "password" } state
                && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                e.Handled = true;
                try
                {
                    // Only an explicit paste into a focused field. Never sync the two clipboards.
                    var text = await clipboard.TryGetTextAsync();
                    if (text is { Length: > 0 } && BrowserViewport.IsFocused && _browser == browser
                        && ReferenceEquals(browser.State, state) && !browser.Picking)
                        browser.Insert(text);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException
                    or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                {
                    System.Diagnostics.Trace.TraceWarning($"[Browser] Paste failed: {ex.GetType().Name}");
                }
            }
            return;
        }
        if (e.KeyModifiers != KeyModifiers.None)
            return;
        var key = e.Key switch
        {
            Key.Escape when !browser.AddressOpen && !browser.OptionsOpen && !browser.DateOpen => "Escape",
            Key.Enter => "Enter", Key.Back => "Backspace", Key.Tab => "Tab", Key.Delete => "Delete",
            Key.Left => "ArrowLeft", Key.Right => "ArrowRight", Key.Up => "ArrowUp", Key.Down => "ArrowDown",
            _ => null
        };
        if (key is not null)
        {
            e.Handled = true;
            browser.PressCommand.Execute(key);
        }
    }

    private void HideKeyboardClick(object? sender, RoutedEventArgs e)
    {
        if (_browser is { } browser)
            browser.KeyboardOpen = false;
    }

    private void EditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            InsertClick(sender, e);
        }
        else if (e.Key == Key.Back && string.IsNullOrEmpty(BrowserInput.Text))
            _browser?.PressCommand.Execute("Backspace");
    }

    private void InsertClick(object? sender, RoutedEventArgs e)
    {
        if (_browser is not { CanInteract: true } browser)
            return;
        if (BrowserInput.Text is { Length: > 0 } text)
        {
            browser.Insert(text);
            BrowserInput.Text = "";
        }
        else
            browser.PressCommand.Execute("Enter");
        FocusAfterLayout(BrowserInput);
    }

    private void BackspaceClick(object? sender, RoutedEventArgs e)
    {
        if (BrowserInput.Text is { Length: > 0 } text)
            BrowserInput.Text = text[..StringInfo.ParseCombiningCharacters(text)[^1]];
        else
            _browser?.PressCommand.Execute("Backspace");
    }

    private void AddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _browser is { ShowsLikePc: true })
        {
            e.Handled = true;
            CancelAddressClick(sender, e);
            return;
        }
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        _browser?.VisitCommand.Execute(null);
    }

    private void CancelAddressClick(object? sender, RoutedEventArgs e)
    {
        if (_browser is { } browser)
            browser.AddressOpen = false;
        BrowserViewport.Focus();
    }

    private async void CopyClick(object? sender, RoutedEventArgs e)
    {
        if (_browser is not { } browser)
            return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException();
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText(browser.DraftAddress));
            await clipboard.SetDataAsync(data);
            browser.AddressOpen = false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            browser.AddressError = Strings.Get("CopyMessageFailed");
        }
    }

    private void OptionSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_browser is { OptionsOpen: true } browser && sender is ListBox { SelectedIndex: >= 0 } list)
        {
            browser.ChooseOption(list.SelectedIndex);
            list.SelectedIndex = -1;
        }
    }

    private void DateChosen(object? sender, RoutedEventArgs e)
    {
        if (BrowserDateHost.Content is Avalonia.Controls.Calendar { SelectedDate: { } date })
            _browser?.ChooseDate(date);
    }

    private async void FileClick(object? sender, RoutedEventArgs e)
    {
        if (_browser is not { } browser || TopLevel.GetTopLevel(this) is not { } top)
            return;
        if (browser.State.FileField.HasValue)
        {
            await browser.PickFileAsync(async () => (await top.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions { Title = Strings.Get("FilesAndPhotos"), AllowMultiple = false })).FirstOrDefault());
            return;
        }
        await browser.SaveFileAsync(async (path, name) =>
        {
            if (MobilePlatformServices.ProducedFileOpener is { OpensBySaving: true } opener)
            {
                if (!await opener.TryOpenAsync(path, name, CancellationToken.None))
                    throw new IOException();
                return;
            }
            using var destination = await browser.ChooseFileAsync(() => top.StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions { Title = Strings.Get("SaveLumiFile"), SuggestedFileName = name }));
            if (destination is not null)
                await ProducedFileExport.CopyAndVerifyAsync(path, destination.OpenWriteAsync, destination.OpenReadAsync, CancellationToken.None);
        });
    }
}
