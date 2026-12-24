using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using Xunit;
using Xunit.Abstractions;

namespace Lumi.Mobile.Tests;

[Collection("Headless mobile UI")]
public sealed class ChatInitialBottomTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ViewportUpdatesReuseTheirCallbackAndInvalidateItForAnotherTurn()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            try
            {
                await OpenChatAsync(model, Guid.NewGuid());
                var transcript = view.FindControl<ItemsControl>("Transcript")!;
                var turn = TurnView(transcript, 23);
                var callbackField = typeof(TranscriptTurnView).GetField("_updateAction",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var callback = Assert.IsType<Action>(callbackField.GetValue(turn));
                for (var update = 0; update < 4; update++)
                {
                    turn.QueueUpdate();
                    await PumpAsync();
                    Assert.Same(callback, callbackField.GetValue(turn));
                }

                turn.QueueUpdate();
                var replacement = model.Chat.Turns[22];
                turn.DataContext = replacement;
                var newCallback = Assert.IsType<Action>(callbackField.GetValue(turn));
                Assert.NotSame(callback, newCallback);
                await PumpAsync();
                Assert.Same(replacement, Assert.IsType<ItemsControl>(turn.Child).DataContext);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EmptyTurnRealizesWhenItsFirstContentArrives()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            try
            {
                var chatId = Guid.NewGuid();
                model.Chat.Reset(chatId, "Starting", isLoading: true);
                var transcript = new RemoteTranscript
                {
                    ChatId = chatId, Revision = 1, IsLatestWindow = true,
                    Status = new RemoteChatStatus { ChatId = chatId, IsBusy = true },
                    Turns = [new() { Id = "starting-turn" }]
                };
                model.Chat.ApplyTranscript(transcript);
                model.Chat.IsLoading = false;
                await PumpAsync();

                transcript.Revision = 2;
                transcript.TotalRawMessageCount = 1;
                transcript.WindowEndMessageIndex = 1;
                transcript.Turns[0].Items.Add(new()
                {
                    Id = "first-answer", Kind = RemoteProtocol.ItemKinds.Assistant,
                    Text = "The first answer arrived."
                });
                model.Chat.ApplyTranscript(transcript);
                await PumpAsync();

                Assert.Contains(view.GetVisualDescendants().OfType<StrataMarkdown>(),
                    markdown => markdown.Markdown == "The first answer arrived.");
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(412)]
    [InlineData(1000)]
    public async Task TranscriptRealizesOnlyNearbyTurnsAndKeepsOffscreenStreamingContent(double width)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = width, Height = 892, Content = view };
            window.Show();
            try
            {
                var initializedAnswers = new HashSet<string>(StringComparer.Ordinal);
                using var subscription = StrataMarkdown.MarkdownProperty.Changed.AddClassHandler<StrataMarkdown>(
                    (markdown, _) =>
                    {
                        if (markdown.Markdown?.StartsWith("### Step ", StringComparison.Ordinal) == true)
                            initializedAnswers.Add(markdown.Markdown);
                    });
                var chatId = Guid.NewGuid();
                await OpenChatAsync(model, chatId);
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var transcript = view.FindControl<ItemsControl>("Transcript")!;
                Assert.Equal(48, model.Chat.Turns.Sum(turn => turn.Items.Count));
                AssertOnlyNearbyTurnsRealized(shell, transcript);
                Assert.True(TurnView(transcript, 23).IsRealized);
                Assert.Null(TurnView(transcript, 0).Child);
                AssertAtBottom(shell, "virtualized initial landing");
                Assert.InRange(initializedAnswers.Count, 1, 8);

                shell.PreserveViewport();
                transcript.ScrollIntoView(0);
                await PumpAsync();
                var first = Assert.IsAssignableFrom<Control>(transcript.ContainerFromIndex(0));
                var readerPosition = first.TranslatePoint(default, shell)!.Value.Y;
                Assert.False(TurnView(transcript, 23).IsRealized);
                AssertOnlyNearbyTurnsRealized(shell, transcript);
                Assert.False(shell.IsFollowingTail);

                const string tail = "## Updated while offscreen\n\nThis answer remains available after scrolling back.";
                Assert.True(model.Chat.ApplyDelta(new RemoteStreamDelta
                {
                    ChatId = chatId, ItemId = "answer-23", Text = tail, Offset = -1
                }));
                await PumpAsync();
                Assert.False(shell.IsFollowingTail);
                Assert.False(TurnView(transcript, 23).IsRealized);
                Assert.InRange(Math.Abs(first.TranslatePoint(default, shell)!.Value.Y - readerPosition), 0, 1);

                shell.JumpToLatest();
                await PumpAsync();
                AssertAtBottom(shell, "return to updated tail");
                var last = Assert.IsAssignableFrom<Control>(transcript.ContainerFromIndex(23));
                Assert.Contains(last.GetVisualDescendants().OfType<StrataMarkdown>(),
                    markdown => markdown.Markdown == tail);
                AssertOnlyNearbyTurnsRealized(shell, transcript);
                Assert.Equal(48, model.Chat.Turns.Sum(turn => turn.Items.Count));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RetainedTurnAppliesNewItemsWhenItReturnsToTheViewport()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            try
            {
                var chatId = Guid.NewGuid();
                await OpenChatAsync(model, chatId);
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var transcript = view.FindControl<ItemsControl>("Transcript")!;
                var tail = TurnView(transcript, 23);
                var retained = Assert.IsType<ItemsControl>(tail.Child);
                var snapshot = Assert.IsType<System.Collections.ObjectModel.ObservableCollection<TranscriptItemViewModel>>(
                    retained.ItemsSource);
                var originalCount = snapshot.Count;

                shell.PreserveViewport();
                transcript.ScrollIntoView(0);
                await PumpAsync();
                Assert.False(tail.IsRealized);

                var update = Transcript(chatId, revision: 2);
                update.Turns[^1].Items.Add(new RemoteTranscriptItem
                {
                    Id = "tail-follow-up",
                    Kind = RemoteProtocol.ItemKinds.Assistant,
                    Text = "An additional answer arrived while this turn was hidden."
                });
                model.Chat.ApplyTranscript(update);
                await PumpAsync();
                Assert.False(tail.IsRealized);
                Assert.Equal(originalCount, snapshot.Count);

                shell.JumpToLatest();
                await PumpAsync();
                Assert.True(tail.IsRealized);
                Assert.Same(retained, tail.Child);
                Assert.Equal(model.Chat.Turns[^1].DisplayItems, snapshot);
                Assert.True(snapshot.Count > originalCount);
                Assert.Contains(tail.GetVisualDescendants().OfType<StrataMarkdown>(),
                    markdown => markdown.Markdown == "An additional answer arrived while this turn was hidden.");
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TranscriptPreparesTurnsAheadOneLayoutAtATimeAndKeepsThemNearby()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            try
            {
                var chatId = Guid.NewGuid();
                model.Chat.Reset(chatId, "Layout-paced preparation", isLoading: true);
                var page = Transcript(chatId);
                foreach (var turn in page.Turns)
                    turn.Items[1].Text = "A short answer.";
                model.Chat.ApplyTranscript(page);
                model.Chat.IsLoading = false;
                await PumpAsync();
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var scroll = shell.TranscriptScrollViewer!;
                var transcript = view.FindControl<ItemsControl>("Transcript")!;
                var viewport = scroll.Viewport.Height;
                var lastVisible = TurnsWithin(scroll, transcript, 0).Last();

                // Preparation is paced by layout, not animation ticks: several layout passes
                // can run before a frame is composed.
                var built = transcript.GetVisualDescendants().OfType<TranscriptTurnView>()
                    .Where(turn => turn.IsRealized).ToHashSet();
                var layouts = 0;
                var totalPrefetched = 0;
                var mostPrefetchedInOneLayout = 0;
                void OnLayoutUpdated(object? sender, EventArgs e)
                {
                    layouts++;
                    var prefetchedInLayout = 0;
                    foreach (var turn in transcript.GetVisualDescendants().OfType<TranscriptTurnView>())
                    {
                        if (!turn.IsRealized)
                            built.Remove(turn);
                        else if (built.Add(turn) && DistanceFromViewport(scroll, turn) > viewport * 0.5)
                        {
                            prefetchedInLayout++;
                            totalPrefetched++;
                        }
                    }
                    mostPrefetchedInOneLayout = Math.Max(mostPrefetchedInOneLayout, prefetchedInLayout);
                }

                view.LayoutUpdated += OnLayoutUpdated;
                shell.PreserveViewport();
                shell.ScrollToVerticalOffset(scroll.Offset.Y - viewport);
                for (var i = 0; i < 4; i++)
                    await PumpAsync();
                view.LayoutUpdated -= OnLayoutUpdated;

                Assert.True(totalPrefetched >= 2,
                    $"Only {totalPrefetched} turns exercised prefetching (viewport {viewport}, layouts {layouts})");
                Assert.Equal(1, mostPrefetchedInOneLayout);
                Assert.All(TurnsWithin(scroll, transcript, 1), turn => Assert.True(turn.IsRealized));
                // A turn that just left the viewport stays built for a quick return.
                Assert.InRange(DistanceFromViewport(scroll, lastVisible), 1, viewport * 1.5);
                Assert.True(lastVisible.IsRealized);
                var retained = Assert.IsType<ItemsControl>(lastVisible.Child);
                var detachments = 0;
                retained.DetachedFromLogicalTree += (_, _) => detachments++;

                shell.ScrollToVerticalOffset(scroll.Offset.Y - 2 * viewport);
                await PumpAsync();
                Assert.True(DistanceFromViewport(scroll, lastVisible) > viewport * 1.5);
                Assert.False(lastVisible.IsRealized);
                Assert.Same(retained, lastVisible.Child);
                Assert.Equal(0, detachments);
                AssertOnlyNearbyTurnsRealized(shell, transcript);

                shell.JumpToLatest();
                await PumpAsync();
                Assert.True(lastVisible.IsRealized);
                Assert.Same(retained, lastVisible.Child);
                Assert.Equal(0, detachments);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    /// <summary>While the user reads, the next turns up are made ready, whether or not the app moves things.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APauseInReadingPreparesTheTurnsFurtherUp(bool motionIsOff)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            UIMotion.SetIsOff(window, motionIsOff);
            window.Show();
            try
            {
                var chatId = Guid.NewGuid();
                model.Chat.Reset(chatId, "A pause", isLoading: true);
                model.Chat.ApplyTranscript(Transcript(chatId));
                model.Chat.IsLoading = false;
                await PumpAsync();
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var scroll = shell.TranscriptScrollViewer!;
                var transcript = view.FindControl<ItemsControl>("Transcript")!;

                shell.PreserveViewport();
                shell.ScrollToVerticalOffset(scroll.Offset.Y - 2 * scroll.Viewport.Height);
                for (var i = 0; i < 40 && FurtherUp() == 0; i++)
                {
                    await Task.Delay(50);
                    await PumpAsync();
                }
                Assert.NotEqual(0, FurtherUp());

                // Beyond the next screen, whose turns are made ready while scrolling.
                int FurtherUp() => transcript.GetVisualDescendants().OfType<TranscriptTurnView>().Count(turn =>
                    turn.IsRealized && DistanceFromViewport(scroll, turn) > scroll.Viewport.Height
                    && turn.TranslatePoint(default, scroll)!.Value.Y < 0);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task OffscreenAnswersYieldBetweenGroupsAndAreWholeWhenReached()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            try
            {
                window.Show();
                var transcript = view.FindControl<ItemsControl>("Transcript")!;
                var scroll = view.FindControl<StrataChatShell>("ChatShell")!.TranscriptScrollViewer!;
                var chat = Transcript(Guid.NewGuid());
                foreach (var turn in chat.Turns)
                    turn.Items[^1].Text += "\n\n```csharp\nreturn true;\n```\n\nAfter the code.";
                TranscriptTurnView? sliced = null;
                void Observe(object? sender, EventArgs args)
                {
                    if (sliced is not null)
                        return;
                    sliced = transcript.GetVisualDescendants().OfType<TranscriptTurnView>().FirstOrDefault(turn =>
                        turn.IsPreparing && DistanceFromViewport(scroll, turn) > 0
                        && turn.GetVisualDescendants().OfType<TranscriptMarkdown>().Any(markdown => markdown.HasUnbuiltGroups));
                    sliced?.BringIntoView();
                }
                view.LayoutUpdated += Observe;
                model.Chat.Reset(chat.ChatId, chat.Title, isLoading: true);
                model.Chat.ApplyTranscript(chat);
                model.Chat.IsLoading = false;
                for (var i = 0; i < 10 && sliced is null; i++)
                    await PumpAsync();
                view.LayoutUpdated -= Observe;
                Assert.NotNull(sliced);
                await PumpAsync();
                Assert.Equal(0, DistanceFromViewport(scroll, sliced));
                Assert.True(sliced.IsRealized);
                Assert.False(Assert.Single(sliced.GetVisualDescendants().OfType<TranscriptMarkdown>()).HasUnbuiltGroups);
                AssertOnlyNearbyTurnsRealized(view.FindControl<StrataChatShell>("ChatShell")!, transcript);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PreparingTurnsAheadWaitsForAMovingDrawer()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            try
            {
                await OpenChatAsync(model, Guid.NewGuid());
                await PumpAsync();
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var scroll = shell.TranscriptScrollViewer!;
                var transcript = view.FindControl<ItemsControl>("Transcript")!;

                model.IsDrawerMoving = true;
                shell.PreserveViewport();
                shell.ScrollToVerticalOffset(scroll.Offset.Y - scroll.Viewport.Height);
                for (var i = 0; i < 2; i++)
                    await PumpAsync();
                Assert.All(TurnsWithin(scroll, transcript, 0.5), turn => Assert.True(turn.IsRealized));
                Assert.Contains(TurnsWithin(scroll, transcript, 1), turn => !turn.IsRealized);

                model.IsDrawerMoving = false;
                for (var i = 0; i < 4; i++)
                    await PumpAsync();
                Assert.All(TurnsWithin(scroll, transcript, 1), turn => Assert.True(turn.IsRealized));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("composer-growth")]
    [InlineData("composer-collapse")]
    [InlineData("markdown-growth")]
    public async Task SwitchedChat_SettlesAtBottomAfterLateLayout(string change)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            try
            {
                await PumpAsync();
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var composer = view.FindControl<StrataChatComposer>("Composer")!;
                await OpenChatAsync(model, Guid.NewGuid());
                shell.PreserveViewport();
                shell.ScrollToVerticalOffset(240);
                await PumpAsync();

                await OpenChatAsync(model, Guid.NewGuid());
                Assert.Equal(48, model.Chat.Turns.Sum(turn => turn.Items.Count));
                Assert.True(view.FindControl<Border>("ChatTranscriptSideInset")!.IsHitTestVisible,
                    $"Drawer moving={model.IsDrawerMoving}, presented={model.IsDrawerPresented}, "
                    + $"loading={model.Chat.IsLoading}, bottom={shell.CurrentDistanceFromBottom}, "
                    + $"ready turns={view.GetVisualDescendants().OfType<TranscriptTurnView>().Count(turn => turn.IsReadyForEntrance)}, "
                    + $"total turns={model.Chat.Turns.Count}");
                AssertAtBottom(shell, "initial landing");

                // These changes happen AFTER the entrance and both initial scroll callbacks.
                // A native editor / composer animation changes the same viewport metrics.
                var viewportBefore = shell.ViewportHeight;
                var extentBefore = shell.ExtentHeight;
                var generation = shell.ScrollGeneration;
                if (change == "composer-growth")
                    composer.Height = composer.Bounds.Height + 32;
                else if (change == "composer-collapse")
                    composer.Height = composer.Bounds.Height - 24;
                else
                    GrowLastMarkdown(view);
                await PumpAsync();
                output.WriteLine(
                    $"{change}: viewport {viewportBefore:F1} -> {shell.ViewportHeight:F1}, "
                    + $"extent {extentBefore:F1} -> {shell.ExtentHeight:F1}, "
                    + $"bottom gap {shell.CurrentDistanceFromBottom:F1}, follow {shell.IsFollowingTail}");
                AssertAtBottom(shell, change);

                // Collapsing a composer clamps the offset upward; it must not be mistaken for
                // a reader leaving the tail, or the next markdown measurement remains above it.
                GrowLastMarkdown(view);
                await PumpAsync();
                output.WriteLine($"After markdown: extent {shell.ExtentHeight:F1}, "
                    + $"bottom gap {shell.CurrentDistanceFromBottom:F1}, follow {shell.IsFollowingTail}");
                Assert.True(shell.ExtentHeight > extentBefore, "The delayed markdown must actually grow.");
                AssertAtBottom(shell, "subsequent markdown layout");
                Assert.Equal(generation, shell.ScrollGeneration);
                Assert.False(shell.HasNewContent);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("touch")]
    [InlineData("wheel")]
    [InlineData("keyboard")]
    public async Task ReadingHistory_CancelsQueuedSettlingAndSurvivesLateLayout(string input)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            try
            {
                var chatId = Guid.NewGuid();
                await OpenChatAsync(model, chatId);
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var scroll = shell.TranscriptScrollViewer!;
                AssertAtBottom(shell, "before reading");
                var initial = CaptureReaderAnchor(view);
                var bottomOffset = shell.VerticalOffset;
                var generation = shell.ScrollGeneration;
                shell.NotifyTranscriptLayoutChanged();
                if (input == "touch")
                {
                    LastMarkdown(view).RaiseEvent(new ScrollGestureEventArgs(
                        ScrollGestureEventArgs.GetNextFreeId(), new Vector(0, -120))
                    {
                        RoutedEvent = InputElement.ScrollGestureEvent
                    });
                }
                else if (input == "wheel")
                {
                    var point = scroll.TranslatePoint(
                        new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2), window)!.Value;
                    window.MouseWheel(point, new Vector(0, 3), RawInputModifiers.None);
                }
                else
                {
                    scroll.RaiseEvent(new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageUp
                    });
                }
                await PumpAsync();
                Assert.True(shell.ScrollGeneration > generation);
                Assert.False(shell.IsFollowingTail);
                var initialY = ReaderAnchorY(view, initial.TurnId);
                output.WriteLine($"Input moved {initial.TurnId} by {initialY - initial.Y:F1} DIP, " +
                    $"offset changed by {shell.VerticalOffset - bottomOffset:F1}, tail gap {shell.CurrentDistanceFromBottom:F1}");
                // Finishing turns above the viewport can increase the absolute offset even
                // on a swipe up. Check what moved on screen and how far we left the tail.
                Assert.True(initialY > initial.Y + 10);
                Assert.True(shell.CurrentDistanceFromBottom > 10);
                if (input == "touch")
                    Assert.InRange(shell.CurrentDistanceFromBottom, 119, 121);
                var readerAnchor = CaptureReaderAnchor(view);

                var composer = view.FindControl<StrataChatComposer>("Composer")!;
                composer.Height = composer.Bounds.Height + 32;
                GrowLastMarkdown(view);
                await PumpAsync();
                Assert.False(shell.IsFollowingTail);
                AssertReaderAnchor(view, readerAnchor);
                Assert.False(shell.HasNewContent); // Layout alone is not unread content.

                var refreshed = Transcript(chatId, revision: 2);
                refreshed.Turns.Add(new RemoteTranscriptTurn
                {
                    Id = "new-turn",
                    Items = [new RemoteTranscriptItem { Id = "new-answer", Text = "New remote answer" }]
                });
                model.Chat.ApplyTranscript(refreshed);
                await PumpAsync();
                Assert.False(shell.IsFollowingTail);
                Assert.True(shell.HasNewContent);
                AssertReaderAnchor(view, readerAnchor);

                model.Chat.ApplyTranscript(Transcript(chatId, revision: 3, latest: false));
                await PumpAsync();
                var pageAnchor = CaptureReaderAnchor(view);
                Assert.False(model.Chat.IsLatestWindow);
                composer.Height += 24;
                GrowLastMarkdown(view);
                await PumpAsync();
                Assert.False(shell.IsFollowingTail);
                AssertReaderAnchor(view, pageAnchor);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NavigationWidthReflow_PreservesExistingScrollIntent(bool readingHistory)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            // Match the drawer's one-time chat-width commitment without depending on its
            // template landmarks, gestures, or transform-only reveal animation.
            var navigationSpace = new Border { Width = 0 };
            var host = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            host.Children.Add(navigationSpace);
            Grid.SetColumn(view, 1);
            host.Children.Add(view);
            var window = new Window { Width = 1024, Height = 892, Content = host };
            window.Show();
            try
            {
                await OpenChatAsync(model, Guid.NewGuid());
                var transcript = Transcript(model.Chat.ChatId, revision: 2);
                foreach (var turn in transcript.Turns)
                {
                    turn.Items[^1].Text += "\n\n"
                        + string.Join(" ", Enumerable.Repeat(
                            "This longer paragraph reflows when the navigation pane reserves chat width.", 16));
                }
                model.Chat.ApplyTranscript(transcript);
                await PumpAsync();
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var scroll = shell.TranscriptScrollViewer!;
                AssertAtBottom(shell, "before navigation");
                if (readingHistory)
                {
                    scroll.RaiseEvent(new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageUp
                    });
                    await PumpAsync();
                    Assert.False(shell.IsFollowingTail);
                    shell.ScrollToVerticalOffset(400);
                    await PumpAsync();
                }

                foreach (var reservedWidth in new[] { 328d, 0d })
                {
                    var widthBefore = scroll.Viewport.Width;
                    var extentBefore = shell.ExtentHeight;
                    var generation = shell.ScrollGeneration;
                    navigationSpace.Width = reservedWidth;
                    await PumpAsync();
                    Assert.NotEqual(widthBefore, scroll.Viewport.Width);
                    Assert.NotEqual(extentBefore, shell.ExtentHeight);
                    output.WriteLine(
                        $"Navigation reservation {reservedWidth:F0}: viewport width "
                        + $"{widthBefore:F1} -> {scroll.Viewport.Width:F1}, extent "
                        + $"{extentBefore:F1} -> {shell.ExtentHeight:F1}, "
                        + $"bottom gap {shell.CurrentDistanceFromBottom:F1}, "
                        + $"reading {readingHistory}, follow {shell.IsFollowingTail}");
                    GrowLastMarkdown(view);
                    await PumpAsync();
                    if (readingHistory)
                    {
                        Assert.False(shell.IsFollowingTail);
                        Assert.True(shell.CurrentDistanceFromBottom > 500,
                            "Navigation width reflow must not snap a history reader to the tail.");
                    }
                    else
                    {
                        AssertAtBottom(shell, "navigation width reflow and late markdown");
                        Assert.Equal(generation, shell.ScrollGeneration);
                    }
                    Assert.False(shell.HasNewContent);
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StartupHandsOffToALaidOutChatOrReleasesTheOfflineScreen()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var network = new PushedNetworkMonitor();
            await using var model = new MobileShellViewModel(store: session.NewStore(), post: action => action(),
                connection: new RemoteConnectionOptions { Network = network });
            model.IsPaired = true;
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            try
            {
                window.Show();
                var id = Guid.NewGuid();
                model.Chat.Reset(id, "Restored chat", isLoading: true);
                var ready = view.WaitForStartupChatAsync(TimeSpan.FromSeconds(10));
                Assert.False(ready.IsCompleted);
                model.Chat.ApplyTranscript(Transcript(id));
                model.Chat.IsLoading = false;
                Assert.False(ready.IsCompleted);
                await ready.WaitAsync(TimeSpan.FromSeconds(5));
                AssertAtBottom(view.FindControl<StrataChatShell>("ChatShell")!, "first frame");
                var transcript = view.FindControl<Border>("ChatTranscriptSideInset")!;
                Assert.True(transcript.IsHitTestVisible);
                Assert.Equal(1, transcript.Opacity);
                Assert.False(StrataTheme.Animation.SlideFadeEntrance.IsCompositedRunning(transcript));

                model.Chat.Reset(Guid.NewGuid(), "No connection", isLoading: true);
                var offline = view.WaitForStartupChatAsync(TimeSpan.FromSeconds(10));
                Assert.False(offline.IsCompleted);
                model.IsConnectionOffline = true;
                await offline.WaitAsync(TimeSpan.FromSeconds(1));
                // Nothing is on its way: the chat isn't on this phone, and says so instead of loading for ever.
                Assert.False(model.Chat.IsLoading);
                Assert.True(model.Chat.IsWaitingForPc);

                // What the phone keeps needs no PC, only its layout; what it doesn't keep isn't waited for.
                var kept = Guid.NewGuid();
                model.IsConnectionOffline = false;
                network.Report(false);
                model.Chat.Reset(kept, "On this phone", isLoading: true);
                Assert.True(view.WaitForStartupChatAsync(TimeSpan.FromSeconds(10)).IsCompleted);
                model.Chat.ShowFromCopy(Transcript(kept));
                var local = view.WaitForStartupChatAsync(TimeSpan.FromSeconds(10));
                Assert.False(local.IsCompleted);
                await local.WaitAsync(TimeSpan.FromSeconds(5));
                AssertAtBottom(view.FindControl<StrataChatShell>("ChatShell")!, "first frame without the PC");
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RapidSwitch_InvalidatesOldLandingAndLetsNewReaderCancelSettling()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(
                store: session.NewStore(), post: action => action());
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            try
            {
                await OpenChatAsync(model, Guid.NewGuid());
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                shell.NotifyTranscriptLayoutChanged();
                var oldGeneration = shell.ScrollGeneration;

                var skippedChat = Guid.NewGuid();
                model.Chat.Reset(skippedChat, "Skipped chat", isLoading: true);
                model.Chat.ApplyTranscript(Transcript(skippedChat));
                model.Chat.IsLoading = false;
                var selectedChat = Guid.NewGuid();
                model.Chat.Reset(selectedChat, "Selected chat", isLoading: true);
                // The old reveal callback must not expose the new, still-loading surface.
                await PumpAsync();
                Assert.False(view.FindControl<Border>("ChatTranscriptSideInset")!.IsHitTestVisible);
                Assert.False(shell.TryScrollToVerticalOffset(100, oldGeneration));

                model.Chat.ApplyTranscript(Transcript(selectedChat));
                model.Chat.IsLoading = false;
                await PumpAsync();
                AssertAtBottom(shell, "selected chat");
                Assert.True(view.FindControl<Border>("ChatTranscriptSideInset")!.IsHitTestVisible);

                shell.NotifyTranscriptLayoutChanged();
                shell.PreserveViewport();
                shell.ScrollToVerticalOffset(300);
                GrowLastMarkdown(view);
                await PumpAsync();
                Assert.False(shell.IsFollowingTail);
                Assert.InRange(shell.VerticalOffset, 299, 301);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SendingAtTheEndOfALongChatAnimatesTheNewBubble()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var handler = new HeldSendHandler();
            await using var model = new MobileShellViewModel(
                client: new Lumi.Mobile.Services.LumiRemoteClient("long-chat", "Long chat", handler),
                store: session.NewStore(), post: action => action());
            model.Client.Configure("http://127.0.0.1:18765", "fixture");
            model.Client.MarkProtocolCompatibleForTests();
            model.IsPaired = model.IsConnected = model.IsHostReady = true;
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            Task? send = null;
            try
            {
                await OpenChatAsync(model, Guid.NewGuid());
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                AssertAtBottom(shell, "before sending");

                model.Chat.PromptText = "A message at the end of a long chat";
                send = model.Chat.SendCommand.ExecuteAsync(null);
                var user = model.Chat.Turns[^1].Items[0];
                Control? host = null;
                var animated = false;
                // Frames without time passing: the entrance must start before the jump to the latest
                // message settles, and must still be running rather than replaced by a plain reveal.
                for (var frame = 0; frame < 8 && !animated; frame++)
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    host ??= view.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
                        .FirstOrDefault(control => ReferenceEquals(control.DataContext, user));
                    animated = host is not null && StrataTheme.Animation.SlideFadeEntrance.IsCompositedRunning(host);
                }
                Assert.NotNull(host);
                Assert.True(animated, $"The sent bubble appeared without its entrance (opacity {host!.Opacity}).");

                await PumpAsync();
                AssertAtBottom(shell, "after sending");
            }
            finally
            {
                handler.Release();
                if (send is not null)
                    await send;
                window.Close();
            }
        }, CancellationToken.None);
    }

    private sealed class HeldSendHandler : System.Net.Http.HttpMessageHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await _release.Task.WaitAsync(cancellationToken);
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent("""{"ok":true}""")
            };
        }
    }

    private static async Task OpenChatAsync(MobileShellViewModel model, Guid chatId)
    {
        model.Chat.Reset(chatId, "Bottom settling", isLoading: true);
        model.Chat.ApplyTranscript(Transcript(chatId));
        model.Chat.IsLoading = false;
        await PumpAsync();
    }

    private static RemoteTranscript Transcript(Guid chatId, long revision = 1, bool latest = true) => new()
    {
        ChatId = chatId,
        Title = "Bottom settling",
        Revision = revision,
        WindowStartMessageIndex = latest ? 96 : 48,
        WindowEndMessageIndex = latest ? 144 : 96,
        TotalRawMessageCount = 144,
        HasEarlierMessages = true,
        HasLaterMessages = !latest,
        IsLatestWindow = latest,
        Status = new RemoteChatStatus { ChatId = chatId },
        Turns = Enumerable.Range(0, 24).Select(index => new RemoteTranscriptTurn
        {
            Id = $"turn-{index}",
            Items =
            [
                new RemoteTranscriptItem
                {
                    Id = $"user-{index}",
                    Kind = RemoteProtocol.ItemKinds.User,
                    Text = $"Explain step {index}."
                },
                new RemoteTranscriptItem
                {
                    Id = $"answer-{index}",
                    Kind = RemoteProtocol.ItemKinds.Assistant,
                    Text = $"### Step {index}\n\nA **multi-line answer** that wraps on a phone "
                        + "and uses the actual markdown template rather than fixed-height rows.\n\n"
                        + "- First detail\n- Second detail with `inline code`."
                }
            ]
        }).ToList()
    };

    private static void GrowLastMarkdown(ChatDetailView view)
    {
        var markdown = LastMarkdown(view);
        // Change the measured child without another ViewModel notification, as with late content
        // measurement. The shell must observe the resulting extent, not rely on caller timing.
        markdown.Markdown += "\n\nAnother paragraph measured after the initial layout."
            + "\n\n- A late detail\n- One more late detail";
    }

    private static StrataMarkdown LastMarkdown(ChatDetailView view)
    {
        var scroll = view.FindControl<StrataChatShell>("ChatShell")!.TranscriptScrollViewer!;
        return scroll.GetVisualDescendants().OfType<StrataMarkdown>()
            .Where(control => control.IsEffectivelyVisible)
            .OrderBy(control => control.TranslatePoint(default, scroll)!.Value.Y)
            .Last();
    }

    private static double DistanceFromViewport(ScrollViewer scroll, TranscriptTurnView turn)
    {
        var top = turn.TranslatePoint(default, scroll)!.Value.Y;
        var bottom = top + turn.Bounds.Height;
        return bottom < 0 ? -bottom : top > scroll.Viewport.Height ? top - scroll.Viewport.Height : 0;
    }

    private static List<TranscriptTurnView> TurnsWithin(ScrollViewer scroll, ItemsControl transcript, double band) =>
        transcript.GetVisualDescendants().OfType<TranscriptTurnView>()
            .Where(turn => DistanceFromViewport(scroll, turn) <= scroll.Viewport.Height * band)
            .OrderBy(turn => turn.TranslatePoint(default, scroll)!.Value.Y)
            .ToList();

    /// <summary>
    /// Turns are built ahead of the viewport and hidden past 1.5 viewports. Hidden retained content
    /// does not participate in layout; its host keeps the reserved height.
    /// </summary>
    private static void AssertOnlyNearbyTurnsRealized(StrataChatShell shell, ItemsControl transcript)
    {
        var scroll = shell.TranscriptScrollViewer!;
        var band = scroll.Viewport.Height * 1.5;
        var turns = transcript.GetVisualDescendants().OfType<TranscriptTurnView>().ToList();
        var realized = turns.Where(turn => turn.IsRealized).ToList();
        Assert.NotEmpty(realized);
        Assert.True(realized.Count < turns.Count, $"all {turns.Count} turns are built");
        foreach (var turn in realized)
        {
            var top = turn.TranslatePoint(default, scroll)!.Value.Y;
            Assert.True(top + turn.Bounds.Height >= -band && top <= scroll.Viewport.Height + band,
                $"a turn {top:F0} DIP from the viewport top is built (viewport {scroll.Viewport.Height:F0})");
        }
    }

    private static TranscriptTurnView TurnView(ItemsControl transcript, int index) =>
        transcript.ContainerFromIndex(index)!.GetVisualDescendants().OfType<TranscriptTurnView>().Single();

    private (string TurnId, double Y) CaptureReaderAnchor(ChatDetailView view)
    {
        var scroll = view.FindControl<StrataChatShell>("ChatShell")!.TranscriptScrollViewer!;
        var transcript = view.FindControl<ItemsControl>("Transcript")!;
        var anchor = transcript.GetRealizedContainers()
            .Select(control => (Control: control, Y: control.TranslatePoint(default, scroll)!.Value.Y))
            .Where(item => item.Y < scroll.Viewport.Height && item.Y + item.Control.Bounds.Height > 0)
            .OrderBy(item => item.Y)
            .First();
        var id = ((TranscriptTurnViewModel)anchor.Control.DataContext!).Id;
        output.WriteLine($"Reader {id}: y={anchor.Y:F1}, offset={scroll.Offset.Y:F1}, " +
            $"extent={scroll.Extent.Height:F1}, anchor={(scroll.CurrentAnchor?.DataContext as TranscriptTurnViewModel)?.Id}");
        return (id, anchor.Y);
    }

    private static double ReaderAnchorY(ChatDetailView view, string turnId)
    {
        var scroll = view.FindControl<StrataChatShell>("ChatShell")!.TranscriptScrollViewer!;
        var anchor = view.FindControl<ItemsControl>("Transcript")!.GetRealizedContainers()
            .Single(control => control.DataContext is TranscriptTurnViewModel turn && turn.Id == turnId);
        return anchor.TranslatePoint(default, scroll)!.Value.Y;
    }

    private void AssertReaderAnchor(ChatDetailView view, (string TurnId, double Y) expected)
    {
        var scroll = view.FindControl<StrataChatShell>("ChatShell")!.TranscriptScrollViewer!;
        // Estimated heights outside a virtualized viewport may change its numeric offset.
        // The reader's actual message must stay at the same screen position.
        var y = ReaderAnchorY(view, expected.TurnId);
        output.WriteLine($"Reader {expected.TurnId}: y={y:F1} (was {expected.Y:F1}), offset={scroll.Offset.Y:F1}, " +
            $"extent={scroll.Extent.Height:F1}, anchor={(scroll.CurrentAnchor?.DataContext as TranscriptTurnViewModel)?.Id}");
        Assert.InRange(Math.Abs(y - expected.Y), 0, 1);
    }

    private static void AssertAtBottom(StrataChatShell shell, string stage)
    {
        Assert.True(shell.ExtentHeight > shell.ViewportHeight);
        Assert.True(shell.IsFollowingTail, $"{stage}: layout incorrectly cancelled follow");
        Assert.True(shell.CurrentDistanceFromBottom <= 1,
            $"{stage}: bottom gap {shell.CurrentDistanceFromBottom:F1} DIP "
            + $"(extent {shell.ExtentHeight:F1}, viewport {shell.ViewportHeight:F1}, offset {shell.VerticalOffset:F1})");
    }

    private static async Task PumpAsync()
    {
        // Allow StrataMarkdown's append throttle and the real mobile entrance to advance.
        await Task.Delay(100);
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }
}
