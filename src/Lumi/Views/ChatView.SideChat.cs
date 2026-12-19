using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.ViewModels;
using StrataTheme;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class ChatView
{
    private ContentControl? _sideChatHost;
    private Action? _finishSideChatExit;

    private void OnPreparingMessageMenu(object? sender, StrataMessageMenuEventArgs e)
    {
        if (e.Source is not StrataChatMessage { IsEditing: false } message || !IsInTranscript(message))
            return;

        e.Items.Insert(0, CreateAskItem(e.SelectedText));
        e.Items.Insert(1, new Separator());
    }

    private void OnChatMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_subscribedVm is not { IsChatVisible: true, IsLoadingChat: false } || _transcript is null)
        {
            e.Cancel = true;
            return;
        }
        if (sender is ContextMenu menu)
            menu.ItemsSource = new[] { CreateAskItem(StrataTextSelection.GetActiveSelectedText(_transcript)) };
    }

    private MenuItem CreateAskItem(string? selection)
    {
        var chatId = _subscribedVm?.CurrentChat?.Id;
        var item = new MenuItem
        {
            Name = "AskLumiMenuItem",
            Header = string.IsNullOrWhiteSpace(selection) ? Loc.Chat_AskLumi : Loc.Chat_AskSelection,
            Icon = new StrataLineIcon { Data = StrataIcons.ChatSpark, Width = 17, Height = 17 }
        };
        item.Click += (_, _) =>
        {
            if (_subscribedVm?.CurrentChat?.Id == chatId)
                OpenSideChat(selection);
        };
        return item;
    }

    private void OnAskLumiClick(object? sender, RoutedEventArgs e) => OpenSideChat(null);

    private void OnSelectionAskRequested(object? sender, StrataAskRequestedEventArgs e)
    {
        if (!IsInTranscript(e.Source))
            return;

        e.Handled = true;
        OpenSideChat(e.Text);
    }

    private void OpenSideChat(string? selection)
    {
        if (_sideChatHost is null || _subscribedVm is not { CurrentChat: { } chat, IsLoadingChat: false } vm)
            return;

        _finishSideChatExit?.Invoke();
        var sideChat = _sideChatHost.Content as SideChatViewModel ?? vm.CreateSideChat(chat);
        sideChat.Quote(selection);
        if (sideChat.Selection is not null && _transcript is not null)
            StrataTextSelection.ClearSelection(_transcript);
        _sideChatHost.Content = sideChat;
        RevealSideChat(sideChat);
    }

    private void RevealSideChat(SideChatViewModel sideChat)
    {
        var restoring = sideChat.IsMinimized;
        sideChat.IsMinimized = false;
        // Let the closing menu restore focus before the side composer takes it.
        Dispatcher.UIThread.Post(() =>
        {
            if (_sideChatHost?.Content != sideChat || sideChat.IsMinimized || _finishSideChatExit is not null || !IsEffectivelyVisible)
                return;
            if (_sideChatHost.GetVisualDescendants().OfType<StrataChatComposer>().FirstOrDefault() is { } composer)
            {
                composer.FocusInput();
                if (sideChat.AreAnimationsEnabled)
                    SlideFadeEntrance.PlayComposited(_sideChatHost, offsetY: 5, TimeSpan.FromMilliseconds(220),
                        fromScale: restoring ? 0.84 : 0.965, scaleOrigin: new Point(0.93, 0.96));
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnMinimizeSideChat(object? sender, RoutedEventArgs e) => DismissSideChat(minimize: true);

    private void OnRestoreSideChat(object? sender, RoutedEventArgs e)
    {
        _finishSideChatExit?.Invoke();
        if (_sideChatHost?.Content is SideChatViewModel sideChat)
            RevealSideChat(sideChat);
    }

    private void OnSideChatKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            DismissSideChat(minimize: false);
        }
    }

    private void OnCloseSideChat(object? sender, RoutedEventArgs e) => DismissSideChat(minimize: false);

    private void DismissSideChat(bool minimize)
    {
        if (_finishSideChatExit is not null || _sideChatHost is not { Content: SideChatViewModel sideChat } host)
            return;

        FocusComposer();
        if (!sideChat.AreAnimationsEnabled
            || host.FindDescendantOfType<FlyoutPresenter>() is not { IsEffectivelyVisible: true } card
            || ElementComposition.GetElementVisual(card) is not { } visual)
        {
            if (minimize)
                sideChat.IsMinimized = true;
            else
                CloseSideChat();
            return;
        }

        // The pill takes over while the card folds into its corner. Hold the card visible, not interactive.
        card.IsHitTestVisible = false;
        var visibility = minimize ? card.SetValue(IsVisibleProperty, true, BindingPriority.Animation) : null;
        if (minimize)
        {
            sideChat.IsMinimized = true;
            if (card.Parent is Panel panel && panel.Children.OfType<Button>().FirstOrDefault(b => b.Name == "SideChatRestore") is { } pill)
                SlideFadeEntrance.PlayComposited(pill, 3, TimeSpan.FromMilliseconds(165), TimeSpan.FromMilliseconds(65),
                    fromScale: 0.86, scaleOrigin: new Point(0.9, 1));
        }
        else
        {
            sideChat.BeginClose();
        }

        var duration = TimeSpan.FromMilliseconds(minimize ? 200 : 160);
        var endScale = minimize ? 0.55 : 0.965;
        IDisposable? timer = null;
        _finishSideChatExit = Finish;
        // Count from the commit that starts the motion, not from the click that queued it.
        visual.Compositor.RequestCompositionUpdate(() =>
        {
            if (_finishSideChatExit != Finish)
                return;

            visual.CenterPoint = new Vector3D(card.Bounds.Width * (minimize ? 0.96 : 0.5), card.Bounds.Height * 0.96, 0);
            var shrink = visual.Compositor.CreateStableVector3DKeyFrameAnimation();
            shrink.Duration = duration;
            shrink.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            shrink.InsertKeyFrame(0, new Vector3D(1, 1, 1));
            shrink.InsertKeyFrame(1, new Vector3D(endScale, endScale, 1), new CubicEaseInOut());
            var fade = visual.Compositor.CreateStableScalarKeyFrameAnimation();
            fade.Duration = duration;
            fade.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            fade.InsertKeyFrame(0, 1);
            fade.InsertKeyFrame(1, 0, new QuadraticEaseIn());
            visual.StartAnimation(nameof(CompositionVisual.Scale), shrink);
            visual.StartAnimation(nameof(CompositionVisual.Opacity), fade);
            timer = DispatcherTimer.RunOnce(Finish, duration, DispatcherPriority.Normal);
        });

        void Finish()
        {
            timer?.Dispose();
            _finishSideChatExit = null;
            visibility?.Dispose();
            card.IsHitTestVisible = true;
            visual.StopAnimation(nameof(CompositionVisual.Scale));
            visual.StopAnimation(nameof(CompositionVisual.Opacity));
            visual.CenterPoint = default;
            // As in SlideFadeEntrance, unchanged base values aren't sent to the renderer on stop.
            visual.Scale = new Vector3D(endScale, endScale, 1);
            visual.Scale = new Vector3D(1, 1, 1);
            visual.Opacity = 0;
            visual.Opacity = 1;
            if (!minimize)
                host.Content = null;
        }
    }

    // Switching chats and detaching a window never leave an outgoing card over its replacement.
    private void CloseSideChat()
    {
        _finishSideChatExit?.Invoke();
        if (_sideChatHost?.Content is not SideChatViewModel sideChat)
            return;
        sideChat.SendCommand.Cancel();
        _sideChatHost.Content = null;
    }

    private void OnSideChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // Follow the answer while the reader is at the bottom, not while reading an earlier question.
        if (sender is ScrollViewer viewer && e.ExtentDelta.Y > 0
            && viewer.Offset.Y + viewer.Viewport.Height >= viewer.Extent.Height - e.ExtentDelta.Y - 2)
            viewer.ScrollToEnd();
    }

    private void OnSideChatTurnLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Control turn)
            turn.FindAncestorOfType<ScrollViewer>()?.ScrollToEnd();
    }
}
