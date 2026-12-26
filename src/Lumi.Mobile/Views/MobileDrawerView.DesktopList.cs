using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using Lumi.UI;
using Lumi.Views.Controls;

namespace Lumi.Mobile.Views;

/// <summary>In a desktop window the chats are in the desktop's own list, and are another computer's.</summary>
public partial class MobileDrawerView : IChatListHost
{
    private ChatList? _list;
    private MobileShellViewModel? _computer;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(DataContext as MobileShellViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Follow(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            Follow(DataContext as MobileShellViewModel);
    }

    private void Follow(MobileShellViewModel? shell)
    {
        if (shell is { IsDesktopHub: false })
            shell = null;
        if (ReferenceEquals(shell, _computer))
            return;

        if (_computer is { } last && _list is { } list)
        {
            last.ChatList.PropertyChanged -= OnChatsChanged;
            last.ChatList.Rebuilt -= list.OnGroupsChanged;
            last.ChatList.TitleChanged -= list.TypeTitle;
            last.ChatList.SubChatsExpanded -= list.RevealSubChats;
            list.Stop();
        }

        _computer = shell;
        if (shell is null)
            return;

        list = _list ??= new ChatList(this.FindControl<ScrollViewer>("DrawerScroll")!, this);
        shell.ChatList.PropertyChanged += OnChatsChanged;
        shell.ChatList.Rebuilt += list.OnGroupsChanged;
        shell.ChatList.TitleChanged += list.TypeTitle;
        shell.ChatList.SubChatsExpanded += list.RevealSubChats;
        list.QueueSync();
    }

    private void OnChatsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatListViewModel.SelectedChatId))
            _list!.QueueSync();
        else if (e.PropertyName == nameof(ChatListViewModel.ProjectFilterId))
            _list!.ArmReveal();
    }

    /// <summary>A click on the chat that is open already goes back to it, where a page or the list itself lies over it.</summary>
    private void OnOpenChatTapped(object? sender, TappedEventArgs e)
    {
        if (_computer is { } shell && (!shell.IsChatPage || shell.IsNavigationOpen && !shell.HasDesktopSidebar)
            && e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is null
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: ChatListItemViewModel { IsSelected: true } chat })
        {
            shell.OpenListedChatCommand.Execute(chat);
        }
    }

    Guid? IChatListHost.OpenChatId => _computer?.ChatList.SelectedChatId is { } id && id != Guid.Empty ? id : null;

    bool IChatListHost.IsCovered => _computer is not { IsModalSheetPresented: false };

    void IChatListHost.Open(IChatRow chat) => _computer?.OpenListedChatCommand.Execute(chat);

    void IChatListHost.Enter(IChatRow chat)
    {
        if (_computer is not { } shell)
            return;

        if (chat.HasUnreadMessages && shell is { SupportsChatReadState: true, IsConnected: true })
            shell.ToggleReadStateCommand.Execute(chat);
        if (!shell.IsChatPage || !shell.HasDesktopSidebar)
            shell.OpenListedChatCommand.Execute(chat);
        shell.Chat.FocusComposer();
    }

    bool IChatListHost.TryToggleOpenParent(IChatRow chat)
    {
        if (chat is not ChatListItemViewModel { IsSelected: true, HasSubChats: true }
            || _computer is not { HasDesktopSidebar: true, IsChatPage: true } shell)
            return false;

        shell.ChatList.ToggleSubChatsCommand.Execute(chat);
        return true;
    }

    void IChatListHost.SetSubChatsExpanded(IChatRow chat, bool isExpanded)
    {
        if (chat.HasSubChats && chat.IsSubChatsExpanded != isExpanded)
            _computer?.ChatList.ToggleSubChatsCommand.Execute(chat);
    }

    // Another computer's chats open in this window only.
    bool IChatListHost.OpenInNewWindow(IChatRow chat) => false;
}