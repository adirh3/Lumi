using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using Lumi.UI;
using Lumi.Views.Controls;
using StrataTheme.Controls;

namespace Lumi.Mobile.Views;

/// <summary>The floating header of another computer's chat in a desktop window. Its cards read from the PC while they are open.</summary>
public partial class DevicesChatHeader : UserControl
{
    private readonly Button _running;
    private ChatHeaderViewModel? _header;

    public DevicesChatHeader()
    {
        AvaloniaXamlLoader.Load(this);
        _running = this.GetControl<Button>("HeaderRunningButton");
        ChatHeaderLayout.Attach(this, this.GetControl<Panel>("ChatHeaderLayer"),
            this.GetControl<DockPanel>("ChatHeaderBar"), this.GetControl<WrapPanel>("HeaderActions"));
        foreach (var name in new[] { "HeaderLiveStatusButton", "HeaderRunningButton", "HeaderGitPill" })
            ChatHeaderLayout.DropIn(this.GetControl<Control>(name), () => !UIMotion.GetIsOff(this));
    }

    private MobileShellViewModel? Shell => DataContext as MobileShellViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _header = Shell?.Chat.Header;
        if (_header is not null)
            _header.RunningListClosing += HideRunning;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_header is not null)
            _header.RunningListClosing -= HideRunning;
        _header = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLiveStatusClick(object? sender, RoutedEventArgs e) =>
        this.FindAncestorOfType<StrataChatShell>()?.JumpToLatest();

    /// <summary>
    /// Once Lumi is ready the pill opens everything still running, which can stop it. While it replies, the pill opens
    /// what the first agent at work is doing.
    /// </summary>
    private void OnRunningClick(object? sender, RoutedEventArgs e)
    {
        if (Shell is not { } shell)
            return;

        if (shell.Chat.HasBackgroundActivity)
            FlyoutBase.ShowAttachedFlyout(_running);
        else
            shell.Chat.Header.OpenAgentAtWork();
    }

    private void HideRunning() => FlyoutBase.GetAttachedFlyout(_running)?.Hide();

    private void OnRunningOpened(object? sender, EventArgs e) => _header?.SetRunningOpen(true);

    private void OnRunningClosed(object? sender, EventArgs e) => _header?.SetRunningOpen(false);

    private void OnContextOpened(object? sender, EventArgs e) => _header?.SetContextOpen(true);

    private void OnContextClosed(object? sender, EventArgs e) => _header?.SetContextOpen(false);

    private void OnCopyBranchClick(object? sender, RoutedEventArgs e) => Copy(_header?.GitBranchLabel);

    private void OnCopyPathClick(object? sender, RoutedEventArgs e) => Copy(_header?.CheckoutPath);

    private async void Copy(string? text)
    {
        if (!string.IsNullOrEmpty(text) && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }

    /// <summary>Points the chat's menu at the open chat, and asks when it started and how long it is.</summary>
    private void OnTitleMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu || Shell is not { } shell)
            return;

        _ = shell.Chat.Header.ReadFactsAsync();
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            (item.IsVisible, item.Command) = item.Name switch
            {
                "ChatTitlePinItem" => (shell.CanPinOpenChat, shell.PinOpenChatCommand),
                "ChatTitleNewSubChatItem" => (shell.CanStartSubChatFromOpenChat, shell.StartSubChatFromOpenChatCommand),
                "ChatTitlePromoteSubChatItem" => (shell.CanPromoteOpenChat, shell.PromoteOpenChatCommand),
                "ChatTitlePlanItem" => (shell.Chat.HasPlan, shell.Chat.OpenPlanFromRunSettingsCommand),
                "ChatTitleAskItem" => (shell.Chat.CanAskLumi, shell.Chat.OpenSideChatCommand),
                "ChatTitleDeleteItem" => (true, shell.DeleteOpenChatCommand),
                _ => (true, (ICommand)shell.RenameOpenChatCommand)
            };
            item.IsEnabled = shell.IsConnected;
            if (item is { Name: "ChatTitlePinItem", Icon: PathIcon pin })
            {
                item.Header = UIText.Lookup(shell.IsOpenChatPinned ? "Menu_Unpin" : "Menu_Pin");
                pin.Data = this.FindResource(shell.IsOpenChatPinned ? "Icon.PinOff" : "Icon.Pin") as Geometry;
            }
        }
    }
}
