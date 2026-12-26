using System;
using Avalonia.Controls;
using Avalonia.Input;
using Lumi.Models;
using Lumi.UI;
using Lumi.ViewModels;
using Lumi.Views.Controls;

namespace Lumi.Views;

// This computer's chats, in the list a window shows another computer's in too.
public partial class MainWindow : IChatListHost
{
    private bool TryFocusChatList(MainViewModel vm) =>
        !vm.IsSidebarCollapsed && _chatListScroller is { IsEffectivelyVisible: true }
        && (_chatList.TryFocus() || this.FindControl<Button>("SidebarNewChatButton")?.Focus(NavigationMethod.Tab) == true);

    Guid? IChatListHost.OpenChatId => (DataContext as MainViewModel)?.ActiveChatId;

    bool IChatListHost.IsCovered => !CanNavigateChatsWithKeyboard;

    void IChatListHost.Open(IChatRow chat) => (DataContext as MainViewModel)?.OpenChatCommand.Execute((Chat)chat);

    void IChatListHost.Enter(IChatRow chat)
    {
        if (chat.HasUnreadMessages)
            (DataContext as MainViewModel)?.MarkChatReadCommand.Execute((Chat)chat);
        _chatView?.FocusComposer();
    }

    bool IChatListHost.TryToggleOpenParent(IChatRow chat) =>
        DataContext is MainViewModel vm && vm.TryToggleOpenParent((Chat)chat);

    void IChatListHost.SetSubChatsExpanded(IChatRow chat, bool isExpanded) =>
        (DataContext as MainViewModel)?.SetSubChatsExpanded((Chat)chat, isExpanded);

    bool IChatListHost.OpenInNewWindow(IChatRow chat)
    {
        if (DataContext is MainViewModel vm && vm.OpenChatInNewWindowCommand.CanExecute((Chat)chat))
            vm.OpenChatInNewWindowCommand.Execute((Chat)chat);
        return true;
    }
}