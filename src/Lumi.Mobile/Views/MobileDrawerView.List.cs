using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Services;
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
    private Guid? _pendingOpen;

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

        _pendingOpen = null;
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
        {
            _pendingOpen = null;
            _list!.QueueSync();
        }
        else if (e.PropertyName == nameof(ChatListViewModel.ProjectFilterId))
            _list!.ArmReveal();
    }

    Guid? IChatListHost.OpenChatId
    {
        get
        {
            var id = _pendingOpen ?? _shell?.ChatList.SelectedChatId;
            return id == Guid.Empty ? null : id;
        }
    }

    bool IChatListHost.IsCovered => _shell is not { IsModalSheetPresented: false };

    void IChatListHost.Open(IChatRow chat)
    {
        if (_shell is not { } shell)
            return;

        if (MobilePlatformServices.HasRenderWorker && !UIMotion.GetIsOff(this)
            && shell is { IsDrawerDocked: true, IsChatPage: true, HasPendingShare: false }
            && ElementComposition.GetElementVisual(this) is { } visual)
        {
            // Hand the slide to the worker before building the chat. A Loaded post alone can
            // outrun the compositor. If several rows are picked before the commit, open only the last.
            if (_pendingOpen is null)
                visual.Compositor.RequestCompositionUpdate(() =>
                    Dispatcher.UIThread.Post(OpenMarkedChat, DispatcherPriority.Loaded));
            _pendingOpen = chat.Id;
            return;
        }

        _pendingOpen = null;
        shell.OpenListedChatCommand.Execute(chat);
    }

    private void OpenMarkedChat()
    {
        if (_pendingOpen is not { } id || _shell is not { } shell)
            return;

        _pendingOpen = null;
        if (shell is { IsPaired: true, IsChatPage: true, HasPendingShare: false } && shell.ChatList.FindChat(id) is { } row)
            shell.OpenListedChatCommand.Execute(row);
        else
            _list!.QueueSync();
    }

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