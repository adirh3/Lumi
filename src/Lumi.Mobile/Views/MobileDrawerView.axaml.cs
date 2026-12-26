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
using Lumi.Views.Controls;

namespace Lumi.Mobile.Views;

public partial class MobileDrawerView : UserControl
{
    public MobileDrawerView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    /// <summary>What a chat offers: a long press asks for it, a secondary click, or the keyboard's menu key.</summary>
    private void OnChatRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        // The list hears it for all its rows.
        var row = sender is ChatGroups ? (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) : sender as Control;
        if (row?.DataContext is ChatListItemViewModel chat && DataContext is MobileShellViewModel { IsChatActionsOpen: false } shell)
        {
            // Lifting the finger that held My Lumi's row doesn't open it.
            TouchScrollClickGuard.ConsumeHold(row);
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
}
