using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.UI;
using Lumi.ViewModels;
using StrataTheme;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>Owns one temporary conversation, including the fold animation and its focus lifetime.</summary>
public partial class SideChatHost : ContentControl
{
    private Action? _finishSideChatExit;

    public SideChatHost() => AvaloniaXamlLoader.Load(this);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CloseSideChat();
        base.OnDetachedFromVisualTree(e);
    }

    protected override Type StyleKeyOverride => typeof(ContentControl);

    public Action? ReturnFocus { get; set; }

    public static MenuItem CreateAskItem(string? selection, Action open)
    {
        var item = new MenuItem
        {
            Name = "AskLumiMenuItem",
            Header = UIText.Lookup(string.IsNullOrWhiteSpace(selection) ? "Chat_AskLumi" : "Chat_AskSelection"),
            Icon = new StrataLineIcon { Data = StrataIcons.ChatSpark, Width = 17, Height = 17 }
        };
        item.Click += (_, _) => open();
        return item;
    }

    public bool TryMinimize()
    {
        if (Content is not SideChatSession { IsMinimized: false } || _finishSideChatExit is not null)
            return false;
        DismissSideChat(minimize: true);
        return true;
    }

    public void Open(Func<SideChatSession> create, string? selection, Control transcript)
    {
        _finishSideChatExit?.Invoke();
        var sideChat = Content as SideChatSession ?? create();
        sideChat.Quote(selection);
        if (sideChat.Selection is not null)
            StrataTextSelection.ClearSelection(transcript);
        Content = sideChat;
        RevealSideChat(sideChat);
    }

    private void RevealSideChat(SideChatSession sideChat)
    {
        var restoring = sideChat.IsMinimized;
        sideChat.IsMinimized = false;
        // Let the closing menu restore focus before the side composer takes it.
        Dispatcher.UIThread.Post(() =>
        {
            if (Content != sideChat || sideChat.IsMinimized || _finishSideChatExit is not null || !IsEffectivelyVisible)
                return;
            if (this.GetVisualDescendants().OfType<StrataChatComposer>().FirstOrDefault() is { } composer)
            {
                composer.FocusInput();
                if (sideChat.AreAnimationsEnabled)
                    SlideFadeEntrance.PlayComposited(this, offsetY: 5, TimeSpan.FromMilliseconds(220),
                        fromScale: restoring ? 0.84 : 0.965, scaleOrigin: new Point(0.93, 0.96));
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnMinimizeSideChat(object? sender, RoutedEventArgs e) => DismissSideChat(minimize: true);

    private void OnRestoreSideChat(object? sender, RoutedEventArgs e)
    {
        _finishSideChatExit?.Invoke();
        if (Content is SideChatSession sideChat)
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
        if (_finishSideChatExit is not null || Content is not SideChatSession sideChat)
            return;

        ReturnFocus?.Invoke();
        if (!sideChat.AreAnimationsEnabled
            || this.FindDescendantOfType<FlyoutPresenter>() is not { IsEffectivelyVisible: true } card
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
                Content = null;
        }
    }

    // Switching chats and detaching a window never leave an outgoing card over its replacement.
    public void CloseSideChat()
    {
        _finishSideChatExit?.Invoke();
        if (Content is not SideChatSession sideChat)
            return;
        sideChat.SendCommand.Cancel();
        Content = null;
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
