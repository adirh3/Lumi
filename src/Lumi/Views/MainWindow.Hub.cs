using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Lumi.UI;
using Lumi.Mobile.ViewModels;
using Lumi.ViewModels;
using StrataTheme.Animation;

namespace Lumi.Views;

/// <summary>A window that shows one of the user's other computers over its own chats, which stay as they were.</summary>
public partial class MainWindow
{
    private static readonly TimeSpan ComputerSwitchDuration = TimeSpan.FromMilliseconds(220);
    // Enough for another computer's chats to come in over a good connection, and too short to look stuck.
    private static readonly TimeSpan ComputerSwitchPatience = TimeSpan.FromMilliseconds(700);

    // The chats the window shows: its own (null at first), or another computer's.
    private Control? _shownExperience;

    private void ShowHubSession(MobileShellViewModel? session)
    {
        DismissChatHoverPreview();
        SetProjectSwitcherOpen(false);
        // The title already names the destination. The outgoing chat can still be drawn, but must
        // neither take a click nor get the keyboard back while the next computer connects.
        var outgoing = _shownExperience ?? LocalExperience;
        outgoing.IsHitTestVisible = outgoing.IsEnabled = false;
        if (outgoing.IsKeyboardFocusWithin)
            FocusManager?.Focus(null);

        if (session is null)
        {
            // The Workspace may have been opened or closed over there, which counts here too.
            _chatWorkspace?.CloseWorkspacePages();
            ShowExperience(LocalExperience);
            if (DataContext is MainViewModel { SelectedNavIndex: 0 })
                _chatWorkspace?.RestoreDesktopPanel();
            return;
        }

        session.PreferredDrawerWidth = _expandedSidebarWidth;
        if (DataContext is MainViewModel window)
        {
            session.IsSidebarCollapsed = window.IsSidebarCollapsed;
            session.SidebarToggled += collapsed => window.IsSidebarCollapsed = collapsed;
            session.Chat.KeepsWorkspace = window.DataStore.Data.Settings.WorkspacePanelOpen == true;
            session.Chat.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MobileChatViewModel.KeepsWorkspace))
                    window.ChatVM.SaveWorkspacePanelPreference(session.Chat.KeepsWorkspace);
            };
        }
        _chatWorkspace?.CloseWorkspacePages();
        // Building the other computer's view holds the window up for a moment, so the picker closes and the title
        // names that computer first.
        Dispatcher.UIThread.Post(() => ShowComputer(session), DispatcherPriority.Background);
    }

    /// <summary>
    /// Builds another computer's view behind what the window shows, which stays until that computer's chats are in it:
    /// nobody sees an empty list or a chat still taking shape.
    /// </summary>
    private async void ShowComputer(MobileShellViewModel session)
    {
        if (!IsCurrent())
            return;
        // A shell's view belongs to its session, so another session gets a view of its own.
        var host = new RemoteChatHost { DataContext = session, Opacity = 0, IsHitTestVisible = false, IsEnabled = false };
        UIMotion.SetIsOff(host, !MovesBetweenComputers);
        RemoteExperience.Children.Add(host);
        await host.WaitForChatsAsync(ComputerSwitchPatience);
        // A saved screen can be ready synchronously, before the first layout has built its composer.
        if (!host.IsArrangeValid)
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
        if (IsCurrent())
            ShowExperience(host);
        else
            RemoteExperience.Children.Remove(host);

        bool IsCurrent() => DataContext is MainViewModel { Hub: var hub } && hub.Session == session;
    }

    private bool MovesBetweenComputers => DataContext is MainViewModel { ChatVM.AreAnimationsEnabled: true };

    /// <summary>
    /// Shows one computer's chats in place of another's. The two cross-fade, so the window changes without a blink;
    /// both are drawn on its material, which is why the one that leaves has to fade too.
    /// </summary>
    private void ShowExperience(Control arriving)
    {
        var leaving = _shownExperience ?? LocalExperience;
        _shownExperience = arriving;
        arriving.IsVisible = arriving.IsHitTestVisible = arriving.IsEnabled = true;
        arriving.Opacity = 1;
        // Once laid out it is ready to be typed in, as any chat that opens.
        Dispatcher.UIThread.Post(() =>
        {
            if (arriving != _shownExperience || !arriving.IsEnabled)
                return;
            if (arriving is RemoteChatHost other)
                other.FocusComposer();
            else if (DataContext is MainViewModel { SelectedNavIndex: 0 })
                _chatView?.FocusComposer();
        }, DispatcherPriority.Input);
        if (arriving == leaving)
            return;
        if (!MovesBetweenComputers)
        {
            Left();
            return;
        }
        SlideFadeEntrance.LeaveComposited(leaving, offsetY: 0, ComputerSwitchDuration, Left);
        SlideFadeEntrance.PlayComposited(arriving, offsetY: 0, ComputerSwitchDuration);

        void Left()
        {
            if (leaving == LocalExperience)
                LocalExperience.IsVisible = false;
            else
                RemoteExperience.Children.Remove(leaving);
        }
    }

    /// <summary>
    /// Keys that belong to a connection request, the computer picker or another computer's own shell, and never
    /// to the chats behind them.
    /// </summary>
    private bool TryHandleHubKey(MainViewModel vm, KeyEventArgs e)
    {
        if (IsPrimaryWindow && vm.SettingsVM.DeviceRequest is { } request)
        {
            if (e.Key == Key.Escape)
                vm.SettingsVM.RejectDeviceCommand.Execute(request);
            // Tab still moves between the request's buttons.
            e.Handled = e.Key != Key.Tab;
            return true;
        }
        if (!vm.Hub.IsOpen)
        {
            // Its shortcuts work wherever the focus is, as this computer's do.
            if (_shownExperience is RemoteChatHost { IsEnabled: true } active)
                active.TakeShortcut(e);
            return vm.Hub.IsRemote;
        }
        if (e.Key == Key.Escape)
        {
            vm.Hub.IsOpen = false;
            e.Handled = true;
        }
        return true;
    }
}
