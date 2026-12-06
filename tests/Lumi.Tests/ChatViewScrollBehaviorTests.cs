using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Lumi.Views;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ChatViewScrollBehaviorTests
{
    [Theory]
    [InlineData(1400)]
    [InlineData(600)]
    public async Task ComposerFrost_IsAPaneThatOnlyFrostsHistoryBeneathTheStack(double width)
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat();
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                    ShowAnimations = false
                }
            };
            data.Chats.Add(chat);
            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window { Width = width, Height = 820, Content = view };

            window.Show();
            try
            {
                await PumpAsync();
                await PumpAsync();
                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() =>
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    return !viewModel.IsChatSurfaceLoading
                        && view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null;
                }, 10_000);
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var scroll = shell.TranscriptScrollViewer!;
                var transcript = view.FindControl<TranscriptItemsControl>("Transcript")!;
                var composer = view.FindControl<StrataChatComposer>("Composer")!;
                var container = view.FindControl<StackPanel>("ComposerContainer")!;
                var pane = view.FindControl<StrataBackdropBlur>("ComposerEdgeMaterial")!;
                var host = shell.GetVisualDescendants().OfType<Border>().Single(part => part.Name == "PART_ComposerHost");
                var scrollContent = shell.GetVisualDescendants().OfType<Border>()
                    .Single(part => part.Name == "PART_ScrollContent");
                var cardFrost = composer.GetVisualDescendants().OfType<StrataBackdropBlur>()
                    .Single(control => control.Name == "PART_Backdrop");
                container.Transitions = null;
                // Measure only after the chat-open reveal has finished moving the transcript.
                await WaitUntilAsync(() =>
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    return transcript.Opacity == 1
                        && (transcript.RenderTransform?.Value ?? Matrix.Identity).IsIdentity;
                }, 10_000);

                double Top(Visual visual) => visual.TranslatePoint(default, view)!.Value.Y;

                void AssertPane()
                {
                    // The conversation column widened by its soft edge, so no content sits in the feather and
                    // nothing passes beside the composer unfrosted.
                    Assert.Equal(48, pane.HorizontalFadeLength);
                    Assert.Equal(transcript.Bounds.Width + 2 * pane.HorizontalFadeLength, pane.Bounds.Width, 1);
                    Assert.Equal(transcript.TranslatePoint(default, view)!.Value.X - pane.HorizontalFadeLength,
                        pane.TranslatePoint(default, view)!.Value.X, 1);
                    // From the line where the newest message rests down to the island's bottom edge.
                    Assert.Equal(Top(host) - scrollContent.Padding.Bottom, Top(pane), 1);
                    Assert.Equal(Top(shell) + shell.Bounds.Height, Top(pane) + pane.Bounds.Height, 1);
                    // No tint and no colour shift: frost over the empty canvas is the canvas itself.
                    Assert.Equal(1, pane.Saturation);
                    Assert.Equal(StrataBackdropFade.Top, pane.Fade);
                    Assert.True(pane.SamplesBeyondEdges);
                    Assert.False(pane.IsHitTestVisible);
                }

                void AssertAtRest()
                {
                    // The newest message rests above the pane, and neither glass spends a blur.
                    var restingBottom = Top(transcript) + transcript.Bounds.Height;
                    Assert.True(restingBottom <= Top(pane) + 0.5,
                        $"The newest message rests at {restingBottom:0.##}, below the pane's top at {Top(pane):0.##}.");
                    Assert.Equal(0, pane.BlurRadius);
                    Assert.Equal(0, cardFrost.BlurRadius);
                }

                shell.JumpToLatest();
                await PumpAsync();
                AssertPane();
                AssertAtRest();

                scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y - 220);
                await WaitUntilAsync(() => shell.IsContentUnderComposer);
                Assert.Equal(24, pane.BlurRadius);
                Assert.Equal(14, cardFrost.BlurRadius);
                AssertPane();

                window.Width = width == 1400 ? 600 : 1400;
                window.UpdateLayout();
                await PumpAsync();
                AssertPane();

                var previousHeight = container.Bounds.Height;
                viewModel.PromptText = string.Join("\n", Enumerable.Repeat("A taller composer draft", 6));
                await PumpAsync();
                Assert.True(container.Bounds.Height > previousHeight);
                AssertPane();

                viewModel.PromptText = string.Empty;
                shell.JumpToLatest();
                await PumpAsync();
                await PumpAsync();
                AssertPane();
                AssertAtRest();
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CurrentChatMetadataRefresh_DoesNotReenterFollowMode()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat();
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await PumpAsync();

                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);
                var transcript = Assert.IsType<TranscriptItemsControl>(view.FindControl<TranscriptItemsControl>("Transcript"));

                // The chat-open reveal moves the transcript independently of metadata refresh.
                await WaitUntilAsync(() =>
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    return !viewModel.IsChatSurfaceLoading
                        && transcript.Opacity == 1
                        && (transcript.RenderTransform?.Value ?? Matrix.Identity).IsIdentity;
                }, 10_000);

                shell.JumpToLatest();
                await PumpAsync();

                Assert.True(scrollViewer.Extent.Height > scrollViewer.Viewport.Height);

                var bottomOffset = scrollViewer.Offset.Y;
                scrollViewer.Offset = scrollViewer.Offset.WithY(Math.Max(0, bottomOffset - 220));
                await PumpAsync();
                // The turns the scroll brought into view are realized first, so only the refresh could move them.
                await Task.Delay(TranscriptItemsControl.ScrollIdleRealizationDelay + TimeSpan.FromMilliseconds(30));
                await SettleAsync(viewModel);

                Assert.False(shell.IsFollowingTail);
                var readerAnchor = CaptureVisibleTurnAnchor(view, scrollViewer);
                Assert.NotNull(readerAnchor);

                viewModel.SetProjectId(Guid.NewGuid());
                await PumpAsync();
                await PumpAsync();

                Assert.False(shell.IsFollowingTail);
                var refreshedY = GetTurnViewportY(view, scrollViewer, readerAnchor!.Value.StableId);
                Assert.NotNull(refreshedY);
                Assert.InRange(Math.Abs(refreshedY.Value - readerAnchor.Value.ViewportY), 0, 2.0);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CompletedAssistantTailWhileScrolledUp_RemountsWhenBusyEndsWithoutRepinning()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 28);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await PumpAsync();

                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);
                var transcript = Assert.IsType<TranscriptItemsControl>(view.FindControl<TranscriptItemsControl>("Transcript"));

                // Measure scroll stability only after the chat-open reveal has finished moving the transcript.
                await WaitUntilAsync(() =>
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    return !viewModel.IsChatSurfaceLoading
                        && transcript.Opacity == 1
                        && (transcript.RenderTransform?.Value ?? Matrix.Identity).IsIdentity;
                });

                shell.JumpToLatest();
                await PumpAsync();

                Assert.True(scrollViewer.Extent.Height > scrollViewer.Viewport.Height);

                var bottomOffset = scrollViewer.Offset.Y;
                scrollViewer.Offset = scrollViewer.Offset.WithY(Math.Max(0, bottomOffset - 220));
                await WaitUntilAsync(() => !shell.IsFollowingTail && !shell.IsPinnedToBottom);
                var readerAnchor = CaptureVisibleTurnAnchor(view, scrollViewer);
                Assert.NotNull(readerAnchor);

                viewModel.StatusText = "Generating...";
                viewModel.IsBusy = true;
                await PumpAsync();

                var assistantTurn = CreateCompletedAssistantTailTurn();
                var typingTurn = viewModel.TranscriptTurns.FirstOrDefault(static turn => turn.StableId == "turn:typing");
                var typingIndex = typingTurn is null ? -1 : viewModel.TranscriptTurns.IndexOf(typingTurn);

                if (typingIndex >= 0)
                    viewModel.TranscriptTurns.Insert(typingIndex, assistantTurn);
                else
                    viewModel.TranscriptTurns.Add(assistantTurn);

                await PumpAsync();

                viewModel.IsBusy = false;

                await WaitUntilAsync(() =>
                    viewModel.MountedTranscriptTurns.Any(turn => turn.StableId == assistantTurn.StableId));

                Assert.False(shell.IsPinnedToBottom);
                var completedY = GetTurnViewportY(view, scrollViewer, readerAnchor!.Value.StableId);
                Assert.NotNull(completedY);
                Assert.InRange(Math.Abs(completedY.Value - readerAnchor.Value.ViewportY), 0, 2.0);
                Assert.Equal(assistantTurn.StableId, viewModel.MountedTranscriptTurns[^1].StableId);
            }
            finally
            {
                viewModel.IsBusy = false;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AssistantCompletionDuringScrollbarDrag_DoesNotMoveReaderViewport()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 36);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await PumpAsync();

                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);

                shell.JumpToLatest();
                await PumpAsync();
                await PumpAsync();

                viewModel.StatusText = "Generating...";
                viewModel.IsBusy = true;
                await PumpAsync();

                // The rail is the transcript's scrollbar: grab its thumb and start dragging.
                var thumbCenter = GetRailThumbCenter(window, shell);
                window.MouseDown(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(thumbCenter - new Vector(0, 8), RawInputModifiers.LeftMouseButton);
                await PumpAsync();

                var readerOffset = Math.Max(0, scrollViewer.Offset.Y - 320);
                scrollViewer.Offset = scrollViewer.Offset.WithY(readerOffset);
                await WaitUntilAsync(() => !shell.IsFollowingTail);
                readerOffset = scrollViewer.Offset.Y;

                var assistantTurn = CreateCompletedAssistantTailTurn("turn:test-drag-completed-assistant");
                var typingTurn = viewModel.TranscriptTurns.FirstOrDefault(static turn => turn.StableId == "turn:typing");
                var typingIndex = typingTurn is null ? -1 : viewModel.TranscriptTurns.IndexOf(typingTurn);
                if (typingIndex >= 0)
                    viewModel.TranscriptTurns.Insert(typingIndex, assistantTurn);
                else
                    viewModel.TranscriptTurns.Add(assistantTurn);

                viewModel.IsBusy = false;

                await WaitUntilAsync(() =>
                    viewModel.MountedTranscriptTurns.Any(turn => turn.StableId == assistantTurn.StableId));

                Assert.False(shell.IsFollowingTail);
                Assert.False(shell.IsPinnedToBottom);
                Assert.InRange(Math.Abs(scrollViewer.Offset.Y - readerOffset), 0, 2.0);

                window.MouseUp(thumbCenter, MouseButton.Left, RawInputModifiers.None);
            }
            finally
            {
                viewModel.IsBusy = false;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StreamingTailWhileFollowing_RemountsDuringTransientUnpin()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 28);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await PumpAsync();

                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                shell.JumpToLatest();
                await PumpAsync();

                Assert.True(shell.IsFollowingTail);

                // Layout growth can temporarily move the viewport outside the bottom tolerance even
                // though the shell still intends to follow. Reproduce that brief state deterministically.
                viewModel.UpdateTranscriptScrollState(
                    isFollowingTail: true,
                    isPinnedToBottom: false,
                    distanceFromBottom: 240);
                var beforeAppend = viewModel.CaptureTranscriptDiagnostics();
                Assert.False(beforeAppend.IsPinnedToBottom);

                TranscriptTurn? assistantTurn = null;
                TranscriptWindowDiagnosticsSnapshot afterAppend = default;
                for (var i = 0; i < 4 && afterAppend.TotalPageCount <= beforeAppend.TotalPageCount; i++)
                {
                    assistantTurn = CreateCompletedAssistantTailTurn($"turn:test-streaming-tail:{i}");
                    viewModel.TranscriptTurns.Add(assistantTurn);
                    afterAppend = viewModel.CaptureTranscriptDiagnostics();
                }

                await PumpAsync();

                Assert.NotNull(assistantTurn);
                Assert.True(afterAppend.TotalPageCount > beforeAppend.TotalPageCount);
                Assert.True(shell.IsFollowingTail);
                Assert.Contains(
                    viewModel.MountedTranscriptTurns,
                    turn => turn.StableId == assistantTurn.StableId);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ScrollbarThumbDrag_DoesNotMutateStableTranscriptMembership()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 36);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await PumpAsync();

                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);

                shell.JumpToLatest();
                await PumpAsync();
                await PumpAsync();

                Assert.True(scrollViewer.Extent.Height > scrollViewer.Viewport.Height);
                Assert.Equal(viewModel.TranscriptTurns.Count, viewModel.MountedTranscriptTurns.Count);

                var mountedBefore = viewModel.MountedTranscriptTurns
                    .Select(static turn => turn.StableId)
                    .ToArray();

                // The rail is the transcript's scrollbar: drag its thumb.
                var thumbCenter = GetRailThumbCenter(window, shell);
                window.MouseDown(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(thumbCenter - new Vector(0, 8), RawInputModifiers.LeftMouseButton);
                await PumpAsync();

                scrollViewer.Offset = scrollViewer.Offset.WithY(0);
                await PumpAsync();
                await PumpAsync();

                Assert.Equal(
                    mountedBefore,
                    viewModel.MountedTranscriptTurns.Select(static turn => turn.StableId).ToArray());

                window.MouseUp(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                await PumpAsync();
                Assert.Equal(
                    mountedBefore,
                    viewModel.MountedTranscriptTurns.Select(static turn => turn.StableId).ToArray());

                shell.JumpToLatest();
                await PumpAsync();
                await PumpAsync();

                var mountedBeforeCaptureLost = viewModel.MountedTranscriptTurns
                    .Select(static turn => turn.StableId)
                    .ToArray();
                thumbCenter = GetRailThumbCenter(window, shell);
                window.MouseDown(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(thumbCenter - new Vector(0, 8), RawInputModifiers.LeftMouseButton);
                await PumpAsync();

                scrollViewer.Offset = scrollViewer.Offset.WithY(0);
                await PumpAsync();
                await PumpAsync();

                Assert.Equal(
                    mountedBeforeCaptureLost,
                    viewModel.MountedTranscriptTurns.Select(static turn => turn.StableId).ToArray());

                var rail = shell.TranscriptRail!;
                rail.RaiseEvent(new PointerCaptureLostEventArgs(rail, null!));
                await PumpAsync();
                Assert.Equal(
                    mountedBeforeCaptureLost,
                    viewModel.MountedTranscriptTurns.Select(static turn => turn.StableId).ToArray());
                window.MouseUp(thumbCenter, MouseButton.Left, RawInputModifiers.None);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ScrollingTopToBottom_KeepsActualTailMountedAndRestoresFollowMode()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 80);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await PumpAsync();

                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);

                shell.JumpToLatest();
                await PumpAsync();
                await PumpAsync();

                var actualTail = viewModel.TranscriptTurns[^1];
                Assert.Same(actualTail, viewModel.MountedTranscriptTurns[^1]);

                shell.PreserveViewport();
                scrollViewer.Offset = scrollViewer.Offset.WithY(0);
                await PumpAsync();
                await PumpAsync();

                Assert.False(shell.IsFollowingTail);
                Assert.Contains(actualTail, viewModel.MountedTranscriptTurns);
                Assert.Same(actualTail, viewModel.MountedTranscriptTurns[^1]);

                var wheelPoint = GetCenterPoint(window, scrollViewer);
                for (var attempt = 0; attempt < 20 && (!shell.IsFollowingTail || !shell.IsPinnedToBottom); attempt++)
                {
                    scrollViewer.Offset = scrollViewer.Offset.WithY(
                        Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height));
                    window.MouseWheel(wheelPoint, new Vector(0, -1), RawInputModifiers.None);
                    await PumpAsync();
                }

                Assert.True(
                    shell.IsFollowingTail,
                    $"Tail return did not restore follow mode. offset={scrollViewer.Offset.Y:F1}, "
                    + $"max={Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height):F1}, "
                    + $"distance={shell.CurrentDistanceFromBottom:F1}, "
                    + $"hasUnmountedTail={viewModel.HasUnmountedTranscriptTail}, "
                    + $"topSpacer={viewModel.TranscriptTopSpacerHeight:F1}, "
                    + $"bottomSpacer={viewModel.TranscriptBottomSpacerHeight:F1}");
                Assert.True(shell.IsPinnedToBottom);

                await WaitUntilAsync(() =>
                {
                    var itemsHost = view.FindControl<TranscriptItemsControl>("Transcript")?.ItemsPanelRoot;
                    return itemsHost?.GetVisualDescendants()
                        .OfType<TranscriptTurnControl>()
                        .Any(control => ReferenceEquals(control.Turn, actualTail) && control.Bounds.Height > 0) == true;
                });
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ContinuousScrollWhileTurnsRealize_PreservesVisibleAnchor()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 80);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await PumpAsync();

                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);
                var transcript = Assert.IsType<TranscriptItemsControl>(view.FindControl<TranscriptItemsControl>("Transcript"));

                // Settle only the chat-open reveal, before scrolling queues the realization work under test.
                await WaitUntilAsync(() =>
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    return !viewModel.IsChatSurfaceLoading
                        && transcript.Opacity == 1
                        && (transcript.RenderTransform?.Value ?? Matrix.Identity).IsIdentity;
                }, 10_000);

                shell.JumpToLatest();
                await PumpAsync();

                shell.PreserveViewport();
                var middleOffset = Math.Max(0, (scrollViewer.Extent.Height - scrollViewer.Viewport.Height) * 0.55);
                scrollViewer.Offset = scrollViewer.Offset.WithY(middleOffset);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                transcript.RealizeCurrentViewportNow();
                await WaitUntilAsync(() => !TranscriptRealizationScheduler.Instance.HasPendingWork);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);

                // Put the top of what shows mid-screen: above it, turns whose content is not shown yet, reserving
                // estimated heights, as scrolling up brings them into view.
                var topShown = transcript.ItemsPanelRoot!.GetVisualDescendants().OfType<TranscriptTurnControl>().First(static control => control.ShowsContent);
                scrollViewer.Offset = scrollViewer.Offset.WithY(Math.Max(0,
                    scrollViewer.Offset.Y + topShown.TranslatePoint(default, scrollViewer)!.Value.Y - scrollViewer.Viewport.Height / 2));
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);

                var anchor = CaptureShownTurnAnchor(view, scrollViewer);
                Assert.NotNull(anchor);
                Assert.NotNull(scrollViewer.CurrentAnchor);
                Assert.Contains(GetVisibleTurnControls(view, scrollViewer), control =>
                    !control.ShowsContent && control.TranslatePoint(default, scrollViewer)!.Value.Y < anchor!.Value.ViewportY);

                var realizationBefore = TranscriptRealizationScheduler.CaptureDiagnostics();
                transcript.RealizeCurrentViewportNow();
                Assert.True(TranscriptRealizationScheduler.Instance.HasPendingWork);
                await WaitUntilAsync(() => !TranscriptRealizationScheduler.Instance.HasPendingWork);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                var realizationAfter = TranscriptRealizationScheduler.CaptureDiagnostics();

                var settledY = GetTurnViewportY(view, scrollViewer, anchor!.Value.StableId);
                Assert.NotNull(settledY);
                Assert.False(shell.IsFollowingTail);
                Assert.True(realizationAfter.RealizeCount > realizationBefore.RealizeCount);
                // What showed stays where it was while the turns above it realize and take their real heights.
                Assert.InRange(Math.Abs(settledY.Value - anchor.Value.ViewportY), 0, 2.0);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StableTranscript_MountsEveryTurnAndRealizesOnlyViewportContent()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 80);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await viewModel.LoadChatAsync(chat);
                var transcript = Assert.IsType<TranscriptItemsControl>(view.FindControl<TranscriptItemsControl>("Transcript"));
                await WaitUntilAsync(() =>
                    view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null
                    && transcript.ItemsPanelRoot?.GetVisualDescendants().OfType<TranscriptTurnControl>().Any() == true);
                transcript.RealizeCurrentViewportNow();
                await PumpUntilAsync(
                    () => viewModel.MountedTranscriptTurns.Any(static turn => turn.RealizedItemsHost is not null)
                        && !TranscriptRealizationScheduler.Instance.HasPendingWork,
                    maxPumps: 20);

                Assert.Equal(viewModel.TranscriptTurns.Count, viewModel.MountedTranscriptTurns.Count);
                Assert.Equal(0, viewModel.TranscriptTopSpacerHeight);
                Assert.Equal(0, viewModel.TranscriptBottomSpacerHeight);
                var realizedAtTail = viewModel.MountedTranscriptTurns.Count(static turn => turn.RealizedItemsHost is not null);
                Assert.InRange(realizedAtTail, 1, viewModel.MountedTranscriptTurns.Count);

                var tail = viewModel.TranscriptTurns[^1];
                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);
                shell.PreserveViewport();
                scrollViewer.Offset = scrollViewer.Offset.WithY(
                    Math.Max(0, (scrollViewer.Extent.Height - scrollViewer.Viewport.Height) * 0.5));

                await PumpAsync();
                transcript.RealizeCurrentViewportNow();
                await WaitUntilAsync(() => !TranscriptRealizationScheduler.Instance.HasPendingWork);
                Assert.Contains(tail, viewModel.MountedTranscriptTurns);
                var tailControl = transcript.ItemsPanelRoot?.GetVisualDescendants()
                    .OfType<TranscriptTurnControl>()
                    .FirstOrDefault(control => ReferenceEquals(control.Turn, tail));
                Assert.NotNull(tailControl);
                Assert.False(tailControl.IsViewportActive);
                Assert.Null(tailControl.Content);

                var visibleAnchor = CaptureVisibleTurnAnchor(view, scrollViewer);
                Assert.NotNull(visibleAnchor);
                var visibleTurn = viewModel.TranscriptTurns.Single(turn => turn.StableId == visibleAnchor!.Value.StableId);
                Assert.NotNull(visibleTurn.RealizedItemsHost);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FarTurnJump_RealizesStablePlaceholderAndBringsItIntoView()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 80);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => !TranscriptRealizationScheduler.Instance.HasPendingWork);

                var targetTurn = viewModel.TranscriptTurns.First(static turn => turn.Items.Count > 0);
                Assert.Null(targetTurn.RealizedItemsHost);

                var method = typeof(ChatView).GetMethod(
                    "EnsureTurnRealizedAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(method);

                var task = Assert.IsAssignableFrom<Task<TranscriptTurnControl?>>(method.Invoke(view, [targetTurn, true]));
                var control = await task;
                Assert.NotNull(control);
                Assert.Same(targetTurn, control.Turn);
                Assert.NotNull(targetTurn.RealizedItemsHost);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);
                var point = control.TranslatePoint(default, scrollViewer);
                Assert.NotNull(point);
                Assert.True(point.Value.Y + control.Bounds.Height >= 0);
                Assert.True(point.Value.Y <= scrollViewer.Viewport.Height);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MeasuredHeightChangeDuringPagingMutation_RefreshesCompensationBaseline()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(() =>
        {
            var view = new ChatView();
            var turn = new TranscriptTurn("turn:height-baseline");
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var mutationField = typeof(ChatView).GetField("_isApplyingTranscriptMutation", flags);
            var observedHeightsField = typeof(ChatView).GetField("_observedTurnHeights", flags);
            var subscribeMethod = typeof(ChatView).GetMethod("SubscribeToTurnHeight", flags);
            Assert.NotNull(mutationField);
            Assert.NotNull(observedHeightsField);
            Assert.NotNull(subscribeMethod);

            subscribeMethod.Invoke(view, [turn]);
            var observedHeights = Assert.IsType<Dictionary<string, double>>(observedHeightsField.GetValue(view));
            Assert.Equal(0, observedHeights[turn.StableId]);

            mutationField.SetValue(view, true);
            try
            {
                turn.MeasuredHeight = 137;
                Assert.Equal(137, observedHeights[turn.StableId]);
            }
            finally
            {
                mutationField.SetValue(view, false);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WheelAtUnscrollableBoundary_RecordsPagingDirection()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 1);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => !viewModel.IsChatSurfaceLoading);

                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var scrollViewerField = typeof(ChatView).GetField("_transcriptScrollViewer", flags);
                var dragField = typeof(ChatView).GetField("_isTranscriptScrollbarDragging", flags);
                var directionField = typeof(ChatView).GetField("_pendingTranscriptPagingDirection", flags);
                Assert.NotNull(scrollViewerField);
                Assert.NotNull(dragField);
                Assert.NotNull(directionField);

                await WaitUntilAsync(() => scrollViewerField.GetValue(view) is ScrollViewer);
                var scrollViewer = Assert.IsType<ScrollViewer>(scrollViewerField.GetValue(view));
                Assert.True(scrollViewer.Viewport.Height > 0);
                Assert.True(scrollViewer.Extent.Height <= scrollViewer.Viewport.Height);
                Assert.Equal(0d, scrollViewer.Offset.Y);

                var message = scrollViewer.GetVisualDescendants().OfType<StrataChatMessage>().First();
                var wheelPoint = GetCenterPoint(window, message);

                dragField.SetValue(view, true);
                try
                {
                    window.MouseWheel(wheelPoint, new Vector(0, -1), RawInputModifiers.None);
                    Assert.Equal(
                        TranscriptPagingDirection.TowardNewer,
                        Assert.IsType<TranscriptPagingDirection>(directionField.GetValue(view)));
                    Assert.Equal(0d, scrollViewer.Offset.Y);

                    window.MouseWheel(wheelPoint, new Vector(0, 1), RawInputModifiers.None);
                    Assert.Equal(
                        TranscriptPagingDirection.TowardOlder,
                        Assert.IsType<TranscriptPagingDirection>(directionField.GetValue(view)));
                    Assert.Equal(0d, scrollViewer.Offset.Y);
                }
                finally
                {
                    dragField.SetValue(view, false);
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task NestedScrollOwners_DoNotDriveTranscriptPaging()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var nestedSource = new Border { Height = 40 };
            var innerContent = new StackPanel
            {
                Children =
                {
                    nestedSource,
                    new Border { Height = 240 },
                }
            };
            var innerScrollViewer = new ScrollViewer
            {
                Height = 100,
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                Content = innerContent,
            };
            var middleScrollViewer = new ScrollViewer
            {
                Height = 150,
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                Content = new StackPanel
                {
                    Children =
                    {
                        innerScrollViewer,
                        new Border { Height = 320 },
                    }
                },
            };
            var transcriptScrollViewer = new ScrollViewer
            {
                Width = 320,
                Height = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                Content = middleScrollViewer,
            };
            var window = new Window
            {
                Width = 400,
                Height = 320,
                Content = transcriptScrollViewer,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await PumpAsync();

                innerScrollViewer.Offset = innerScrollViewer.Offset.WithY(
                    Math.Max(0, innerScrollViewer.Extent.Height - innerScrollViewer.Viewport.Height));
                middleScrollViewer.Offset = middleScrollViewer.Offset.WithY(0);
                await PumpAsync();

                var view = new ChatView();
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var scrollViewerField = typeof(ChatView).GetField("_transcriptScrollViewer", flags);
                var nestedConsumptionMethod = typeof(ChatView).GetMethod("CanNestedScrollViewerConsume", flags);
                var transcriptScrollbarMethod = typeof(ChatView).GetMethod("IsTranscriptScrollbarInteraction", flags);
                Assert.NotNull(scrollViewerField);
                Assert.NotNull(nestedConsumptionMethod);
                Assert.NotNull(transcriptScrollbarMethod);

                scrollViewerField.SetValue(view, transcriptScrollViewer);

                Assert.True(Assert.IsType<bool>(nestedConsumptionMethod.Invoke(
                    view,
                    [nestedSource, TranscriptPagingDirection.TowardNewer])));

                var nestedScrollBar = innerScrollViewer.GetVisualDescendants()
                    .OfType<ScrollBar>()
                    .Single(scrollBar => scrollBar.Orientation == Orientation.Vertical);
                var transcriptScrollBar = transcriptScrollViewer.GetVisualDescendants()
                    .OfType<ScrollBar>()
                    .Single(scrollBar =>
                        scrollBar.Orientation == Orientation.Vertical
                        && ReferenceEquals(scrollBar.FindAncestorOfType<ScrollViewer>(), transcriptScrollViewer));

                Assert.False(Assert.IsType<bool>(transcriptScrollbarMethod.Invoke(view, [nestedScrollBar])));
                Assert.True(Assert.IsType<bool>(transcriptScrollbarMethod.Invoke(view, [transcriptScrollBar])));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ChatSurface_UpAndDownKeysScrollTranscript()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 36);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            using var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() =>
                    view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null
                    && !TranscriptRealizationScheduler.Instance.HasPendingWork);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);
                var composer = Assert.IsType<StrataChatComposer>(view.FindControl<StrataChatComposer>("Composer"));
                var input = composer.GetVisualDescendants()
                    .OfType<TextBox>()
                    .Single(control => control.Name == "PART_Input");

                shell.JumpToLatest();
                await WaitUntilAsync(() =>
                    scrollViewer.Extent.Height - scrollViewer.Viewport.Height > 96);
                var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                shell.PreserveViewport();
                scrollViewer.Offset = scrollViewer.Offset.WithY(maxOffset / 2);
                input.Text = string.Empty;
                input.Focus();
                await PumpAsync();

                var beforeUp = scrollViewer.Offset.Y;
                var up = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Up,
                    KeyModifiers = KeyModifiers.None,
                };
                input.RaiseEvent(up);
                await PumpAsync();

                // ↑ first brings back the newest prompt; ↓ past it empties the box, and only then do the arrows scroll.
                Assert.True(up.Handled);
                Assert.Equal(chat.Messages.Last(message => message.Role == "user").Content, viewModel.PromptText);
                Assert.InRange(Math.Abs(scrollViewer.Offset.Y - beforeUp), 0, 0.5);

                var leaveHistory = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Down,
                    KeyModifiers = KeyModifiers.None,
                };
                input.RaiseEvent(leaveHistory);
                await PumpAsync();

                Assert.True(leaveHistory.Handled);
                Assert.Equal("", input.Text);
                Assert.InRange(Math.Abs(scrollViewer.Offset.Y - beforeUp), 0, 0.5);

                var beforeDown = scrollViewer.Offset.Y;
                var down = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Down,
                    KeyModifiers = KeyModifiers.None,
                };
                input.RaiseEvent(down);
                await PumpAsync();

                Assert.True(down.Handled);
                Assert.True(scrollViewer.Offset.Y > beforeDown);

                var transcriptMessage = view.GetVisualDescendants()
                    .OfType<StrataChatMessage>()
                    .First();
                transcriptMessage.Focus();
                await PumpAsync();

                var beforeTranscriptUp = scrollViewer.Offset.Y;
                var transcriptUp = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Up,
                    KeyModifiers = KeyModifiers.None,
                };
                transcriptMessage.RaiseEvent(transcriptUp);
                await PumpAsync();

                Assert.True(transcriptUp.Handled);
                Assert.True(scrollViewer.Offset.Y < beforeTranscriptUp);

                input.Text = "draft";
                input.CaretIndex = input.Text.Length;
                input.Focus();
                var beforeDraftUp = scrollViewer.Offset.Y;
                input.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Up,
                    KeyModifiers = KeyModifiers.None,
                });
                await PumpAsync();

                Assert.InRange(Math.Abs(scrollViewer.Offset.Y - beforeDraftUp), 0, 0.5);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task UserMessageShortcut_OnlyAppliesToUnfocusedWindowTranscriptOrEmptyComposer()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat();
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            using var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var sidebarButton = new Button { Content = "Sidebar action" };
            var sidebarList = new ListBox { ItemsSource = new[] { "Chat A", "Chat B", "Chat C" } };
            var sidebar = new StackPanel { Width = 200, Children = { sidebarButton, sidebarList } };
            DockPanel.SetDock(sidebar, Dock.Left);
            var window = new Window
            {
                Width = 1300,
                Height = 820,
                Content = new DockPanel { Children = { sidebar, view } },
            };

            window.Show();
            try
            {
                await PumpAsync();
                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() =>
                    view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null
                    && !TranscriptRealizationScheduler.Instance.HasPendingWork);

                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);
                var composer = Assert.IsType<StrataChatComposer>(view.FindControl<StrataChatComposer>("Composer"));
                var input = composer.GetVisualDescendants()
                    .OfType<TextBox>()
                    .Single(control => control.Name == "PART_Input");

                shell.JumpToLatest();
                await WaitUntilAsync(() =>
                    scrollViewer.Extent.Height - scrollViewer.Viewport.Height > 96);
                var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                shell.PreserveViewport();
                scrollViewer.Offset = scrollViewer.Offset.WithY(maxOffset / 2);
                await PumpAsync();

                var modifiers = OperatingSystem.IsMacOS()
                    ? KeyModifiers.Meta | KeyModifiers.Alt
                    : KeyModifiers.Control;
                KeyEventArgs Shortcut(Key key) => new()
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = modifiers,
                };

                // An unrelated focused control outside the chat keeps the keys.
                sidebarButton.Focus();
                await PumpAsync();
                var beforeButton = scrollViewer.Offset.Y;
                var fromButton = Shortcut(Key.Down);
                sidebarButton.RaiseEvent(fromButton);
                await PumpAsync();
                await PumpAsync();

                Assert.False(fromButton.Handled);
                Assert.InRange(Math.Abs(scrollViewer.Offset.Y - beforeButton), 0, 0.5);

                sidebarList.SelectedIndex = 0;
                await PumpAsync();
                var sidebarItem = Assert.IsType<ListBoxItem>(sidebarList.ContainerFromIndex(0));
                sidebarItem.Focus();
                await PumpAsync();
                var beforeListItem = scrollViewer.Offset.Y;
                sidebarItem.RaiseEvent(Shortcut(Key.Down));
                await PumpAsync();
                await PumpAsync();

                Assert.InRange(Math.Abs(scrollViewer.Offset.Y - beforeListItem), 0, 0.5);

                // With nothing focused the key is raised on the window itself.
                var beforeWindow = scrollViewer.Offset.Y;
                var fromWindow = Shortcut(Key.Down);
                window.RaiseEvent(fromWindow);
                Assert.True(fromWindow.Handled);
                await WaitUntilAsync(() => Math.Abs(scrollViewer.Offset.Y - beforeWindow) > 0.5);

                var transcriptMessage = view.GetVisualDescendants()
                    .OfType<StrataChatMessage>()
                    .First(message => message.IsEffectivelyVisible);
                transcriptMessage.Focus();
                await PumpAsync();
                var beforeTranscript = scrollViewer.Offset.Y;
                var fromTranscript = Shortcut(Key.Up);
                transcriptMessage.RaiseEvent(fromTranscript);
                Assert.True(fromTranscript.Handled);
                await WaitUntilAsync(() => Math.Abs(scrollViewer.Offset.Y - beforeTranscript) > 0.5);

                input.Text = string.Empty;
                input.Focus();
                await PumpAsync();
                var beforeComposer = scrollViewer.Offset.Y;
                var fromComposer = Shortcut(Key.Up);
                input.RaiseEvent(fromComposer);
                Assert.True(fromComposer.Handled);
                await WaitUntilAsync(() => Math.Abs(scrollViewer.Offset.Y - beforeComposer) > 0.5);

                input.Text = "draft";
                input.CaretIndex = input.Text.Length;
                await PumpAsync();
                var beforeDraft = scrollViewer.Offset.Y;
                var fromDraft = Shortcut(Key.Up);
                input.RaiseEvent(fromDraft);
                await PumpAsync();
                await PumpAsync();

                Assert.False(fromDraft.Handled);
                Assert.InRange(Math.Abs(scrollViewer.Offset.Y - beforeDraft), 0, 0.5);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ComposerReadingKeys_PageAndJumpWithoutStealingDraftEditing()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat();
            var data = new AppData { Settings = new UserSettings { AutoSaveChats = false }, Chats = [chat] };
            using var vm = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = vm };
            var window = new Window { Width = 1100, Height = 820, Content = view };
            window.Show();
            try
            {
                await vm.LoadChatAsync(chat);
                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                shell.JumpToLatest();
                await WaitUntilAsync(() => shell.TranscriptScrollViewer is { } scroller
                    && scroller.Extent.Height - scroller.Viewport.Height > 2 * scroller.Viewport.Height
                    && shell.IsPinnedToBottom);

                var viewer = shell.TranscriptScrollViewer!;
                var input = view.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                Assert.True(input.Focus());
                var atEnd = viewer.Offset.Y;
                window.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.None, null);
                await WaitUntilAsync(() => viewer.Offset.Y < atEnd - viewer.Viewport.Height / 2);
                Assert.Same(input, window.FocusManager?.GetFocusedElement());
                Assert.False(shell.IsFollowingTail);

                var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
                window.KeyPress(Key.Home, command, PhysicalKey.None, null);
                await WaitUntilAsync(() => viewer.Offset.Y < 1);
                window.KeyPress(Key.End, command, PhysicalKey.None, null);
                await WaitUntilAsync(() => shell.IsFollowingTail && shell.IsPinnedToBottom);

                input.Text = "Draft text";
                input.SelectAll();
                var selection = (input.SelectionStart, input.SelectionEnd);
                window.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.None, null);
                await PumpAsync();
                Assert.True(shell.IsPinnedToBottom);

                input.SelectAll();
                window.KeyPress(Key.PageUp, RawInputModifiers.Alt, PhysicalKey.None, null);
                await WaitUntilAsync(() => !shell.IsFollowingTail && viewer.Offset.Y < atEnd - viewer.Viewport.Height / 2);
                Assert.Equal("Draft text", input.Text);
                Assert.Equal(selection, (input.SelectionStart, input.SelectionEnd));
                Assert.Same(input, window.FocusManager?.GetFocusedElement());
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PageKeys_KeepWorkingWhenTheChatWindowLosesControlFocus()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, vm, viewer) =>
        {
            Assert.True(view.TryFocusTranscript());
            await Page(Key.PageUp, towardOlder: true);
            window.FocusManager!.Focus(null);
            Assert.Null(window.FocusManager.GetFocusedElement());

            await Page(Key.PageUp, towardOlder: true);
            Assert.Same(viewer, window.FocusManager.GetFocusedElement());
            await Page(Key.PageDown, towardOlder: false);

            async Task Page(Key key, bool towardOlder)
            {
                var before = viewer.Offset.Y;
                window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
                await SettleAsync(vm);
                var distance = (viewer.Offset.Y - before) * (towardOlder ? -1 : 1);
                Assert.True(distance > 100,
                    $"{key} moved {distance:0}px from {before:0}px with focus on {window.FocusManager?.GetFocusedElement()}.");
            }
        });
    }

    [Fact]
    public async Task TranscriptHomeAndEnd_ReachStoredBeginningAndResumeFollowingLatest()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, vm, viewer) =>
        {
            Assert.True(view.TryFocusTranscript());
            window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.None, null);
            await WaitUntilAsync(() => viewer.Offset.Y < 1
                && vm.MountedTranscriptTurns.SelectMany(turn => turn.Items).OfType<UserMessageItem>()
                    .Any(item => item.Content == "Question 0"));
            Assert.Same(viewer, window.FocusManager?.GetFocusedElement());

            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.None, null);
            await WaitUntilAsync(() => shell.IsFollowingTail && shell.IsPinnedToBottom);
            Assert.Same(viewer, window.FocusManager?.GetFocusedElement());
        });
    }

    [Fact]
    public async Task UserMessageShortcut_StepsBackThroughOlderExchangesThatAreOnlyInStorage()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, viewModel, scrollViewer) =>
        {
            // The chat opens at its newest exchange; the oldest are only in storage.
            Assert.DoesNotContain(
                viewModel.TranscriptTurns.SelectMany(static turn => turn.Items).OfType<UserMessageItem>(),
                static item => item.Content == "Question 0");

            var target = typeof(ChatView).GetField("_userNavTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var inFlight = typeof(ChatView).GetField("_userNavInFlight", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var modifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta | KeyModifiers.Alt : KeyModifiers.Control;
            var landed = new List<(string Content, double? Y, double Offset)>();
            for (var press = 0; press < 20; press++)
            {
                var shortcut = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up, KeyModifiers = modifiers };
                window.RaiseEvent(shortcut);
                Assert.True(shortcut.Handled);
                await WaitUntilAsync(() => !(bool)inFlight.GetValue(view)!, 10_000);
                if (target.GetValue(view) is not TranscriptTurn turn
                    || turn.Items.OfType<UserMessageItem>().FirstOrDefault() is not { } item)
                    break;

                await SettleAsync(viewModel);
                landed.Add((item.Content, GetTurnViewportY(view, scrollViewer, turn.StableId), scrollViewer.Offset.Y));
            }

            // Each press lands on the previous question, past the job's wake, back to the first, and the
            // message stays on the landing line (below the header's frost) while the exchanges around it are
            // built — unless the chat's top stops the scroll short of the line.
            Assert.NotEmpty(landed);
            var first = int.Parse(landed[0].Content["Question ".Length..]);
            var report = string.Join(", ", landed.Select(static landing => $"{landing.Content} at {landing.Y:0}"));
            Assert.True(
                Enumerable.Range(0, first + 1).Reverse().Select(static i => $"Question {i}").SequenceEqual(landed.Select(static landing => landing.Content)),
                report);
            var line = view.FindControl<StrataChatShell>("ChatShell")!.ReadingLineInset;
            Assert.True(
                landed.All(landing => landing.Y is { } y && (Math.Abs(y - line) <= 8 || landing.Offset < 0.5 && y < line)),
                $"Landing line {line:0}: {report}");
        });
    }

    [Fact]
    public async Task TranscriptRail_MapsTheUsersMessagesAndLandsThePickedOne()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, viewModel, scrollViewer) =>
        {
            // The rail takes the scrollbar's place, resting as a thumb.
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var rail = Assert.IsType<StrataTranscriptRail>(shell.TranscriptRail);
            Assert.True(rail.IsEffectivelyVisible);
            Assert.Equal(ScrollBarVisibility.Hidden, scrollViewer.VerticalScrollBarVisibility);
            Assert.False(rail.IsOpen);
            Assert.Empty(rail.Marks);

            // Hovered, it maps the user's messages in order — those only in storage too, not the job's wake.
            var origin = rail.TranslatePoint(default, window)!.Value;
            var stripX = origin.X + rail.Bounds.Width - 6;
            window.MouseMove(new Point(stripX, origin.Y + rail.Bounds.Height / 2));
            await WaitForAsync(() => rail.IsOpen);
            Assert.Equal(Enumerable.Range(0, 12).Select(static i => $"Question {i}"), rail.Marks.Select(static mark => mark.Text));
            Assert.True(rail.Marks.Zip(rail.Marks.Skip(1)).All(static pair => pair.First.Position < pair.Second.Position));
            Assert.All(rail.Marks, static mark => Assert.False(string.IsNullOrEmpty(mark.Detail)));

            // Pointing at a mark previews it; clicking it lands that message just below the header, its
            // exchange built from storage first, and Ctrl+↑/↓ go on from there.
            var mark = rail.Marks[2];
            Assert.True(ChatViewModel.StandsInForUserMessage(Assert.IsType<TranscriptRailTarget>(mark.Tag).Turn));
            var markPoint = new Point(stripX, origin.Y + rail.GetMarkY(mark));
            window.MouseMove(markPoint);
            await PumpAsync();
            Assert.Same(mark, rail.FocusedMark);

            var inFlight = typeof(ChatView).GetField("_userNavInFlight", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var target = typeof(ChatView).GetField("_userNavTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var flash = typeof(ChatView).GetField("_replyFlashMessage", BindingFlags.Instance | BindingFlags.NonPublic)!;
            window.MouseDown(markPoint, MouseButton.Left);
            window.MouseUp(markPoint, MouseButton.Left);

            // It glows with a ring inside its bubble's edge: the turn clips to its bounds, and a right-aligned
            // bubble meets its right edge. Check the glow separately from the end of asynchronous navigation.
            await WaitUntilAsync(() => flash.GetValue(view) is StrataChatMessage, 10_000);
            var landedMessage = Assert.IsType<StrataChatMessage>(flash.GetValue(view));
            Assert.Equal("Question 2", Assert.IsType<UserMessageItem>(landedMessage.DataContext).Content);
            Assert.Contains("reply-flash", landedMessage.Classes);
            var bubble = landedMessage.GetVisualDescendants().OfType<Border>().First(static border => border.Name == "PART_Bubble");
            Assert.True(bubble.BoxShadow.Count > 0);
            Assert.All(Enumerable.Range(0, bubble.BoxShadow.Count), index => Assert.True(bubble.BoxShadow[index].IsInset));

            await WaitUntilAsync(() => !(bool)inFlight.GetValue(view)!, 10_000);
            await SettleAsync(viewModel);

            var landed = Assert.IsType<TranscriptTurn>(target.GetValue(view));
            Assert.Equal("Question 2", Assert.Single(landed.Items.OfType<UserMessageItem>()).Content);
            // On the reading line: below the header and clear of its frost, so the glow reads whole.
            Assert.Equal(56 + 40, shell.ReadingLineInset, 1);
            Assert.InRange(GetTurnViewportY(view, scrollViewer, landed.StableId)!.Value, shell.ReadingLineInset - 8, shell.ReadingLineInset + 8);
            Assert.False(shell.IsFollowingTail);

            // Leaving it, the rail folds back to its thumb and, once folded, lets go of the marks.
            window.MouseMove(new Point(origin.X + 40, origin.Y + 40));
            await WaitForAsync(() => !rail.IsOpen && rail.Marks.Count == 0);
        });
    }

    [Fact]
    public async Task TranscriptRail_MapsQuestionsAndReceiptsAndLandsAFoldedQuestion()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, viewModel, scrollViewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var rail = Assert.IsType<StrataTranscriptRail>(shell.TranscriptRail);
            var origin = rail.TranslatePoint(default, window)!.Value;
            var stripX = origin.X + rail.Bounds.Width - 6;
            window.MouseMove(new Point(stripX, origin.Y + rail.Bounds.Height / 2));
            await WaitForAsync(() => rail.IsOpen);

            // Besides the user's messages, the rail maps the question Lumi asked (a card, with the answer) and
            // the form's receipt (the user's own), in transcript order — while only in storage too.
            var texts = rail.Marks.Select(static mark => mark.Text).ToList();
            var question = Assert.Single(rail.Marks, static mark => mark.Kind == StrataTranscriptMarkKind.Card);
            Assert.Equal("Which color should the header be?", question.Text);
            Assert.Equal("Question", question.Label);
            Assert.Equal("You answered: Blue", question.Detail);
            Assert.Equal(texts.IndexOf("Question 2") + 1, texts.IndexOf(question.Text));
            var receipt = Assert.Single(rail.Marks, static mark => mark.Label == "Form submitted");
            Assert.Equal(StrataTranscriptMarkKind.Message, receipt.Kind);
            Assert.Equal("Destination: Paris", receipt.Text);
            Assert.False(string.IsNullOrEmpty(receipt.Detail));
            Assert.Equal(texts.IndexOf("Question 4") + 1, texts.IndexOf(receipt.Text));
            Assert.Equal(14, rail.Marks.Count);
            Assert.True(TranscriptHistory.IsPlaceholder(Assert.IsType<TranscriptRailTarget>(question.Tag).Turn));

            // Picking the question builds its exchange, opens the "worked for" row that folds it, and lands its
            // card on the reading line, glowing.
            var inFlight = typeof(ChatView).GetField("_userNavInFlight", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var flash = typeof(ChatView).GetField("_replyFlashMessage", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var markPoint = new Point(stripX, origin.Y + rail.GetMarkY(question));
            window.MouseMove(markPoint);
            await PumpAsync();
            Assert.Same(question, rail.FocusedMark);
            // It previews as a card, captioned with what it is.
            Assert.Contains(":card", rail.Classes);
            Assert.Equal("Question", rail.GetVisualDescendants().OfType<TextBlock>().Single(static text => text.Name == "PART_PreviewLabel").Text);
            window.MouseDown(markPoint, MouseButton.Left);
            window.MouseUp(markPoint, MouseButton.Left);
            await WaitUntilAsync(() => flash.GetValue(view) is StrataQuestionCard, 10_000);
            var flashedCard = Assert.IsType<StrataQuestionCard>(flash.GetValue(view));
            Assert.Equal(question.Text, flashedCard.Question);
            Assert.Contains("reply-flash", flashedCard.Classes);

            await WaitUntilAsync(() => !(bool)inFlight.GetValue(view)!, 10_000);
            await SettleAsync(viewModel);

            var card = view.FindControl<TranscriptItemsControl>("Transcript")!.ItemsPanelRoot!
                .GetVisualDescendants().OfType<StrataQuestionCard>()
                .Single(static control => control.Question == "Which color should the header be?");
            Assert.Same(flashedCard, card);
            Assert.Contains(viewModel.TranscriptTurns.SelectMany(static turn => turn.Items).OfType<TurnSummaryItem>(),
                static summary => summary.IsExpanded && summary.InnerItems.OfType<QuestionItem>().Any());
            Assert.InRange(card.TranslatePoint(default, scrollViewer)!.Value.Y, shell.ReadingLineInset - 8, shell.ReadingLineInset + 8);

            // Ctrl+↑ then goes back to the message the question answered, not past it.
            var target = typeof(ChatView).GetField("_userNavTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var shortcut = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Up,
                KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta | KeyModifiers.Alt : KeyModifiers.Control,
            };
            window.RaiseEvent(shortcut);
            Assert.True(shortcut.Handled);
            await WaitUntilAsync(() => !(bool)inFlight.GetValue(view)!, 10_000);
            var landed = Assert.IsType<TranscriptTurn>(target.GetValue(view));
            Assert.Equal("Question 2", Assert.Single(landed.Items.OfType<UserMessageItem>()).Content);
        }, withInputs: true);
    }

    [Fact]
    public async Task TranscriptRail_ThumbDragsWithAPreviewAndTheWheelScrolls()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(pairCount: 36);
            var data = new AppData { Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false } };
            data.Chats.Add(chat);
            using var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window { Width = 1100, Height = 820, Content = view };
            window.Show();
            try
            {
                await PumpAsync();
                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null);
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var scrollViewer = shell.TranscriptScrollViewer!;
                var rail = shell.TranscriptRail!;
                shell.JumpToLatest();
                await PumpAsync();
                await PumpAsync();
                Assert.True(shell.IsFollowingTail);
                var bottom = scrollViewer.Offset.Y;

                // A click on the resting thumb, before anything is previewed, stays put at the bottom.
                var thumbCenter = GetRailThumbCenter(window, shell);
                window.MouseDown(thumbCenter, MouseButton.Left);
                window.MouseUp(thumbCenter, MouseButton.Left);
                await PumpAsync();
                Assert.True(shell.IsFollowingTail);
                Assert.InRange(shell.CurrentDistanceFromBottom, 0, 2);
                bottom = scrollViewer.Offset.Y;
                thumbCenter = GetRailThumbCenter(window, shell);

                // Dragging the thumb scrolls and leaves the tail; the preview follows the message being passed.
                window.MouseDown(thumbCenter, MouseButton.Left);
                window.MouseMove(thumbCenter - new Vector(0, 60), RawInputModifiers.LeftMouseButton);
                window.MouseMove(thumbCenter - new Vector(0, 120), RawInputModifiers.LeftMouseButton);
                await PumpAsync();
                Assert.True(scrollViewer.Offset.Y < bottom - 200, $"The drag moved the transcript from {bottom:0} to {scrollViewer.Offset.Y:0}.");
                Assert.False(shell.IsFollowingTail);
                var passing = Assert.IsType<StrataTranscriptMark>(rail.FocusedMark);
                var reading = scrollViewer.Offset.Y + shell.ReadingLineInset;
                Assert.True(passing.Position <= reading + TranscriptRailLayout.ReadingSlack);
                Assert.DoesNotContain(rail.Marks, mark => mark.Position > passing.Position && mark.Position <= reading);
                window.MouseUp(thumbCenter - new Vector(0, 120), MouseButton.Left);
                await PumpAsync();

                // A preview still showing after the drag can be clicked again.
                var card = rail.GetVisualDescendants().OfType<Border>().Single(static border => border.Name == "PART_Preview");
                Assert.Equal(rail.FocusedMark is not null, card.IsHitTestVisible);

                // Turning the wheel over the rail scrolls the transcript, as over the transcript itself.
                var before = scrollViewer.Offset.Y;
                window.MouseWheel(new Point(thumbCenter.X, thumbCenter.Y - 200), new Vector(0, -2), RawInputModifiers.None);
                await PumpAsync();
                Assert.True(scrollViewer.Offset.Y > before + 1, $"The wheel moved the transcript from {before:0} to {scrollViewer.Offset.Y:0}.");
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    // Waits on timers and animations (the rail opens and folds after short delays), pumping the UI meanwhile.
    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 3_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await PumpAsync();
        }

        Assert.True(condition(), "Timed out waiting for the expected state.");
    }

    [Fact]
    public async Task ScrollingUpThroughStoredHistory_KeepsWhatIsOnScreenInPlace()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, viewModel, scrollViewer) =>
        {
            // Where each built turn near the viewport is.
            Dictionary<string, double> Positions() => viewModel.TranscriptTurns
                .Where(static turn => !TranscriptHistory.IsPlaceholder(turn))
                .Select(turn => (turn.StableId, Y: GetTurnViewportY(view, scrollViewer, turn.StableId)))
                .Where(entry => entry.Y > -200 && entry.Y < scrollViewer.Viewport.Height + 200)
                .ToDictionary(static entry => entry.StableId, static entry => entry.Y!.Value);

            // Scroll up in wheel-sized steps: as older exchanges are built and swapped in above or at the
            // top of the viewport, every turn on screen moves exactly as far as the scroll did.
            var drifts = new List<string>();
            for (var step = 0; step < 80 && scrollViewer.Offset.Y > 1; step++)
            {
                var before = Positions();
                var from = scrollViewer.Offset.Y;
                scrollViewer.Offset = scrollViewer.Offset.WithY(Math.Max(0, from - 150));
                var scrolled = from - scrollViewer.Offset.Y;
                await SettleAsync(viewModel);
                foreach (var (id, now) in Positions())
                {
                    if (before.TryGetValue(id, out var was) && Math.Abs(now - (was + scrolled)) > 2)
                        drifts.Add($"step {step}: {id} moved {now - (was + scrolled):0} px");
                }
            }

            Assert.True(scrollViewer.Offset.Y <= 1, "The scroll did not reach the top of the chat.");
            Assert.True(drifts.Count == 0, string.Join(Environment.NewLine, drifts));
        });
    }

    [Fact]
    public async Task OpeningWorkInATurnStraddlingTheTop_GrowsDownward()
    {
        using var session = HeadlessTestSession.Start();
        await DispatchAsync(session, async () =>
        {
            // Exchanges whose updates and steps fold into a "worked for" row above the answer.
            var chat = new Chat { Title = "Straddling turn" };
            for (var i = 0; i < 8; i++)
            {
                chat.Messages.Add(new ChatMessage { Role = "user", Content = $"Question {i}" });
                for (var step = 0; step < 3; step++)
                {
                    chat.Messages.Add(new ChatMessage { Role = "assistant", IsProgress = true, Content = $"Update {i}.{step}: " + new string('u', 900) });
                    chat.Messages.Add(new ChatMessage { Role = "tool", ToolName = "view", ToolCallId = $"view-{i}-{step}", ToolStatus = "Completed", Content = "{\"path\":\"README.md\"}" });
                }

                chat.Messages.Add(new ChatMessage { Role = "assistant", Content = $"Answer {i}: " + new string('a', 1600) });
            }

            var data = new AppData { Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false, ShowAnimations = false } };
            data.Chats.Add(chat);
            using var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window { Width = 1100, Height = 820, Content = view };
            window.Show();
            try
            {
                await PumpAsync();
                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null, 10_000);
                var scrollViewer = Assert.IsType<ScrollViewer>(view.FindControl<StrataChatShell>("ChatShell")!.TranscriptScrollViewer);
                await SettleAsync(viewModel);

                // A turn with folded work, shown, its top just above the viewport and its answer on screen.
                var turns = viewModel.TranscriptTurns.ToList();
                var work = turns.Where(static turn => turn.Items.OfType<TurnSummaryItem>().Any()).ElementAt(4);
                var next = turns[turns.IndexOf(work) + 1];
                var summary = work.Items.OfType<TurnSummaryItem>().First();
                Assert.False(summary.IsExpanded);
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    await WaitUntilAsync(() => GetTurnViewportY(view, scrollViewer, work.StableId) is not null);
                    var y = GetTurnViewportY(view, scrollViewer, work.StableId)!.Value;
                    scrollViewer.Offset = scrollViewer.Offset.WithY(scrollViewer.Offset.Y + y + 8);
                    // Turns show their content once scrolling rests.
                    await Task.Delay(TranscriptItemsControl.ScrollIdleRealizationDelay + TimeSpan.FromMilliseconds(30));
                    await SettleAsync(viewModel);
                }

                var top = GetTurnViewportY(view, scrollViewer, work.StableId)!.Value;
                var nextTop = GetTurnViewportY(view, scrollViewer, next.StableId)!.Value;
                Assert.InRange(top, -20, -1);
                Assert.InRange(nextTop, 0, scrollViewer.Viewport.Height);
                Assert.True(view.FindControl<TranscriptItemsControl>("Transcript")!.ItemsPanelRoot!.GetVisualDescendants()
                    .OfType<TranscriptTurnControl>().Single(control => control.Turn?.StableId == work.StableId).ShowsContent);

                // Opening its work grows the turn downward: it stays where it is and pushes the next one down.
                summary.IsExpanded = true;
                double? Grown() => GetTurnViewportY(view, scrollViewer, next.StableId) - nextTop;
                double? last = null;
                for (int frame = 0, still = 0; frame < 200 && still < 5; frame++)
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await PumpAsync();
                    await Task.Delay(10);
                    var now = Grown();
                    still = now > 20 && last is { } previous && Math.Abs(now.Value - previous) < 0.5 ? still + 1 : 0;
                    last = now;
                }

                Assert.True(Grown() > 20, $"Opening the work moved the next turn {Grown():0} px.");
                Assert.InRange(GetTurnViewportY(view, scrollViewer, work.StableId)!.Value - top, -2, 2);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Opens a chat stored in SQLite at its newest exchange, so its older exchanges are only in
    /// storage: twelve questions with long answers, and a job's wake before the seventh.
    /// </summary>
    private static async Task WithStoredHistoryAsync(
        HeadlessTestSession session,
        Func<Window, ChatView, ChatViewModel, ScrollViewer, Task> test,
        bool withInputs = false)
    {
        var directory = Path.Combine(TestProfile.Root, "stored-history", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "lumi.db");
        try
        {
            await DispatchAsync(session, async () =>
            {
                var settings = new UserSettings { AutoSaveChats = true, EnableMemoryAutoSave = false };
                var chat = new Chat { Title = "Stored history" };
                for (var i = 0; i < 12; i++)
                {
                    // A job's wake starts an exchange of its own, but is not one of the user's messages.
                    if (i == 6)
                    {
                        chat.Messages.Add(new ChatMessage { Role = "user", Author = "Lumi Job - Watcher", Content = "Background job triggered: Watcher" });
                        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Nothing new." });
                    }

                    chat.Messages.Add(new ChatMessage { Role = "user", Content = $"Question {i}" });
                    if (withInputs && i == 2)
                    {
                        // Lumi asks the user something on the way to its answer.
                        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Let me check one thing." });
                        chat.Messages.Add(new ChatMessage
                        {
                            Role = "tool", ToolName = "ask_question", ToolCallId = "call-color", ToolStatus = "Completed",
                            Content = """{"question":"Which color should the header be?","options":"Blue,Green"}""",
                            QuestionId = "q-color", QuestionText = "Which color should the header be?", QuestionOptions = "Blue,Green",
                            ToolOutput = "User answered: Blue",
                        });
                    }

                    var answer = new ChatMessage { Role = "assistant", Content = $"Answer {i}: " + new string('a', 2400) };
                    chat.Messages.Add(answer);
                    if (withInputs && i == 4)
                    {
                        // The user submits a form from the answer: an exchange that starts with its receipt.
                        chat.Messages.Add(new ChatMessage
                        {
                            Role = "user", Author = "You", Content = "Submitted the trip form.",
                            InteractionReceipt = new InteractionReceipt
                            {
                                SourceMessageId = answer.Id, BlockId = "trip", Title = "Form submitted",
                                Summary = "Destination: Paris", Detail = "Destination: Paris", Action = "submit",
                            },
                        });
                        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Paris it is: " + new string('b', 2400) });
                    }
                }

                using (var writer = new ChatStore(databasePath))
                {
                    var dataStore = new DataStore(new AppData { Settings = settings }, writer);
                    dataStore.Data.Chats.Add(chat);
                    await dataStore.SaveChatAsync(chat);
                }

                using var store = new ChatStore(databasePath);
                var reopened = new DataStore(new AppData { Settings = settings }, store);
                using var viewModel = new ChatViewModel(reopened, TestCopilot.Shared);
                var view = new ChatView { DataContext = viewModel };
                var window = new Window { Width = 1100, Height = 820, Content = view };
                window.Show();
                try
                {
                    await PumpAsync();
                    await viewModel.LoadChatAsync(Assert.Single(reopened.Data.Chats));
                    await WaitUntilAsync(() => view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null, 10_000);
                    var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                    var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);
                    shell.JumpToLatest();
                    await WaitUntilAsync(() => scrollViewer.Extent.Height - scrollViewer.Viewport.Height > 96, 10_000);
                    await SettleAsync(viewModel);
                    Assert.True(viewModel.HasTranscriptHistory);

                    await test(window, view, viewModel, scrollViewer);
                }
                finally
                {
                    window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    // Lets older exchanges be read, built and realized, then layout finish.
    private static async Task SettleAsync(ChatViewModel viewModel)
    {
        for (var i = 0; i < 100 && (viewModel.TranscriptHistory.HasPendingWork || TranscriptRealizationScheduler.Instance.HasPendingWork); i++)
        {
            await PumpAsync();
            await Task.Delay(10);
        }

        await PumpAsync();
    }

    [Fact]
    public async Task ClearingDataContext_DetachesMountedTurnHeightSubscriptions()
    {
        using var session = HeadlessTestSession.Start();

        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat();
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            data.Chats.Add(chat);

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1100,
                Height = 820,
                Content = view,
            };

            window.Show();
            try
            {
                await PumpAsync();
                await viewModel.LoadChatAsync(chat);
                await WaitUntilAsync(() => viewModel.MountedTranscriptTurns.Count > 0);

                var mountedTurn = viewModel.MountedTranscriptTurns[0];
                view.DataContext = null;

                mountedTurn.MeasuredHeight += 20;
                await PumpAsync();
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private static Chat CreateLongChat(int pairCount = 18)
    {
        var chat = new Chat { Title = "Scroll regression" };
        for (var i = 0; i < pairCount; i++)
        {
            chat.Messages.Add(new ChatMessage
            {
                Role = "user",
                Content = $"Question {i}: " + new string('q', 160)
            });
            chat.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"Answer {i}: " + new string('a', 280)
            });
        }

        return chat;
    }

    private static TranscriptTurn CreateCompletedAssistantTailTurn(
        string stableId = "turn:test-completed-assistant-tail")
    {
        var turn = new TranscriptTurn(stableId);
        for (var i = 0; i < 4; i++)
        {
            var message = new ChatMessage
            {
                Role = "assistant",
                Author = "Lumi",
                Content = $"Completed assistant stream segment {i}: " + new string('a', 1200),
                IsStreaming = false
            };

            turn.Items.Add(new AssistantMessageItem(new ChatMessageViewModel(message), showTimestamps: false));
        }

        return turn;
    }

    private static Point GetCenterPoint(Window window, Control target)
    {
        var topLeft = target.TranslatePoint(new Point(0, 0), window)
            ?? throw new InvalidOperationException("Target is not attached to the test window.");

        return topLeft + new Point(target.Bounds.Width / 2, target.Bounds.Height / 2);
    }

    // Where a reader grabs the transcript rail's thumb, in window coordinates.
    private static Point GetRailThumbCenter(Window window, StrataChatShell shell)
    {
        var rail = shell.TranscriptRail ?? throw new InvalidOperationException("The chat shows no transcript rail.");
        var origin = rail.TranslatePoint(default, window)
            ?? throw new InvalidOperationException("The rail is not attached to the test window.");
        var layout = rail.CurrentLayout();
        return origin + new Point(rail.Bounds.Width - 5, layout.ThumbTop + layout.ThumbLength / 2);
    }

    private static (string StableId, double ViewportY)? CaptureVisibleTurnAnchor(
        ChatView view,
        ScrollViewer scrollViewer)
    {
        var itemsHost = view.FindControl<TranscriptItemsControl>("Transcript")?.ItemsPanelRoot;
        if (itemsHost is null)
            return null;

        foreach (var control in itemsHost.GetVisualDescendants().OfType<TranscriptTurnControl>())
        {
            var point = control.TranslatePoint(default, scrollViewer);
            if (point is null || point.Value.Y + control.Bounds.Height < 0)
                continue;

            return control.Turn is null
                ? null
                : (control.Turn.StableId, point.Value.Y);
        }

        return null;
    }

    // The first visible turn whose content shows: what the reader sees first, which the transcript anchors on.
    private static (string StableId, double ViewportY)? CaptureShownTurnAnchor(ChatView view, ScrollViewer scrollViewer)
    {
        foreach (var control in GetVisibleTurnControls(view, scrollViewer))
        {
            if (control.ShowsContent && control.Turn is { } turn)
                return (turn.StableId, control.TranslatePoint(default, scrollViewer)!.Value.Y);
        }

        return null;
    }

    private static double? GetTurnViewportY(
        ChatView view,
        ScrollViewer scrollViewer,
        string stableId)
    {
        var itemsHost = view.FindControl<TranscriptItemsControl>("Transcript")?.ItemsPanelRoot;
        var control = itemsHost?.GetVisualDescendants()
            .OfType<TranscriptTurnControl>()
            .FirstOrDefault(turnControl => turnControl.Turn?.StableId == stableId);
        return control?.TranslatePoint(default, scrollViewer)?.Y;
    }

    private static IReadOnlyList<TranscriptTurnControl> GetVisibleTurnControls(
        ChatView view,
        ScrollViewer scrollViewer)
    {
        var itemsHost = view.FindControl<TranscriptItemsControl>("Transcript")?.ItemsPanelRoot;
        if (itemsHost is null)
            return Array.Empty<TranscriptTurnControl>();

        return itemsHost.GetVisualDescendants()
            .OfType<TranscriptTurnControl>()
            .Where(control =>
            {
                var point = control.TranslatePoint(default, scrollViewer);
                return point is not null
                    && point.Value.Y + control.Bounds.Height >= 0
                    && point.Value.Y <= scrollViewer.Viewport.Height;
            })
            .ToArray();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;

            await PumpAsync();
            await Task.Delay(20);
        }

        Assert.True(condition(), "Timed out waiting for the chat view to finish loading.");
    }

    private static async Task PumpUntilAsync(Func<bool> condition, int maxPumps)
    {
        for (var attempt = 0; attempt < maxPumps; attempt++)
        {
            if (condition())
                return;

            await PumpAsync();
        }

        Assert.True(condition(), "Timed out pumping the headless UI to the expected state.");
    }

    private static async Task DispatchAsync(
        HeadlessTestSession session,
        Func<Task> action,
        CancellationToken cancellationToken)
    {
        Exception? dispatchedException = null;
        await session.Dispatch(async () =>
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                dispatchedException = ex;
            }
        }, cancellationToken);

        if (dispatchedException is not null)
            ExceptionDispatchInfo.Capture(dispatchedException).Throw();
    }

    private static async Task PumpAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
