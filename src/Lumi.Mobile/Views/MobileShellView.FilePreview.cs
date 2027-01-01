using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Layout;
using Lumi.Mobile.ViewModels;
using Lumi.UI;
using StrataTheme;
using StrataTheme.Animation;

namespace Lumi.Mobile.Views;

/// <summary>
/// The pane for the chat's Workspace and its pages: a file, the chat's Git changes, its browser, the plan. Over the chat it
/// slides in from the trailing edge on the render thread, as a page does; beside it, the pane grows from the trailing edge
/// while the chat list steps aside, so the chat glides into the list's place and the file opens where the chat was. In a
/// desktop's window it comes and goes as the window's own Workspace does. A closing pane keeps showing what it had until it
/// is gone, and only then lets a preview release what it holds.
/// </summary>
public partial class MobileShellView
{
    /// <summary>A desktop window supplies its own tab strip and location bar above the live page.</summary>
    public Func<LiveBrowserViewModel, Control>? DesktopBrowserChromeFactory { get; set; }

    private static readonly TimeSpan PreviewOpenDuration = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan PreviewCloseDuration = TimeSpan.FromMilliseconds(230);

    /// <summary>What the pane shows: one page, or else the Workspace, which stays beneath the pages it led to.</summary>
    private readonly record struct PaneContent(
        ChatWorkspaceViewModel? Workspace, FilePreviewViewModel? File = null, LiveBrowserViewModel? Browser = null,
        GitReviewViewModel? Changes = null, ChatPageViewModel? Page = null)
    {
        public bool IsEmpty => this == default;
        public bool IsOverview => Workspace is not null && this == new PaneContent(Workspace);

        public static PaneContent Of(MobileChatViewModel chat) => chat.FilePreview is { } file ? new(chat.Workspace, File: file)
            : chat.LiveBrowser is { } browser ? new(chat.Workspace, Browser: browser)
            : chat.GitReview is { } changes ? new(chat.Workspace, Changes: changes)
            : new(chat.Workspace, Page: chat.Page);

        /// <summary>What has arrived waits to be built until the pane has landed.</summary>
        public void Settle(bool isSettling)
        {
            if (File is { } file)
                file.IsSettling = isSettling;
            if (Changes is { } changes)
                changes.IsSettling = isSettling;
        }
    }

    private MobileShellViewModel? _previewSource;
    private PaneContent _shownPreview;
    private PaneContent _settlingPreview;
    private CancellationTokenSource? _workspaceMotion;
    private bool _previewBeside;
    private bool _previewClosing;
    private bool _previewWidthMoving;
    private double _previewPaneWidth;
    private int _previewMotionVersion;
    private IDisposable? _previewMotionTimer;
    private CompositionVisual? _previewSlideVisual;

    private Panel PreviewHost => this.FindControl<Panel>("FilePreviewHost")!;

    private Border PreviewFrame => this.FindControl<Border>("FilePreviewFrame")!;

    private WorkspaceView OverviewPane => this.FindControl<WorkspaceView>("WorkspacePane")!;

    private FilePreviewView PreviewPane => this.FindControl<FilePreviewView>("FilePreviewPane")!;

    private GitChangesView ChangesPane => this.FindControl<GitChangesView>("GitChangesPane")!;

    private void AttachFilePreview(MobileShellViewModel? shell)
    {
        if (_previewSource is not null)
        {
            _previewSource.PropertyChanged -= OnPreviewShellChanged;
            _previewSource.Chat.PropertyChanged -= OnPreviewChatChanged;
        }

        _previewSource = shell;
        if (shell is not null)
        {
            shell.PropertyChanged += OnPreviewShellChanged;
            shell.Chat.PropertyChanged += OnPreviewChatChanged;
        }

        SyncFilePreview(animate: false);
    }

    private void OnPreviewShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MobileShellViewModel.IsFilePreviewBeside)
            or nameof(MobileShellViewModel.FilePreviewPaneWidth)
            or nameof(MobileShellViewModel.FilePreviewPaneMargin)
            or nameof(MobileShellViewModel.ChatIslandMargin)
            or nameof(MobileShellViewModel.ChatIslandPadding)
            or nameof(MobileShellViewModel.SafeArea))
        {
            SyncFilePreview(animate: true);
        }

        // Another place takes the chat's at once, and so does the chat on the way back.
        if (e.PropertyName == nameof(MobileShellViewModel.IsChatPage))
            SyncFilePreview(animate: false);

        if (e.PropertyName == nameof(MobileShellViewModel.ReservesHingeForNavigation))
            UpdateNavigationLayout();
    }

    private void OnPreviewChatChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MobileChatViewModel.FilePreview) or nameof(MobileChatViewModel.LiveBrowser)
            or nameof(MobileChatViewModel.GitReview) or nameof(MobileChatViewModel.Page) or nameof(MobileChatViewModel.Workspace))
            SyncFilePreview(animate: true);
    }

    private static PaneContent ContentOf(MobileShellViewModel? shell) => shell is { IsChatPage: true } ? PaneContent.Of(shell.Chat) : default;

    private void SyncFilePreview(bool animate)
    {
        var shell = _previewSource;
        // A phone keeps still when its system asks for that. A window's own Workspace slides either way.
        animate &= shell is { IsDesktopHub: true } || !UIMotion.GetIsOff(this);
        var target = ContentOf(shell);
        if (shell is null || target.IsEmpty)
        {
            if (!_shownPreview.IsEmpty && !_previewClosing)
                ClosePreviewPane(animate);
            return;
        }

        var beside = shell.IsFilePreviewBeside;
        if (_shownPreview.IsEmpty || _previewClosing)
        {
            // Opening, or opening again before the last pane had finished leaving.
            var reopening = _previewClosing;
            StopPreviewMotion();
            _previewClosing = false;
            ShowPreview(target);
            PlacePreview(shell, beside, collapsed: animate && beside && !reopening && !shell.IsDesktopHub);
            if (animate && this.IsAttachedToVisualTree())
                PlayPreviewEntrance();
            return;
        }

        var left = PageOf(_shownPreview);
        ShowPreview(target);

        // The same pane after a fold, a rotation or new insets: it lands where the layout now puts it.
        if (beside != _previewBeside)
            StopPreviewMotion();
        PlacePreview(shell, beside, collapsed: false);

        // As the desktop's pages follow one another, on the render thread: what shows next is still being built.
        if (animate && PageOf(target) is var page && page != left)
            SlideFadeEntrance.PlayCompositedFrom(page, offsetY: 0, WorkspaceMotion.PageDuration,
                offsetX: target.IsOverview ? -WorkspaceMotion.PageOffset : WorkspaceMotion.PageOffset);
    }

    private Control PageOf(PaneContent content) => content switch
    {
        { File: not null } => PreviewPane,
        { Browser: not null } => this.FindControl<Panel>("LiveBrowserHost")!,
        { Changes: not null } => ChangesPane,
        { Page: not null } => this.FindControl<Panel>("ChatPageHost")!,
        _ => OverviewPane
    };

    /// <summary>Shows a preview in the pane, and only then lets the one it replaces release its file.</summary>
    private void ShowPreview(PaneContent content)
    {
        var previous = _shownPreview;
        if (previous == content)
            return;

        _shownPreview = content;
        if (!ReferenceEquals(content.Browser, previous.Browser))
            Build("LiveBrowserHost", content.Browser is { } browser
                ? new LiveBrowserView(DesktopBrowserChromeFactory?.Invoke(browser)) { Name = "LiveBrowserPane", DataContext = browser }
                : null);
        if (!ReferenceEquals(content.Page, previous.Page))
            Build("ChatPageHost", content.Page is null ? null : new ChatPageView { DataContext = content.Page });
        // What replaces one still settling waits for the pane to land as well.
        if (!_settlingPreview.IsEmpty && !content.IsEmpty)
        {
            _settlingPreview.Settle(false);
            _settlingPreview = content;
            content.Settle(true);
        }

        if (content.Workspace is not null)
            OverviewPane.DataContext = content.Workspace;
        OverviewPane.IsVisible = content.IsOverview;
        content.File?.Retain();
        PreviewPane.DataContext = content.File;
        PreviewPane.IsVisible = content.File is not null || content.IsEmpty;
        ChangesPane.DataContext = content.Changes;
        ChangesPane.IsVisible = content.Changes is not null;
        previous.File?.Release();

        // Built only once there is one to show.
        void Build(string name, Control? view)
        {
            var host = this.FindControl<Panel>(name)!;
            host.Children.Clear();
            host.IsVisible = view is not null;
            if (view is not null)
                host.Children.Add(view);
        }
    }

    private void PlacePreview(MobileShellViewModel shell, bool beside, bool collapsed)
    {
        var host = PreviewHost;
        var frame = PreviewFrame;
        _previewBeside = beside;
        Grid.SetColumn(host, beside ? 4 : 2);
        var surface = this.FindControl<Island>("FilePreviewSurface");
        surface?.Classes.Set("beside", beside);
        surface?.Classes.Set("leads-back", shell.Chat.LeadsToWorkspace);
        PreviewPane.IsBesideChat = beside;
        PreviewPane.ActsInHeader = shell.IsDesktopHub;
        ChangesPane.CanSplit = !shell.IsDesktopHub;
        // Either way the pane keeps clear of the bars as the chat does; what it shows needs no insets.
        if (beside)
        {
            // The card keeps its final width and slides with the pane's leading edge as the pane grows.
            _previewPaneWidth = shell.FilePreviewPaneWidth;
            frame.Width = _previewPaneWidth;
            frame.HorizontalAlignment = HorizontalAlignment.Left;
            frame.Padding = shell.FilePreviewPaneMargin;
            surface?.ClearValue(Island.FrameProperty);
            // A desktop's window sets its panel's content inside the rim; the island draws the rim over it.
            surface?.SetValue(PaddingProperty, new Thickness(shell.IsDesktopHub ? 1 : 0));
            if (!_previewWidthMoving)
                host.Width = collapsed ? 0 : _previewPaneWidth;
        }
        else
        {
            // Over the chat it lands exactly where the chat is: its island, or the whole pane.
            frame.Width = double.NaN;
            frame.HorizontalAlignment = HorizontalAlignment.Stretch;
            frame.Padding = shell.ChatIslandMargin;
            if (surface is not null)
            {
                surface.Frame = shell.ChatIslandFrame;
                surface.Padding = shell.ChatIslandPadding;
            }
            host.Width = double.NaN;
        }

        host.IsVisible = true;
        // The chat's own sheets open over the chat, which beside a preview is on the leading side, after a list that stayed.
        if (this.FindControl<Panel>("ChatSettingsOverlay") is { } chatSheets)
        {
            chatSheets.HorizontalAlignment = beside ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            chatSheets.Margin = new Thickness(beside ? shell.ListBesidePreview : 0, 0, 0, 0);
        }
        UpdateNavigationLayout();
    }

    private void PlayPreviewEntrance()
    {
        // What arrives while the pane opens waits for it to land before it is built.
        _settlingPreview = _shownPreview;
        _settlingPreview.Settle(true);
        MovePreview(opening: true, EndSettling);
    }

    private void EndSettling()
    {
        _settlingPreview.Settle(false);
        _settlingPreview = default;
    }

    private void ClosePreviewPane(bool animate)
    {
        _previewClosing = true;
        if (!animate || !PreviewHost.IsVisible || !this.IsAttachedToVisualTree())
        {
            FinishPreviewClose();
            return;
        }

        StopPreviewMotion();
        MovePreview(opening: false, FinishPreviewClose);
    }

    private void MovePreview(bool opening, Action completed)
    {
        if (!_previewBeside)
            SlidePreview(opening, completed);
        else if (_previewSource is { IsDesktopHub: true })
            _ = MoveAsWorkspaceAsync(opening, completed);
        else
            AnimatePreviewWidth(opening, completed);
    }

    /// <summary>In a desktop's window: as its own Workspace, while the chat takes its new width at once.</summary>
    private async Task MoveAsWorkspaceAsync(bool opening, Action completed)
    {
        var motion = _workspaceMotion = new CancellationTokenSource();
        SetPreviewMoving(true);
        if (!await (opening
                ? WorkspaceMotion.EnterAsync(PreviewFrame, motion.Token)
                : WorkspaceMotion.LeaveAsync(PreviewFrame, motion.Token)))
            return;

        SetPreviewMoving(false);
        completed();
    }

    private void FinishPreviewClose()
    {
        StopPreviewMotion();
        _previewClosing = false;
        PreviewHost.IsVisible = false;
        PreviewHost.Width = double.NaN;
        ShowPreview(default);
        if (this.FindControl<Panel>("ChatSettingsOverlay") is { } chatSheets)
        {
            chatSheets.HorizontalAlignment = HorizontalAlignment.Right;
            chatSheets.Margin = default;
        }
        UpdateNavigationLayout();
    }

    /// <summary>
    /// Beside the chat: the pane's width follows a frame-locked curve, like the chat list's drawer it
    /// replaces, so the chat narrows and the card slides in on the same frames.
    /// </summary>
    private void AnimatePreviewWidth(bool opening, Action? completed)
    {
        var version = ++_previewMotionVersion;
        var host = PreviewHost;
        var from = double.IsFinite(host.Width) ? host.Width : opening ? 0 : _previewPaneWidth;
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            host.Width = opening ? _previewPaneWidth : 0;
            completed?.Invoke();
            return;
        }

        var duration = opening ? PreviewOpenDuration : PreviewCloseDuration;
        Easing easing = opening ? new CubicEaseOut() : new CubicEaseInOut();
        var started = Stopwatch.GetTimestamp();
        _previewWidthMoving = true;
        SetPreviewMoving(true);
        host.Width = from;

        void Frame(TimeSpan _)
        {
            if (version != _previewMotionVersion)
                return;

            var progress = Math.Clamp(Stopwatch.GetElapsedTime(started) / duration, 0, 1);
            var target = opening ? _previewPaneWidth : 0;
            host.Width = from + (target - from) * easing.Ease(progress);
            if (progress < 1)
            {
                topLevel.RequestAnimationFrame(Frame);
                return;
            }

            // The pane has landed in this frame. What its landing sets off (the chat reflowing at its new
            // width, the file being shown) follows once the frame is drawn, as the drawer's does.
            Dispatcher.UIThread.Post(() =>
            {
                if (version != _previewMotionVersion)
                    return;

                _previewWidthMoving = false;
                SetPreviewMoving(false);
                completed?.Invoke();
            }, DispatcherPriority.Loaded);
        }

        topLevel.RequestAnimationFrame(Frame);
    }

    /// <summary>Over the chat: the page slides in from the trailing edge on the render thread.</summary>
    private void SlidePreview(bool opening, Action? completed)
    {
        var version = ++_previewMotionVersion;
        var frame = PreviewFrame;
        SetPreviewMoving(true);
        if (opening)
        {
            // Off screen until the compositor takes over, so the first frame never flashes it in place.
            frame.Opacity = 0;
        }

        // Measure first: the pane may have only just become visible.
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _previewMotionVersion)
                return;

            var width = (float)Math.Max(1, PreviewHost.Bounds.Width);
            if (ElementComposition.GetElementVisual(frame) is not { } visual)
            {
                frame.Opacity = 1;
                SetPreviewMoving(false);
                completed?.Invoke();
                return;
            }

            visual.Compositor.RequestCompositionUpdate(() =>
            {
                if (version != _previewMotionVersion)
                    return;

                frame.Opacity = 1;
                var slide = visual.Compositor.CreateStableVector3DKeyFrameAnimation();
                Easing easing = opening ? new CubicEaseOut() : new CubicEaseIn();
                slide.Duration = opening ? PreviewOpenDuration : PreviewCloseDuration;
                slide.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                slide.InsertKeyFrame(0, new Vector3D(opening ? width : 0, 0, 0), easing);
                slide.InsertKeyFrame(1, new Vector3D(opening ? 0 : width, 0, 0), easing);
                _previewSlideVisual = visual;
                visual.Translation = default;
                visual.StartAnimation(nameof(CompositionVisual.Translation), slide);
            });

            _previewMotionTimer?.Dispose();
            _previewMotionTimer = DispatcherTimer.RunOnce(() =>
            {
                if (version != _previewMotionVersion)
                    return;
                if (opening)
                    StopPreviewSlide();
                SetPreviewMoving(false);
                completed?.Invoke();
            }, opening ? PreviewOpenDuration : PreviewCloseDuration);
        }, DispatcherPriority.Loaded);
    }

    private void StopPreviewMotion()
    {
        _previewMotionVersion++;
        _previewMotionTimer?.Dispose();
        _previewMotionTimer = null;
        _workspaceMotion?.Cancel();
        _workspaceMotion = null;
        _previewWidthMoving = false;
        StopPreviewSlide();
        WorkspaceMotion.Rest(PreviewFrame);
        SetPreviewMoving(false);
        EndSettling();
    }

    private void StopPreviewSlide()
    {
        if (_previewSlideVisual is not { } visual)
            return;

        _previewSlideVisual = null;
        visual.StopAnimation(nameof(CompositionVisual.Translation));
        // Unchanged values are not sent to the compositor, so the resting value is written twice.
        visual.Translation = new Vector3D(1, 0, 0);
        visual.Translation = default;
    }

    private void SetPreviewMoving(bool moving)
    {
        if (_previewSource is { } shell)
            shell.IsFilePreviewMoving = moving;
        UpdateRetainedPage();
    }

    private void DetachFilePreview()
    {
        if (_previewClosing || !_shownPreview.IsEmpty && ContentOf(_previewSource).IsEmpty)
            FinishPreviewClose();
        else
            StopPreviewMotion();
    }
}
