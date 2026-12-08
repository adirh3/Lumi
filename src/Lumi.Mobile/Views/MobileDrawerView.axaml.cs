using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Behaviors;
using Lumi.Mobile.ViewModels;

namespace Lumi.Mobile.Views;

public partial class MobileDrawerView : UserControl
{
    // A pointer resting this long on a chat means to open it; one sweeping across the list does not.
    private static readonly TimeSpan OpenIntentDelay = TimeSpan.FromMilliseconds(80);

    private readonly DispatcherTimer _openIntent;
    private Guid _pointedChatId;

    public MobileDrawerView()
    {
        InitializeComponent();
        _openIntent = new DispatcherTimer { Interval = OpenIntentDelay };
        _openIntent.Tick += OnOpenIntent;
        // Tunnelling and handled too: the row's button takes the press before it would bubble here.
        AddHandler(PointerMovedEvent, OnPointerMovedOverChats, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnPointerPressedOverChats, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    /// <summary>
    /// With recent chats kept ready, a mouse or pen resting on a chat, or pressing it, has the chat read ahead of
    /// the click that opens it. A finger is left alone: its press may only start a scroll.
    /// </summary>
    private void OnPointerMovedOverChats(object? sender, PointerEventArgs e)
    {
        var chatId = e.Pointer.Type == PointerType.Touch ? Guid.Empty : FindChatRow(e.Source)?.Id ?? Guid.Empty;
        if (chatId == _pointedChatId)
            return;

        _pointedChatId = chatId;
        _openIntent.Stop();
        if (chatId != Guid.Empty)
            _openIntent.Start();
    }

    private void OnPointerPressedOverChats(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            && FindChatRow(e.Source) is { } chat)
        {
            _openIntent.Stop();
            ReadChatAhead(chat.Id);
        }
    }

    private void OnOpenIntent(object? sender, EventArgs e)
    {
        _openIntent.Stop();
        ReadChatAhead(_pointedChatId);
    }

    private void ReadChatAhead(Guid chatId)
    {
        if (chatId != Guid.Empty && DataContext is MobileShellViewModel shell)
            _ = shell.ReadChatAhead(chatId, intent: true);
    }

    private ChatListItemViewModel? FindChatRow(object? source)
    {
        for (var visual = source as Visual; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            if (visual is Button { DataContext: ChatListItemViewModel chat } row && row.Classes.Contains("drawer-conversation"))
                return chat;
        }

        return null;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointedChatId = Guid.Empty;
        _openIntent.Stop();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _pointedChatId = Guid.Empty;
        _openIntent.Stop();
    }

    /// <summary>
    /// Long-press a chat row to open its action sheet. This is the touch equivalent of the
    /// right-click menu the row used to carry: a phone has no secondary button, so holding is the
    /// only gesture that can mean "tell me more about this thing" without stealing the plain tap.
    /// </summary>
    private void OnChatRowHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started
            || sender is not Control control
            || TouchScrollClickGuard.WasDragged(control))
        {
            return;
        }

        if (control.DataContext is not ChatListItemViewModel chat)
            return;

        if (DataContext is MobileShellViewModel shell)
        {
            TouchScrollClickGuard.ConsumeHold(control);
            shell.OpenChatActionsCommand.Execute(chat);
        }

        e.Handled = true;
    }

    private void OnChatRowKeyDown(object? sender, KeyEventArgs e)
    {
        if ((e.Key == Key.Apps || e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift)
            && sender is Control { DataContext: ChatListItemViewModel chat }
            && DataContext is MobileShellViewModel shell)
        {
            shell.OpenChatActionsCommand.Execute(chat);
            e.Handled = true;
        }
    }

    /// <summary>
    /// A mouse or trackpad on a tablet asks for the same actions with a secondary click. Long press
    /// stays the touch gesture; this only adds the pointer's own way of asking.
    /// </summary>
    private void OnChatRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control { DataContext: ChatListItemViewModel chat }
            && DataContext is MobileShellViewModel { IsChatActionsOpen: false } shell)
        {
            shell.OpenChatActionsCommand.Execute(chat);
        }

        e.Handled = true;
    }
}
