using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class TranscriptViewportTests
{
    private sealed class TestItem(string id, double height) : TranscriptItem(id)
    {
        public double Height { get; } = height;
    }

    private static TranscriptTurn Turn(int number, double height = 72)
    {
        var turn = new TranscriptTurn($"turn:{number}");
        turn.Items.Add(new TestItem($"item:{number}", height));
        return turn;
    }

    private static ChatViewModel Model(int count)
    {
        var model = new ChatViewModel(new DataStore(new AppData()), TestCopilot.Shared);
        for (var i = 0; i < count; i++) model.TranscriptTurns.Add(Turn(i));
        return model;
    }

    private static (Window Window, TranscriptViewport Viewport, ScrollViewer Viewer) Show(ChatViewModel model,
        double width = 600, Func<TestItem, Control>? template = null)
    {
        var panel = new TranscriptViewport { DataContext = model };
        var shell = new StrataChatShell { Transcript = panel };
        var window = new Window { Width = width, Height = 480, Content = shell };
        window.DataTemplates.Add(new FuncDataTemplate<TestItem>((item, _) => template?.Invoke(item) ?? new Border { Height = item.Height }));
        window.Show();
        window.UpdateLayout();
        return (window, panel, shell.TranscriptScrollViewer!);
    }

    private static async Task Settle(Window window, TranscriptViewport panel)
    {
        for (var i = 0; i < 100; i++)
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            if (!panel.HasPendingWork && panel.IsArrangeValid && panel.Children.Count > 0) return;
            await Task.Delay(5);
        }
        Assert.Fail("The logical viewport did not settle.");
    }

    [Fact]
    public async Task NativePresenter_PreservesFractionalWheelAndDecayingGestureDeltasDuringMotion()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(500);
            var (window, panel, viewer) = Show(model);
            try
            {
                await Settle(window, panel);
                Assert.Same(panel, viewer.Presenter!.Child);
                Assert.Equal(viewer.Presenter.Bounds.Height, panel.Viewport.Height);
                var expected = viewer.Offset.Y;
                var tail = panel.Realized.Last();
                Assert.True(expected > 30000);
                window.MouseWheel(new Point(180, 280), new Vector(0, 0.0075), RawInputModifiers.None);
                expected -= 0.375;
                window.UpdateLayout();
                Assert.Equal(expected, viewer.Offset.Y, 6);
                Assert.Equal(expected, panel.Offset.Y, 6);
                var id = ScrollGestureEventArgs.GetNextFreeId();
                for (var step = 0; step < 30; step++)
                {
                    var delta = -120.25 * Math.Pow(0.91, step);
                    var motion = new ScrollGestureEventArgs(id, new Vector(0, delta));
                    panel.RaiseEvent(motion);
                    expected += delta;
                    window.UpdateLayout();
                    Assert.True(motion.Handled);
                    Assert.False(motion.ShouldEndScrollGesture);
                    Assert.Equal(expected, viewer.Offset.Y, 6);
                    Assert.Equal(expected, panel.Offset.Y, 6);
                    Assert.InRange(panel.Children.Count, 1, 20);
                    await Task.Delay(3);
                }
                Assert.False(tail.IsAttachedToVisualTree());
                Assert.Contains(panel.Realized, c => c.ShowsContent && c.Bounds.Top < 240 && c.Bounds.Bottom >= 240);
                panel.RaiseEvent(new ScrollGestureEndedEventArgs(id));
                await Settle(window, panel);
                Assert.Equal(expected, viewer.Offset.Y, 6);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task HalfPixelScroll_MovesMeasuredTurnsTogetherWithoutChangingTheirSpacing()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(24);
            var (window, panel, viewer) = Show(model, template: _ => new Border { Height = 73 });
            try
            {
                await Settle(window, panel);
                var bottom = panel.LayoutOffset;
                foreach (var distance in new[] { 0.375, 0.5, 0.625, 1.5 })
                {
                    viewer.Offset = viewer.Offset.WithY(bottom - distance);
                    window.UpdateLayout();
                    Assert.Equal(bottom - distance, panel.LayoutOffset, 6);
                    var rows = panel.Realized.Where(c => c.Bounds.Bottom > 0 && c.Bounds.Top < panel.Viewport.Height).ToArray();
                    Assert.True(rows.Length >= 4);
                    for (var i = 1; i < rows.Length; i++)
                        Assert.Equal(TranscriptLayoutMetrics.TurnSpacing, rows[i].Bounds.Top - rows[i - 1].Bounds.Bottom, 6);
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DisjointBurst_ImmediatelyHonorsEveryInputButBuildsOnlyTheWinningBand()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(500);
            var built = new List<TestItem>();
            var (window, panel, viewer) = Show(model, template: item =>
            {
                built.Add(item);
                return new Border { Height = item.Height };
            });
            try
            {
                await Settle(window, panel);
                var shell = (StrataChatShell)window.Content!;
                var generation = shell.ScrollGeneration;
                var tail = panel.Realized.Last();
                var end = viewer.Offset.Y;
                built.Clear();
                for (var i = 0; i < 12; i++)
                {
                    var y = i % 2 == 0 ? 0 : end;
                    viewer.Offset = viewer.Offset.WithY(y);
                    Assert.Equal(y, panel.Offset.Y);
                    Assert.Equal(++generation, shell.ScrollGeneration);
                    Assert.Equal(y == end, shell.IsFollowingTail);
                    // A concurrent update away from both endpoints must not
                    // force the layout of an already superseded seek.
                    if (i == 2) model.TranscriptTurns[250] = Turn(501);
                    Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                    window.UpdateLayout();
                    Assert.Equal(end, panel.LayoutOffset);
                    Assert.Same(tail, panel.Realized.Last());
                    Assert.True(tail.Bounds.Top < panel.Viewport.Height);
                }
                await Settle(window, panel);
                Assert.Empty(built);
                Assert.Same(tail, panel.Realized.Last());

                viewer.Offset = viewer.Offset.WithY(end / 2);
                viewer.Offset = viewer.Offset.WithY(0);
                window.MouseWheel(new Point(160, 250), new Vector(0, -0.0075), RawInputModifiers.None);
                Assert.Equal(0.375, viewer.Offset.Y, 5);
                Assert.False(shell.IsFollowingTail);
                await Settle(window, panel);
                Assert.Equal(0.375, panel.LayoutOffset, 5);
                Assert.False(panel.HasPendingOffset);
                Assert.Contains(model.TranscriptTurns[0].Items[0], built);
                Assert.All(built, item => Assert.Contains(item, model.TranscriptTurns.Take(20).SelectMany(t => t.Items)));

                // A large composer can leave no overlap between the readable
                // pages even though the native viewer overlaps by several DIPs.
                panel.ChromeInsets = new Thickness(0, 0, 0, 230);
                shell.JumpToLatest();
                await Settle(window, panel);
                var bottom = panel.LayoutOffset;
                viewer.Offset = viewer.Offset.WithY(bottom - panel.Viewport.Height + 10);
                window.UpdateLayout();
                Assert.Equal(bottom, panel.LayoutOffset);
                Assert.False(shell.IsFollowingTail);
                await Settle(window, panel);
                Assert.Equal(viewer.Offset.Y, panel.LayoutOffset);
                Assert.True(panel.LayoutOffset < bottom - panel.PageScrollSize.Height);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PendingSeek_YieldsToSemanticLandingThenToNativeMotionAndEndsWithItsSurface()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(400);
            using var replacement = Model(20);
            var (window, panel, viewer) = Show(model);
            try
            {
                await Settle(window, panel);
                var shell = (StrataChatShell)window.Content!;
                viewer.Offset = viewer.Offset.WithY(0);
                var destination = model.TranscriptTurns[200];
                Assert.True(panel.RequestTurn(destination));
                window.UpdateLayout();
                Assert.InRange(Math.Abs(panel.Find(destination)!.Bounds.Top - shell.ReadingLineInset), 0, 1);
                await Settle(window, panel);
                Assert.False(shell.IsFollowingTail);
                Assert.True(panel.RequestTurn(model.TranscriptTurns[300]));
                viewer.Offset = viewer.Offset.WithY(0);
                window.Width += 36;
                await Settle(window, panel);
                Assert.Equal(0, panel.LayoutOffset);
                Assert.Null(panel.Find(model.TranscriptTurns[300]));

                viewer.Offset = viewer.Offset.WithY(viewer.Extent.Height / 2);
                panel.Height = 0;
                window.UpdateLayout();
                Assert.False(panel.HasPendingWork);
                Assert.Empty(panel.Children);
                panel.ClearValue(Control.HeightProperty);
                await Settle(window, panel);
                viewer.Offset = viewer.Offset.WithY(0);
                panel.DataContext = replacement;
                shell.JumpToLatest();
                await Settle(window, panel);
                Assert.Same(replacement.TranscriptTurns[^1], panel.Realized.Last().Turn);
                Assert.Equal(viewer.Extent.Height - viewer.Viewport.Height, panel.LayoutOffset, 5);
                viewer.Offset = viewer.Offset.WithY(0);
                Assert.True(panel.HasPendingWork);
                window.Content = null;
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                Assert.False(panel.HasPendingWork);
                Assert.False(panel.HasPendingOffset);
                Assert.Null(panel.Surface);
                Assert.Empty(panel.Children);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FollowChangesAtTheActualEdge_NotOnCompensationOrAProgrammaticLanding()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(100);
            var (window, panel, viewer) = Show(model);
            try
            {
                await Settle(window, panel);
                var shell = (StrataChatShell)window.Content!;
                var point = new Point(180, 280);
                var end = viewer.Offset.Y;
                shell.PreserveViewport();
                shell.ScrollToVerticalOffset(end - 80);
                var generation = shell.ScrollGeneration;
                shell.ScrollToVerticalOffset(end);
                await Settle(window, panel);
                Assert.False(shell.IsFollowingTail);
                Assert.Equal(generation, shell.ScrollGeneration);
                shell.JumpToLatest();
                var id = ScrollGestureEventArgs.GetNextFreeId();
                panel.RaiseEvent(new ScrollGestureEventArgs(id, new Vector(0, -0.375)));
                panel.RaiseEvent(new ScrollGestureEndedEventArgs(id));
                Assert.False(shell.IsFollowingTail);
                shell.NotifyTranscriptContentChanged();
                window.MouseWheel(point, new Vector(0, -0.005), RawInputModifiers.None);
                await Settle(window, panel);
                Assert.False(shell.IsFollowingTail);
                Assert.True(shell.HasNewContent);
                Assert.Contains(":show-scroll-to-bottom", shell.Classes);
                Assert.Equal(0.125, shell.CurrentDistanceFromBottom, 5);
                generation = shell.ScrollGeneration;
                panel.Realized.First().MinHeight = 210;
                await Settle(window, panel);
                Assert.Equal(generation, shell.ScrollGeneration);
                Assert.False(shell.IsFollowingTail);
                Assert.True(viewer.Offset.Y > end);
                window.MouseWheel(point, new Vector(0, -0.01), RawInputModifiers.None);
                Assert.True(shell.IsFollowingTail);
                Assert.False(shell.HasNewContent);
                Assert.False(shell.TryScrollToVerticalOffset(0, generation));
                await Settle(window, panel);
                Assert.Equal(0, shell.CurrentDistanceFromBottom, 5);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AfterLandingOnAShortLastTurn_AnEarlierVisibleTurnStillExpandsDownward()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(30);
            var (window, panel, _) = Show(model);
            try
            {
                await Settle(window, panel);
                Assert.True(panel.RequestTurn(model.TranscriptTurns[^1]));
                await Settle(window, panel);
                var first = panel.Realized.First(c => c.Bounds.Bottom > 0);
                var top = first.Bounds.Y;
                Assert.True(top < 0);
                first.MinHeight = first.Bounds.Height + 60;
                await Settle(window, panel);
                Assert.Equal(top, first.Bounds.Y, 2);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WheelChainsThroughBothNestedOwners_OnlyOuterMovementCancelsFollow()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(100);
            var inner = new ScrollViewer { Height = 100, Content = new Border { Height = 125 } };
            var middle = new ScrollViewer
            {
                Height = 150,
                Content = new StackPanel { Children = { inner, new Border { Height = 75 } } }
            };
            var (window, panel, viewer) = Show(model, template: item => item.StableId == "item:99" ? middle : new Border { Height = 72 });
            try
            {
                await Settle(window, panel);
                var shell = (StrataChatShell)window.Content!;
                var generation = shell.ScrollGeneration;
                var y = viewer.Offset.Y;
                inner.ScrollToEnd();
                middle.ScrollToEnd();
                window.UpdateLayout();
                Assert.Equal(25, inner.Offset.Y);
                Assert.Equal(25, middle.Offset.Y);
                var point = inner.TranslatePoint(new Point(50, 60), window)!.Value;
                window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.None);
                Assert.Equal(0, inner.Offset.Y);
                Assert.Equal(25, middle.Offset.Y);
                window.UpdateLayout();
                window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.None);
                Assert.Equal(0, middle.Offset.Y);
                Assert.Equal(y, viewer.Offset.Y);
                Assert.Equal(generation, shell.ScrollGeneration);
                Assert.True(shell.IsFollowingTail);
                window.UpdateLayout();
                window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.None);
                Assert.Equal(y - 50, viewer.Offset.Y);
                Assert.False(shell.IsFollowingTail);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.375)]
    public async Task LateFirstRow_KeepsHomeAtTheOriginButPreservesAReaderAwayFromIt(double offset)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(100);
            var first = model.TranscriptTurns[0];
            var second = model.TranscriptTurns[1];
            first.Items[0].IsItemVisible = false;
            var (window, panel, viewer) = Show(model);
            try
            {
                await Settle(window, panel);
                viewer.Offset = viewer.Offset.WithY(offset);
                await Settle(window, panel);
                Assert.Null(panel.Find(first));
                var reader = panel.Find(second)!;
                var top = reader.Bounds.Top;
                first.Items[0].IsItemVisible = true;
                await Settle(window, panel);
                Assert.False(((StrataChatShell)window.Content!).IsFollowingTail);
                if (offset == 0)
                {
                    Assert.Equal(0, viewer.Offset.Y);
                    Assert.Equal(panel.ContentTop, panel.Find(first)!.Bounds.Top);
                }
                else
                {
                    Assert.Equal(top, reader.Bounds.Top);
                    Assert.Equal(offset + panel.Find(first)!.Bounds.Height + TranscriptLayoutMetrics.TurnSpacing, viewer.Offset.Y, 5);
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task EdgeSelection_UsesFixedPointerAndChrome_KeepsThenReleasesOffscreenText(int direction)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(100);
            var (window, panel, viewer) = Show(model, template: item => new SelectableTextBlock
            {
                Text = $"{item.StableId} has selectable text", Height = 72, Padding = new Thickness(8),
                Background = Avalonia.Media.Brushes.Transparent
            });
            try
            {
                var shell = (StrataChatShell)window.Content!;
                shell.Header = new Border { Height = 56 };
                shell.Composer = new Border { Height = 80 };
                shell.ExtendsTranscriptBehindChrome = true;
                await Settle(window, panel);
                viewer.Offset = viewer.Offset.WithY(4000);
                await Settle(window, panel);
                Assert.True(panel.ChromeInsets.Top > 24 && panel.ChromeInsets.Bottom > 24);
                var edge = direction < 0 ? panel.ChromeInsets.Top + 4 : panel.Bounds.Height - panel.ChromeInsets.Bottom - 4;
                var near = panel.Realized.MinBy(control => Math.Abs(control.Bounds.Top + 15 - edge))!;
                viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + near.Bounds.Top + 15 - edge);
                await Settle(window, panel);
                var stop = panel.TranslatePoint(new Point(130, edge), window)!.Value;
                var before = viewer.Offset.Y;
                for (var tick = 0; tick < 50 && window.InputHitTest(stop) is not SelectableTextBlock; tick++) await Frame();
                Assert.IsType<SelectableTextBlock>(window.InputHitTest(stop));
                window.MouseDown(stop, MouseButton.Left);
                window.MouseMove(stop + new Vector(1, 0), RawInputModifiers.LeftMouseButton);
                for (var tick = 0; tick < 4; tick++) await Frame();
                window.MouseUp(stop, MouseButton.Left);
                Assert.Equal(before, viewer.Offset.Y);

                var turn = panel.Realized.First(control => control.Bounds.Top is > 130 and < 230);
                var text = turn.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
                var start = text.TranslatePoint(new Point(42, 15), window)!.Value;
                Assert.True(StrataTextSelection.GetIsSelectionScope(panel));
                Assert.Same(text, window.InputHitTest(start));
                window.MouseDown(start, MouseButton.Left);
                Assert.True(StrataTextSelection.HasActiveSelection(panel), "No selection at the press.");
                window.MouseMove(stop, RawInputModifiers.LeftMouseButton);
                Assert.True(StrataTextSelection.HasActiveSelection(panel), "Lost selection on crossing the first block.");
                Assert.True(StrataTextSelection.GetSelection(panel).Count >= 2, $"Drag {start} to {stop} did not cross blocks.");
                for (var tick = 0; tick < 200 && direction * (viewer.Offset.Y - before) < 300; tick++) await Frame();
                Assert.True(direction * (viewer.Offset.Y - before) >= 300,
                    $"Held edge: {before} -> {viewer.Offset.Y}, {panel.ChromeInsets}, pointer {stop}, panel {panel.Bounds}, selected {StrataTextSelection.GetSelection(panel).Count}");
                var ranges = StrataTextSelection.GetSelection(panel);
                Assert.Contains(ranges, range => range.Block == text);
                Assert.True(ranges.Count >= 5, $"Only {ranges.Count} blocks selected");
                window.MouseUp(stop, MouseButton.Left);
                var released = viewer.Offset.Y;
                await Frame();
                Assert.Equal(released, viewer.Offset.Y);
                var selected = StrataTextSelection.GetSelectedText(panel);
                viewer.Offset = viewer.Offset.WithY(released + direction * 2200);
                await Settle(window, panel);
                Assert.Same(turn, panel.Find(turn.Turn!));
                Assert.Equal(selected, StrataTextSelection.GetSelectedText(panel));
                panel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                await Settle(window, panel);
                Assert.False(StrataTextSelection.HasActiveSelection(panel));
                Assert.False(turn.IsAttachedToVisualTree());
                Assert.Empty(turn.Children);

                async Task Frame()
                {
                    await Task.Delay(9);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    window.UpdateLayout();
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EdgeSelection_ExhaustsNestedClipThenScrollsTranscriptAndStopsOnDetach()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(100);
            var lines = new StackPanel();
            for (var i = 0; i < 7; i++)
                lines.Children.Add(new SelectableTextBlock
                    { Text = $"Nested line {i}", Height = 32, Background = Avalonia.Media.Brushes.Transparent });
            var inner = new ScrollViewer { Height = 120, Content = lines };
            var (window, panel, viewer) = Show(model, template: item => item.StableId == "item:50" ? inner
                : new SelectableTextBlock { Height = 72, Text = item.StableId });
            try
            {
                await Settle(window, panel);
                viewer.Offset = viewer.Offset.WithY(3800);
                await Settle(window, panel);
                var bottom = inner.TranslatePoint(new Point(0, inner.Bounds.Height), viewer)!.Value.Y;
                viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + bottom - viewer.Viewport.Height);
                await Settle(window, panel);
                var before = viewer.Offset.Y;
                var start = lines.Children[0].TranslatePoint(new Point(12, 8), window)!.Value;
                var stop = inner.TranslatePoint(new Point(48, 115), window)!.Value;
                for (var i = 0; i < 50 && window.InputHitTest(start) != lines.Children[0]; i++) await Frame();
                Assert.Same(lines.Children[0], window.InputHitTest(start));
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(stop, RawInputModifiers.LeftMouseButton);
                for (var i = 0; i < 100 && viewer.Offset.Y == before; i++) await Frame();
                Assert.Equal(inner.Extent.Height - inner.Viewport.Height, inner.Offset.Y, 3);
                Assert.True(viewer.Offset.Y > before);
                Assert.True(StrataTextSelection.HasActiveSelection(panel));
                window.Content = null;
                var released = viewer.Offset;
                await Frame();
                Assert.Equal(released, viewer.Offset);
                Assert.False(StrataTextSelection.HasActiveSelection(panel));
                Assert.Empty(panel.Children);
                window.MouseUp(stop, MouseButton.Left);

                async Task Frame()
                {
                    await Task.Delay(9);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    window.UpdateLayout();
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReorderingAndReplacingTurns_KeepsTheVisualOrderAndSurvivingViews()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(5);
            var (window, panel, _) = Show(model);
            try
            {
                await Settle(window, panel);
                var original = panel.Realized.ToDictionary(row => row.Turn!, row => Assert.Single(row.Children));
                var moved = model.TranscriptTurns[1];
                model.TranscriptTurns.Move(1, 3);
                model.TranscriptTurns[0] = Turn(42);
                await Settle(window, panel);
                Assert.Equal(model.TranscriptTurns, panel.Realized.Select(row => row.Turn));
                var rows = panel.Realized.ToArray();
                Assert.Same(moved, rows[3].Turn);
                for (var i = 1; i < rows.Length; i++)
                {
                    Assert.Same(original[rows[i].Turn!], Assert.Single(rows[i].Children));
                    Assert.True(rows[i - 1].Bounds.Bottom <= rows[i].Bounds.Top);
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SameTurnsInTwoWindows_OwnIndependentControlsMeasurementsAndLifetime()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(100);
            var (first, left, _) = Show(model);
            var (second, right, _) = Show(model, 380);
            try
            {
                await Settle(first, left);
                await Settle(second, right);
                var turn = model.TranscriptTurns[^1];
                var a = left.Find(turn)!;
                var b = right.Find(turn)!;
                Assert.NotSame(Assert.Single(a.Children), Assert.Single(b.Children));
                Assert.Same(first, TopLevel.GetTopLevel(a));
                Assert.Same(second, TopLevel.GetTopLevel(b));
                Assert.Empty(ControlAutomationPeer.CreatePeerForElement(left)!.GetChildren());
                Assert.True(turn.IsViewportActive);
                a.MinHeight = 320;
                await Settle(first, left);
                Assert.Equal(320, left.Surface!.Locate(turn)!.Value.Height);
                Assert.Equal(72, right.Surface!.Locate(turn)!.Value.Height);
                first.Content = null;
                Assert.Null(left.Surface);
                Assert.Empty(left.Children);
                Assert.Empty(a.Children);
                Assert.True(turn.IsViewportActive);
                turn.Items.Add(new TestItem("another", 48));
                await Settle(second, right);
                Assert.Same(b, right.Find(turn));
                Assert.Equal(128, b.Bounds.Height);
                Assert.Empty(a.Children);
                Assert.Equal(2, b.Children.Count);
                second.Content = null;
                Assert.False(turn.IsViewportActive);
                Assert.Empty(b.Children);
            }
            finally { first.Close(); second.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ZeroViewport_ReleasesControlsAndRestoresTheReadingAnchor()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(200);
            var (window, panel, viewer) = Show(model);
            try
            {
                await Settle(window, panel);
                viewer.Offset = viewer.Offset.WithY(5000.375);
                await Settle(window, panel);
                var anchor = panel.Realized.First(c => c.Bounds.Bottom > 0);
                var turn = anchor.Turn!;
                var y = anchor.Bounds.Y;
                panel.Height = 0;
                window.UpdateLayout();
                Assert.Empty(panel.Children);
                Assert.False(panel.HasPendingWork);
                model.TranscriptTurns.Insert(0, Turn(300));
                window.UpdateLayout();
                panel.ClearValue(Control.HeightProperty);
                await Settle(window, panel);
                Assert.Equal(y, panel.Find(turn)!.Bounds.Y, 4);
                Assert.False(((StrataChatShell)window.Content!).IsFollowingTail);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ZeroViewportCancelsWork_AndHiddenTurnCanGrowToAManyPageAnswer()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var model = Model(100);
            var (window, panel, viewer) = Show(model);
            try
            {
                panel.Height = 0;
                window.UpdateLayout();
                Assert.False(panel.HasPendingWork);
                Assert.Empty(panel.Children);
                var hidden = Turn(101, 40000);
                hidden.Items[0].IsItemVisible = false;
                model.TranscriptTurns.Add(hidden);
                window.UpdateLayout();
                Assert.False(panel.HasPendingWork);
                panel.ClearValue(Control.HeightProperty);
                await Settle(window, panel);
                Assert.Null(panel.Find(hidden));
                hidden.Items[0].IsItemVisible = true;
                await Settle(window, panel);
                var control = Assert.Single(panel.Realized);
                Assert.Same(hidden, control.Turn);
                Assert.Equal(40000, control.Bounds.Height);
                Assert.Equal(viewer.Extent.Height - viewer.Viewport.Height, viewer.Offset.Y, 5);
                viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y - 20000);
                await Settle(window, panel);
                Assert.Same(control, Assert.Single(panel.Realized));
                Assert.True(control.Bounds.Top < 0 && control.Bounds.Bottom > viewer.Viewport.Height);
                hidden.Items[0].IsItemVisible = false;
                await Settle(window, panel);
                Assert.Null(panel.Find(hidden));
                Assert.True(viewer.Extent.Height < 10000);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }
}
