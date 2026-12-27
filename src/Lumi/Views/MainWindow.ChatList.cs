using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Lumi.Localization;
using Lumi.Models;
using Lumi.UI;
using Lumi.ViewModels;
using Lumi.Views.Controls;

namespace Lumi.Views;

// This computer's chats, in the list a window shows another computer's in too.
public partial class MainWindow : IChatListHost
{
    private void OnChatSelectionKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.Escape && DataContext is MainViewModel { IsSelectingChats: true } vm)
        {
            vm.CancelChatSelectionCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnSelectedChatActionsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel vm)
            return;
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = Loc.Menu_Pin, Command = vm.PinSelectedChatsCommand });
        menu.Items.Add(new MenuItem { Header = Loc.Menu_Unpin, Command = vm.UnpinSelectedChatsCommand });
        var move = new MenuItem { Header = Loc.Menu_MoveToProject };
        move.Items.Add(new MenuItem
        {
            Header = Loc.Menu_RemoveFromProject, Command = vm.MoveSelectedChatsCommand
        });
        foreach (var project in vm.Projects)
            move.Items.Add(new MenuItem
            {
                Header = project.Name, Command = vm.MoveSelectedChatsCommand, CommandParameter = project
            });
        menu.Items.Add(move);
        var tag = new MenuItem { Header = Loc.Menu_ChatTag };
        tag.Items.Add(new MenuItem { Header = Loc.ChatTags_NoTag, Command = vm.TagSelectedChatsCommand });
        foreach (var item in vm.ChatTagsVM.Tags)
            tag.Items.Add(new MenuItem
            {
                Header = item.Name, Command = vm.TagSelectedChatsCommand, CommandParameter = item
            });
        menu.Items.Add(tag);
        menu.Open(button);
    }

    private bool TryFocusChatList(MainViewModel vm) =>
        !vm.IsSidebarCollapsed && _chatListScroller is { IsEffectivelyVisible: true }
        && (_chatList.TryFocus() || this.FindControl<Button>("SidebarNewChatButton")?.Focus(NavigationMethod.Tab) == true);

    Guid? IChatListHost.OpenChatId => (DataContext as MainViewModel)?.ActiveChatId;

    bool IChatListHost.IsCovered => !CanNavigateChatsWithKeyboard;

    bool IChatListHost.IsSelectingChats => (DataContext as MainViewModel)?.IsSelectingChats == true;

    bool IChatListHost.IsChatSelected(Guid id) => (DataContext as MainViewModel)?.IsChatSelected(id) == true;

    bool IChatListHost.SelectChat(IChatRow chat, bool range, bool additive)
    {
        if (DataContext is not MainViewModel vm)
            return false;
        DismissChatHoverPreview();
        vm.SelectChat((Chat)chat, range, additive);
        return true;
    }

    void IChatListHost.SelectAllMatchingChats() =>
        (DataContext as MainViewModel)?.SelectAllMatchingChatsCommand.Execute(null);

    void IChatListHost.CancelChatSelection() =>
        (DataContext as MainViewModel)?.CancelChatSelectionCommand.Execute(null);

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