using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using Lumi.UI;
using Lumi.Views.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Views;

/// <summary>The PC's chats, in the list the desktop has for its own.</summary>
public partial class MobileDrawerView : IChatListHost
{
    private ChatList? _list;
    private MobileShellViewModel? _shell;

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
        if (ReferenceEquals(shell, _shell))
            return;

        if (_shell is { } last && _list is { } list)
        {
            last.ChatList.PropertyChanged -= OnChatsChanged;
            last.ChatList.Rebuilt -= list.OnGroupsChanged;
            last.ChatList.TitleChanged -= list.TypeTitle;
            last.ChatList.SubChatsExpanded -= list.RevealSubChats;
            list.Stop();
        }

        _shell = shell;
        if (shell is null)
            return;

        list = _list ??= new ChatList(this.FindControl<ScrollViewer>("DrawerScroll")!, this);
        this.FindControl<ChatGroups>("DrawerChatGroups")!.RowHint = shell.IsDesktopHub ? null : Strings.Get("LongPressChatActions");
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

    Guid? IChatListHost.OpenChatId => _shell?.ChatList.SelectedChatId is { } id && id != Guid.Empty ? id : null;

    bool IChatListHost.IsCovered => _shell is not { IsModalSheetPresented: false };

    void IChatListHost.Open(IChatRow chat) => _shell?.OpenListedChatCommand.Execute(chat);

    // A page may lie over the chat, or on a phone the list itself.
    void IChatListHost.Revisit(IChatRow chat)
    {
        if (_shell is { } shell && (!shell.IsChatPage || !shell.IsDrawerDocked || shell.HasPendingShare))
            shell.OpenListedChatCommand.Execute(chat);
    }

    void IChatListHost.Enter(IChatRow chat)
    {
        if (_shell is not { } shell)
            return;

        if (chat.HasUnreadMessages && shell is { SupportsChatReadState: true, IsConnected: true })
            shell.ToggleReadStateCommand.Execute(chat);
        ((IChatListHost)this).Revisit(chat);
        shell.Chat.FocusComposer();
    }

    bool IChatListHost.TryToggleOpenParent(IChatRow chat)
    {
        if (chat is not ChatListItemViewModel { IsSelected: true, HasSubChats: true }
            || _shell is not { IsDrawerDocked: true, IsChatPage: true, HasPendingShare: false } shell)
            return false;

        shell.ChatList.ToggleSubChatsCommand.Execute(chat);
        return true;
    }

    void IChatListHost.SetSubChatsExpanded(IChatRow chat, bool isExpanded)
    {
        if (chat.HasSubChats && chat.IsSubChatsExpanded != isExpanded)
            _shell?.ChatList.ToggleSubChatsCommand.Execute(chat);
    }

    // The PC's chats open in this window only.
    bool IChatListHost.OpenInNewWindow(IChatRow chat) => false;
}