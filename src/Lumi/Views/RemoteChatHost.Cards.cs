using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.UI;
using Lumi.Views.Controls;

namespace Lumi.Views;

/// <summary>What opens beside the list of the other computer's chats: the cards that open beside this one's.</summary>
public partial class RemoteChatHost
{
    private MobileShellViewModel? _session;
    private MobileDrawerView _list = null!;
    private Button _bell = null!;

    private void TakeCards()
    {
        _list = this.GetControl<MobileShellView>("HubShell").GetControl<MobileDrawerView>("DrawerContent");
        _bell = _list.GetControl<Button>("DrawerInboxButton");
        var card = InboxCard;
        var inbox = this.GetControl<InboxPanel>("RemoteInbox");
        inbox.Bell = card.Trigger = _bell;
        card.Dismissed += () => _session?.CloseDrawerInbox();
        var shelf = FilterShelf;
        var heading = _list.GetControl<Button>("DrawerProjectButton");
        shelf.OpenWith(heading, around: (Control)heading.Parent!);
        shelf.Opening += () =>
        {
            _session?.CloseDrawerInbox();
            shelf.Place(this, _list.Bounds.Width, chrome: 0, heading, ChatFilterShelf.WidestShelf);
        };
        shelf.OpenChanged += () =>
        {
            if (_session is { } session)
                session.IsProjectPickerOpen = shelf.IsOpen;
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!shelf.TryDismiss(e) && !card.TryDismiss(e) && card.IsVisible)
                inbox.TryMoveFocus(e);
        }, RoutingStrategies.Tunnel);
        SizeChanged += (_, _) => PlaceCards();
        _list.SizeChanged += (_, _) => PlaceCards();
    }

    private SidebarCard InboxCard => this.GetControl<SidebarCard>("RemoteInboxCard");
    private ChatFilterShelf FilterShelf => this.GetControl<ChatFilterShelf>("RemoteFilterShelf");

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FollowSession(DataContext as MobileShellViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        FollowSession(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void FollowSession(MobileShellViewModel? session)
    {
        if (_session is { } old)
        {
            old.PropertyChanged -= OnSessionChanged;
            old.CloseDrawerInbox();
        }
        _session = session;
        FilterShelf.Filter = session;
        if (session is not null)
            session.PropertyChanged += OnSessionChanged;
        ShowInbox();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileShellViewModel.IsDrawerInboxOpen))
            ShowInbox();
        else if (e.PropertyName == nameof(MobileShellViewModel.IsProjectPickerOpen))
            FilterShelf.SetOpen(_session is { IsProjectPickerOpen: true });
    }

    private void ShowInbox()
    {
        var card = InboxCard;
        var opens = _session is { IsDrawerInboxOpen: true };
        if (opens == card.IsVisible)
            return;
        if (!opens)
        {
            card.Close();
            return;
        }
        FilterShelf.SetOpen(false);
        this.GetControl<InboxPanel>("RemoteInbox").ScrollToTop();
        PlaceInbox(card);
        card.Open(!UIMotion.GetIsOff(this));
    }

    private void PlaceCards()
    {
        FilterShelf.SetOpen(false);
        if (InboxCard is { IsVisible: true } card)
            PlaceInbox(card);
    }

    private void PlaceInbox(SidebarCard card) => card.Place(this, _list.Bounds.Width, chrome: 0, _bell, 370);
}