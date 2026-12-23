using System;
using System.Linq;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Lumi.ViewModels;
using StrataTheme.Animation;

namespace Lumi.Views;

/// <summary>
/// The floating glass header: the title pill's chat menu, the running pill and its card, the live pill
/// that jumps back to what Lumi is doing, and a compact layout for narrow islands.
/// </summary>
public partial class ChatView
{
    /// <summary>
    /// Below this width the pills take less room: the title and live pill narrow, the running pill shows
    /// only its faces, and the git pill only its branch and counts.
    /// </summary>
    private const double CompactHeaderWidth = 760;

    private Button? _headerRunningButton;

    private void InitializeHeader()
    {
        _backToMessageButton = this.FindControl<Button>("BackToMessageButton");
        var layer = this.FindControl<Panel>("ChatHeaderLayer")!;
        var bar = this.FindControl<DockPanel>("ChatHeaderBar")!;
        var actions = this.FindControl<WrapPanel>("HeaderActions")!;
        SizeChanged += (_, e) => layer.Classes.Set("compact", e.NewSize.Width < CompactHeaderWidth);
        bar.SizeChanged += FitHeader;
        actions.SizeChanged += FitHeader;

        void FitHeader(object? sender, SizeChangedEventArgs e)
        {
            // The actions measure first in either dock. Reserve a usable title, ring and jump button
            // even before scrolling away, so revealing the live step never moves the transcript.
            var remaining = bar.Bounds.Width - actions.Bounds.Width - bar.HorizontalSpacing;
            var stacked = remaining < 210;
            DockPanel.SetDock(actions, stacked ? Dock.Bottom : Dock.Right);
            var titleSpace = stacked ? bar.Bounds.Width : remaining;
            layer.Classes.Set("tight", titleSpace < 384);
            layer.Classes.Set("plain-title", titleSpace < 240);
        }

        _headerRunningButton = this.FindControl<Button>("HeaderRunningButton");
        if (_headerRunningButton is not null && FlyoutBase.GetAttachedFlyout(_headerRunningButton) is { } runningCard)
            runningCard.Opened += OnRunningCardOpened;

        // Pills that appear mid-chat drop in rather than pop.
        foreach (var name in new[] { "HeaderLiveStatusButton", "HeaderRunningButton", "HeaderGitPill", "BackToMessageButton" })
        {
            if (this.FindControl<Control>(name) is not { } pill)
                continue;

            pill.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty && pill.IsVisible
                    && _subscribedVm?.AreAnimationsEnabled != false)
                    SlideFadeEntrance.Play(pill, offsetY: -6);
            };
        }
    }

    private void OnHeaderLiveStatusClick(object? sender, RoutedEventArgs e) => JumpToLatest(focusComposer: false);

    /// <summary>
    /// While Lumi replies, the running pill opens the agents at work in the Workspace. Once Lumi is ready it
    /// opens the card of everything still running, which can stop it.
    /// </summary>
    private void OnHeaderRunningClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button pill || _subscribedVm is not { } vm)
            return;

        if (vm.HasBackgroundActivity)
            FlyoutBase.ShowAttachedFlyout(pill);
        else
            vm.OpenWorkspaceAgentsCommand.Execute(null);
    }

    private async void OnRunningCardOpened(object? sender, EventArgs e)
    {
        if (_subscribedVm is { } vm)
            await vm.RefreshBackgroundActivityAsync();
    }

    private void HideRunningCard()
    {
        if (_headerRunningButton is not null)
            FlyoutBase.GetAttachedFlyout(_headerRunningButton)?.Hide();
    }

    /// <summary>
    /// Points the title menu at the open chat. As in the sidebar's chat menu, the actions belong to the
    /// main window's view model, with window-local dialogs when detached. The tag and project lists
    /// are rebuilt from live data on each open.
    /// </summary>
    private void OnChatTitleMenuOpening(object? sender, EventArgs e)
    {
        var windowContext = TopLevel.GetTopLevel(this)?.DataContext;
        var detached = windowContext as ChatWindowViewModel;
        var main = windowContext as MainViewModel ?? detached?.ChatActions;
        if (sender is not MenuFlyout menu
            || _subscribedVm?.CurrentChat is not { } chat
            || main is null)
            return;

        _subscribedVm.RefreshHeaderDetails();
        var commandModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Name)
            {
                case "ChatTitlePauseJobsItem":
                    ChatMenuBuilder.UpdateJobItems(item, null, main, chat);
                    break;
                case "ChatTitleResumeJobsItem":
                    ChatMenuBuilder.UpdateJobItems(null, item, main, chat);
                    break;
                case "ChatTitleRenameItem":
                    Bind(item, detached?.StartRenameChatCommand ?? main.StartRenameChatCommand);
                    break;
                case "ChatTitlePinItem":
                    item.IsVisible = !chat.IsSubChat;
                    item.Command = main.ToggleChatPinCommand;
                    ChatMenuBuilder.UpdatePinItem(item, chat, FindIconGeometry);
                    break;
                case "ChatTitleNewSubChatItem":
                    item.IsVisible = !chat.IsCompanion;
                    Bind(item, detached?.CreateSubChatCommand ?? main.CreateSubChatCommand);
                    break;
                case "ChatTitleArchiveItem":
                    ChatMenuBuilder.UpdateArchiveItem(item, main, chat);
                    break;
                case "ChatTitlePromoteSubChatItem":
                    item.IsVisible = chat.IsSubChat;
                    Bind(item, main.PromoteSubChatCommand);
                    break;
                case "ChatTitleDuplicateItem":
                    Bind(item, detached?.DuplicateChatCommand ?? main.DuplicateChatCommand);
                    item.InputGesture = detached is null ? new KeyGesture(Key.D, commandModifier | KeyModifiers.Shift) : null;
                    break;
                case "ChatTitleMoveItem":
                    item.IsVisible = !chat.IsSubChat;
                    if (!chat.IsSubChat)
                        ChatMenuBuilder.PopulateMoveToProjectMenu(item, main, chat, FindIconGeometry);
                    break;
                case "ChatTitleTagItem":
                    ChatMenuBuilder.PopulateTagMenu(item, main, chat, FindIconGeometry, detached?.ManageTagsCommand);
                    break;
                case "ChatTitleNewWindowItem":
                    Bind(item, main.OpenChatInNewWindowCommand);
                    item.IsVisible = detached is null;
                    item.InputGesture = detached is null ? new KeyGesture(Key.N, commandModifier | KeyModifiers.Shift) : null;
                    break;
                case "ChatTitleDeleteItem":
                    Bind(item, detached?.DeleteChatCommand ?? main.DeleteChatCommand);
                    break;
            }
        }

        void Bind(MenuItem item, ICommand command)
        {
            item.Command = command;
            item.CommandParameter = chat;
        }
    }

    private void OnCompanionMenuOpening(object? sender, EventArgs e)
    {
        var windowContext = TopLevel.GetTopLevel(this)?.DataContext;
        var detached = windowContext as ChatWindowViewModel;
        var main = windowContext as MainViewModel ?? detached?.ChatActions;
        if (sender is not MenuFlyout menu
            || _subscribedVm?.CurrentChat is not { } chat
            || main is null)
            return;

        var pauseItem = menu.Items.OfType<MenuItem>().FirstOrDefault(static item => item.Name == "CompanionPauseJobsItem");
        var resumeItem = menu.Items.OfType<MenuItem>().FirstOrDefault(static item => item.Name == "CompanionResumeJobsItem");
        ChatMenuBuilder.UpdateJobItems(pauseItem, resumeItem, main, chat);

        if (menu.Items.OfType<Separator>().FirstOrDefault(static separator => separator.Name == "CompanionJobsSeparator") is { } divider)
            divider.IsVisible = pauseItem?.IsVisible == true || resumeItem?.IsVisible == true;
    }

    private Geometry? FindIconGeometry(string resourceKey)
        => this.TryFindResource(resourceKey, ActualThemeVariant, out var resource) && resource is Geometry geometry
            ? geometry
            : null;
}
