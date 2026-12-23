using Avalonia.Controls;
using Avalonia.Input;
using Lumi.ChatUI;
using Lumi.Mobile.ViewModels;
using Lumi.ViewModels;

namespace Lumi.Views;

/// <summary>A window that shows one of the user's other computers over its own chats, which stay as they were.</summary>
public partial class MainWindow
{
    private void ShowHubSession(MobileShellViewModel? session)
    {
        DismissChatHoverPreview();
        SetProjectSwitcherOpen(false);
        if (session is not null)
            session.PreferredDrawerWidth = _expandedSidebarWidth;
        // A shell's view belongs to its session, so another session gets a view of its own.
        var host = session is null ? null : new RemoteChatHost { DataContext = session };
        if (host is not null)
            ChatMotion.SetIsOff(host, DataContext is MainViewModel { ChatVM.AreAnimationsEnabled: false });
        this.FindControl<ContentControl>("RemoteExperience")!.Content = host;
        if (session is not null)
            _chatWorkspace?.CloseWorkspacePages();
        else if (DataContext is MainViewModel { SelectedNavIndex: 0 })
            _chatWorkspace?.RestoreDesktopPanel();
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
            return vm.Hub.IsRemote;
        if (e.Key == Key.Escape)
        {
            vm.Hub.IsOpen = false;
            e.Handled = true;
        }
        return true;
    }
}
