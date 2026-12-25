using System.Collections;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.VisualTree;
using Lumi.Mobile.Behaviors;
using Lumi.Mobile.ViewModels;
using Lumi.UI;

namespace Lumi.Mobile.Views;

public partial class MobileDrawerView : UserControl
{
    public MobileDrawerView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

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

        if (control.DataContext is not ChatListItemViewModel chat
            // A mouse in a desktop window has the menu for it.
            || e.PointerType == PointerType.Mouse && DataContext is MobileShellViewModel { IsDesktopHub: true })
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
        if (sender is not Control { DataContext: ChatListItemViewModel chat } row || DataContext is not MobileShellViewModel shell)
            return;

        if (e.Key == Key.Apps || e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift)
        {
            ShowActions(row, shell, chat);
            e.Handled = true;
        }
        else if (shell.IsDesktopHub && !chat.IsCompanion && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = WalkList(shell.ChatList, chat, e.Key);
        }
    }

    /// <summary>
    /// A mouse or trackpad asks for the same actions with a secondary click. Long press stays the touch gesture; this
    /// only adds the pointer's own way of asking.
    /// </summary>
    private void OnChatRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control { DataContext: ChatListItemViewModel chat } row
            && DataContext is MobileShellViewModel { IsChatActionsOpen: false } shell)
        {
            ShowActions(row, shell, chat, e.TryGetPosition(row, out var at) ? at : null);
        }

        e.Handled = true;
    }

    /// <summary>In a desktop window a chat has the menu the window's own chats have; elsewhere, the sheet.</summary>
    /// <param name="at">Where the pointer asked for it, in the row. Null from the keyboard: it opens under the row.</param>
    private void ShowActions(Control row, MobileShellViewModel shell, ChatListItemViewModel chat, Point? at = null)
    {
        if (!shell.IsDesktopHub || chat.IsCompanion)
        {
            shell.OpenChatActionsCommand.Execute(chat);
            return;
        }

        var menu = new ContextMenu();
        if (at is { } point)
        {
            menu.Placement = PlacementMode.AnchorAndGravity;
            menu.PlacementRect = new Rect(point, new Size(1, 1));
            menu.PlacementAnchor = PopupAnchor.TopLeft;
            menu.PlacementGravity = PopupGravity.BottomRight;
        }

        if (!chat.IsSubChat)
            Add(chat.IsPinned ? "Menu_Unpin" : "Menu_Pin", chat.IsPinned ? "Icon.PinOff" : "Icon.Pin", shell.TogglePinCommand);
        if (shell.SupportsChatReadState)
        {
            if (chat.HasUnreadMessages)
                Add("Menu_MarkAsRead", "Icon.MailOpen", shell.ToggleReadStateCommand);
            else
                Add("Menu_MarkAsUnread", "Icon.MailClosed", shell.ToggleReadStateCommand);
        }
        Add("Menu_Rename", "Icon.Rename", shell.RenameChatCommand);
        if (shell.SupportsSubChats)
        {
            Add("Menu_NewSubChat", "Icon.SubChat", shell.StartSubChatCommand);
            if (chat.IsSubChat)
                Add("Menu_MoveToTopLevel", "Icon.MoveUpLeft", shell.PromoteChatCommand);
        }
        menu.Items.Add(new Separator());
        Add("Menu_Delete", "Icon.Trash", shell.DeleteChatCommand);
        menu.Open(row);

        void Add(string word, string icon, ICommand command) => menu.Items.Add(new MenuItem
        {
            Header = UIText.Lookup(word),
            Icon = new PathIcon { Data = this.FindResource(icon) as Geometry, Width = 14, Height = 14 },
            Command = command,
            CommandParameter = chat,
            IsEnabled = shell.IsConnected
        });
    }

    /// <summary>
    /// The keys of the window's own list: the arrows, Home and End walk it, and as in a tree → unfolds a parent's
    /// sub-chats and ← folds them, or goes from a sub-chat to its parent.
    /// </summary>
    private bool WalkList(ChatListViewModel list, ChatListItemViewModel from, Key key)
    {
        var rows = list.Rows;
        var index = ((IList)rows).IndexOf(from);
        if (index < 0)
            return false;

        if (key is Key.Left or Key.Right)
        {
            var unfold = (key == Key.Right) != (FlowDirection == FlowDirection.RightToLeft);
            if (from.HasSubChats)
            {
                if (from.IsSubChatsExpanded != unfold)
                    list.ToggleSubChatsCommand.Execute(from);
            }
            else if (!unfold && from.IsNested)
            {
                FocusRow(Find(index, -1, row => row.Id == from.ParentChatId));
            }

            return true;
        }

        int? target = key switch
        {
            Key.Up => Find(index - 1, -1),
            Key.Down => Find(index + 1, 1),
            Key.Home => Find(0, 1),
            Key.End => Find(rows.Count - 1, -1),
            _ => null
        };
        FocusRow(target ?? -1);
        return target is not null;

        int Find(int start, int step, Func<ChatListItemViewModel, bool>? match = null)
        {
            for (var i = start; i >= 0 && i < rows.Count; i += step)
            {
                if (rows[i] is ChatListItemViewModel row && match?.Invoke(row) != false)
                    return i;
            }

            return -1;
        }
    }

    private void FocusRow(int index)
    {
        if (index < 0 || this.FindControl<ItemsControl>("DrawerChatGroups") is not { } list)
            return;

        list.ScrollIntoView(index);
        list.ContainerFromIndex(index)?.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(static button => button.Classes.Contains("chat-row"))?.Focus(NavigationMethod.Tab);
    }
}