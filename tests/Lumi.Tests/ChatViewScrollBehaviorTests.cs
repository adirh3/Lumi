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
using Lumi.Views.Controls;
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
                    return !view.IsChatSurfaceLoading
                        && view.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer is not null;
                }, 10_000);
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var scroll = shell.TranscriptScrollViewer!;
                var transcript = view.FindControl<TranscriptViewport>("Transcript")!;
                var composer = view.FindControl<StrataChatComposer>("Composer")!;
                var container = view.FindControl<StackPanel>("ComposerContainer")!;
                var pane = view.FindControl<StrataBackdropBlur>("ComposerEdgeMaterial")!;
                var host = shell.GetVisualDescendants().OfType<Border>().Single(part => part.Name == "PART_ComposerHost");
                Assert.Same(transcript, scroll.Presenter!.Child);
                var cardFrost = composer.GetVisualDescendants().OfType<StrataBackdropBlur>()
                    .Single(control => control.Name == "PART_Backdrop");
                container.Transitions = null;
                // Animations are off: the first readable frame must already be final.
                Assert.Equal(1, transcript.Opacity);
                Assert.True((transcript.RenderTransform?.Value ?? Matrix.Identity).IsIdentity);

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
                    Assert.Equal(Top(host) - 12, Top(pane), 1);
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
                    var tail = Assert.IsType<TranscriptTurnControl>(transcript.Find(viewModel.TranscriptTurns[^1]));
                    var restingBottom = Top(tail) + tail.Bounds.Height;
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
                var transcript = Assert.IsType<TranscriptViewport>(view.FindControl<TranscriptViewport>("Transcript"));

                await WaitUntilAsync(() =>
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    return !view.IsChatSurfaceLoading;
                }, 10_000);

                Assert.True((transcript.RenderTransform?.Value ?? Matrix.Identity).IsIdentity);
                Assert.True(scrollViewer.Extent.Height > scrollViewer.Viewport.Height);

                var bottomOffset = scrollViewer.Offset.Y;
                scrollViewer.Offset = scrollViewer.Offset.WithY(Math.Max(0, bottomOffset - 220));
                window.UpdateLayout();
                Assert.Equal(1, transcript.Opacity);
                // The turns the scroll brought into view are realized first, so only the refresh could move them.
                await SettleAsync(viewModel, view);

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
    public async Task CompletedAssistantTailWhileScrolledUp_UpdatesIndexWithoutRepinning()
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
                var transcript = Assert.IsType<TranscriptViewport>(view.FindControl<TranscriptViewport>("Transcript"));

                // Measure scroll stability after the chat-open fade.
                await WaitUntilAsync(() =>
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    return !view.IsChatSurfaceLoading
                        && transcript.Opacity == 1
                        && (transcript.RenderTransform?.Value ?? Matrix.Identity).IsIdentity;
                });

                shell.JumpToLatest();
                await PumpAsync();

                Assert.True(scrollViewer.Extent.Height > scrollViewer.Viewport.Height);

                var bottomOffset = scrollViewer.Offset.Y;
                scrollViewer.Offset = scrollViewer.Offset.WithY(Math.Max(0, bottomOffset - 220));
                await WaitUntilAsync(() => !shell.IsFollowingTail && !shell.IsPinnedToBottom);
                await SettleAsync(viewModel, view);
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

                await SettleAsync(viewModel, view);
                var surface = view.FindControl<TranscriptViewport>("Transcript")!.Surface!;
                Assert.Equal(surface.Document.Count - 1, surface.Locate(assistantTurn)?.Index);

                Assert.False(shell.IsPinnedToBottom);
                var completedY = GetTurnViewportY(view, scrollViewer, readerAnchor!.Value.StableId);
                Assert.NotNull(completedY);
                Assert.InRange(Math.Abs(completedY.Value - readerAnchor.Value.ViewportY), 0, 2.0);
                shell.JumpToLatest();
                await SettleAsync(viewModel, view);
                Assert.True(transcript.Find(assistantTurn)?.ShowsContent);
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

                await SettleAsync(viewModel, view);
                var thumbCenter = GetRailThumbCenter(window, shell);
                var pointer = thumbCenter - new Vector(0, 32);
                window.MouseDown(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(pointer, RawInputModifiers.LeftMouseButton);
                await WaitUntilAsync(() => !shell.IsFollowingTail);
                await SettleAsync(viewModel, view);
                var thumbBefore = GetRailThumbCenter(window, shell);
                Assert.InRange(Math.Abs(thumbBefore.Y - pointer.Y), 0, 1);
                var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
                var surface = viewport.Surface!;
                var reader = GetVisibleTurnControls(view, scrollViewer).First(c => c.ShowsContent);
                var readerY = reader.TranslatePoint(default, scrollViewer)!.Value.Y;
                var readerOffset = scrollViewer.Offset.Y;
                var initial = surface.Locate(reader.Turn!)!.Value;

                var assistantTurn = CreateCompletedAssistantTailTurn("turn:test-drag-completed-assistant");
                var typingTurn = viewModel.TranscriptTurns.FirstOrDefault(static turn => turn.StableId == "turn:typing");
                var typingIndex = typingTurn is null ? -1 : viewModel.TranscriptTurns.IndexOf(typingTurn);
                if (typingIndex >= 0)
                    viewModel.TranscriptTurns.Insert(typingIndex, assistantTurn);
                else
                    viewModel.TranscriptTurns.Add(assistantTurn);

                viewModel.IsBusy = false;

                await SettleAsync(viewModel, view);
                Assert.Equal(surface.Document.Count - 1, surface.Locate(assistantTurn)?.Index);

                Assert.False(shell.IsFollowingTail);
                Assert.False(shell.IsPinnedToBottom);
                Assert.Same(reader, viewport.Find(reader.Turn!));
                var current = surface.Locate(reader.Turn!)!.Value;
                Assert.Same(initial.Slot, current.Slot);
                // Editing actions return when the reply finishes. Changes above the reader must be
                // compensated exactly, without moving either the message or the captured thumb.
                Assert.Equal(current.Top - initial.Top, scrollViewer.Offset.Y - readerOffset, 5);
                Assert.InRange(Math.Abs(reader.TranslatePoint(default, scrollViewer)!.Value.Y - readerY), 0, 1);
                Assert.Equal(thumbBefore.Y, GetRailThumbCenter(window, shell).Y, 5);

                var above = pointer - new Vector(0, 1);
                var offset = scrollViewer.Offset.Y;
                window.MouseMove(above, RawInputModifiers.LeftMouseButton);
                Assert.InRange(offset - scrollViewer.Offset.Y, 1, 30);
                await SettleAsync(viewModel, view);
                var releasedY = reader.TranslatePoint(default, scrollViewer)!.Value.Y;
                var heldY = GetRailThumbCenter(window, shell).Y;
                var rail = shell.TranscriptRail!;
                var held = rail.CurrentLayout();
                var generation = shell.ScrollGeneration;
                window.MouseUp(above, MouseButton.Left, RawInputModifiers.None);
                var jumped = Math.Abs(GetRailThumbCenter(window, shell).Y - heldY);
                Assert.True(jumped <= 1, $"Release delta {jumped:F3} DIP. Generation {generation}/{shell.ScrollGeneration}, " +
                    $"held {held}, released {rail.CurrentLayout()}, document {rail.DocumentLayout}.");
                await WaitForAsync(() => Math.Abs(rail.CurrentLayout().ThumbTop - rail.DocumentLayout.ThumbTop) < 0.5);
                await SettleAsync(viewModel, view);
                Assert.InRange(Math.Abs(reader.TranslatePoint(default, scrollViewer)!.Value.Y - releasedY), 0, 1);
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
                Assert.False(viewModel.IsTranscriptPinnedToBottom);
                var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
                var assistantTurn = CreateCompletedAssistantTailTurn();
                viewModel.TranscriptTurns.Add(assistantTurn);
                await SettleAsync(viewModel, view);
                Assert.True(shell.IsFollowingTail);
                Assert.True(shell.IsPinnedToBottom);
                var control = Assert.IsType<TranscriptTurnControl>(viewport.Find(assistantTurn));
                Assert.True(control.ShowsContent);
                Assert.InRange(Math.Abs(control.Bounds.Bottom + viewport.ContentBottom - viewport.Bounds.Height), 0, 1);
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
                var transcript = view.FindControl<TranscriptViewport>("Transcript")!;
                var document = transcript.Surface!.Document;
                Assert.Equal(viewModel.TranscriptTurns.Count, document.Count);
                TranscriptDocument.Slot?[] Slots() => Enumerable.Range(0, document.Count)
                    .Select(i => document.At(i).Slot).ToArray();
                var mountedBefore = Slots();

                // The rail is the transcript's scrollbar: drag its thumb.
                var thumbCenter = GetRailThumbCenter(window, shell);
                window.MouseDown(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(thumbCenter - new Vector(0, 8), RawInputModifiers.LeftMouseButton);
                await PumpAsync();

                scrollViewer.Offset = scrollViewer.Offset.WithY(0);
                await PumpAsync();
                await PumpAsync();

                Assert.Equal(mountedBefore, Slots());

                window.MouseUp(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                await PumpAsync();
                Assert.Equal(mountedBefore, Slots());

                shell.JumpToLatest();
                await PumpAsync();
                await PumpAsync();

                var mountedBeforeCaptureLost = Slots();
                thumbCenter = GetRailThumbCenter(window, shell);
                window.MouseDown(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(thumbCenter - new Vector(0, 8), RawInputModifiers.LeftMouseButton);
                await PumpAsync();

                scrollViewer.Offset = scrollViewer.Offset.WithY(0);
                await PumpAsync();
                await PumpAsync();

                Assert.Equal(mountedBeforeCaptureLost, Slots());

                var rail = shell.TranscriptRail!;
                rail.RaiseEvent(new PointerCaptureLostEventArgs(rail, null!));
                await PumpAsync();
                Assert.Equal(mountedBeforeCaptureLost, Slots());
                window.MouseUp(thumbCenter, MouseButton.Left, RawInputModifiers.None);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ScrollingTopToBottom_ReleasesAndRealizesActualTailAndRestoresFollowMode()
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

                await SettleAsync(viewModel, view);
                var actualTail = viewModel.TranscriptTurns[^1];
                var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
                var slot = viewport.Surface!.Locate(actualTail)!.Value.Slot;
                Assert.True(viewport.Find(actualTail)?.ShowsContent);

                shell.PreserveViewport();
                scrollViewer.Offset = scrollViewer.Offset.WithY(0);
                await PumpAsync();
                await PumpAsync();

                Assert.False(shell.IsFollowingTail);
                Assert.Null(viewport.Find(actualTail));
                Assert.Same(slot, viewport.Surface.Locate(actualTail)!.Value.Slot);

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
                    + $"distance={shell.CurrentDistanceFromBottom:F1}");
                Assert.True(shell.IsPinnedToBottom);

                await WaitUntilAsync(() =>
                {
                    var itemsHost = view.FindControl<TranscriptViewport>("Transcript");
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
                var transcript = Assert.IsType<TranscriptViewport>(view.FindControl<TranscriptViewport>("Transcript"));

                // Settle only the chat-open reveal, before scrolling queues the realization work under test.
                await WaitUntilAsync(() =>
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    return !view.IsChatSurfaceLoading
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
                await SettleAsync(viewModel, view);
                var topShown = transcript.Realized.First();
                var start = topShown.TranslatePoint(default, scrollViewer)!.Value.Y;
                var firstIndex = transcript.Surface!.Locate(topShown.Turn!)!.Value.Index;
                Assert.True(firstIndex > 0);
                scrollViewer.Offset = scrollViewer.Offset.WithY(scrollViewer.Offset.Y + start - 280);
                window.UpdateLayout();
                var anchor = CaptureShownTurnAnchor(view, scrollViewer);
                Assert.NotNull(anchor);
                var anchorControl = transcript.Realized.Single(c => c.Turn!.StableId == anchor.Value.StableId);
                var anchorTurn = anchorControl.Turn!;
                var y = anchor.Value.ViewportY;
                // Keep input flowing while the band expands above the previously shown content.
                for (var step = 0; step < 8; step++)
                {
                    scrollViewer.Offset = scrollViewer.Offset.WithY(scrollViewer.Offset.Y - 3.25);
                    y += 3.25;
                    await PumpAsync();
                    Assert.Same(anchorControl, transcript.Find(anchorTurn));
                    Assert.InRange(Math.Abs(anchorControl.TranslatePoint(default, scrollViewer)!.Value.Y - y), 0, 2);
                }
                await SettleAsync(viewModel, view);
                Assert.True(transcript.Surface.Locate(transcript.Realized.First().Turn!)!.Value.Index < firstIndex);
                Assert.False(shell.IsFollowingTail);
                Assert.InRange(Math.Abs(anchorControl.TranslatePoint(default, scrollViewer)!.Value.Y - y), 0, 2);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LogicalTranscript_MountsOnlyTheViewportAndReleasesDistantControls()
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
                var transcript = Assert.IsType<TranscriptViewport>(view.FindControl<TranscriptViewport>("Transcript"));
                await SettleAsync(viewModel, view);
                Assert.Equal(viewModel.TranscriptTurns.Count, transcript.Surface!.Document.Count);
                Assert.InRange(transcript.Children.Count, 1, viewModel.TranscriptTurns.Count / 4);
                Assert.Equal(transcript.Children.Count, viewModel.TranscriptTurns.Count(t => t.IsViewportActive));
                var lastControl = Assert.IsType<TranscriptTurnControl>(transcript.Find(viewModel.TranscriptTurns[^1]));
                Assert.True(lastControl.ShowsContent);
                var tail = viewModel.TranscriptTurns[^1];
                // A reply target has owner-specific chrome and must leave with its entire view.
                tail.Items.OfType<AssistantMessageItem>().Single().IsReplySource = true;
                var shell = Assert.IsType<StrataChatShell>(view.FindControl<StrataChatShell>("ChatShell"));
                var scrollViewer = Assert.IsType<ScrollViewer>(shell.TranscriptScrollViewer);
                shell.PreserveViewport();
                scrollViewer.Offset = scrollViewer.Offset.WithY(
                    Math.Max(0, (scrollViewer.Extent.Height - scrollViewer.Viewport.Height) * 0.5));

                await SettleAsync(viewModel, view);
                Assert.Null(transcript.Find(tail));
                Assert.False(tail.IsViewportActive);
                Assert.False(lastControl.IsAttachedToVisualTree());
                Assert.Empty(lastControl.Children);
                Assert.InRange(transcript.Children.Count, 1, viewModel.TranscriptTurns.Count / 4);
                var visibleAnchor = CaptureVisibleTurnAnchor(view, scrollViewer);
                Assert.NotNull(visibleAnchor);
                var visibleTurn = viewModel.TranscriptTurns.Single(turn => turn.StableId == visibleAnchor!.Value.StableId);
                Assert.True(transcript.Find(visibleTurn)?.ShowsContent);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MovingViewport_ReusesOnlyOffscreenShellsAndQuietsHoverOnNewRows()
    {
        using var session = HeadlessTestSession.Start();
        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(60);
            var data = new AppData { Settings = new UserSettings { AutoSaveChats = false, ShowAnimations = false } };
            data.Chats.Add(chat);
            using var vm = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = vm };
            var window = new Window { Width = 1100, Height = 820, Content = view };
            window.Show();
            try
            {
                await vm.LoadChatAsync(chat);
                await SettleAsync(vm, view);
                var panel = view.FindControl<TranscriptViewport>("Transcript")!;
                var viewer = view.FindControl<StrataChatShell>("ChatShell")!.TranscriptScrollViewer!;
                var initial = panel.Realized.ToDictionary(c => c, c => c.Turn!);
                var unchanged = panel.Realized.First(c => c.Bounds.Top > 0);
                var host = unchanged.Children[0];
                var rebound = TranscriptTurnControl.ReboundCount;
                var sawHover = false;
                viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y - 10);
                window.UpdateLayout();
                Assert.Same(unchanged, panel.Find(initial[unchanged]));
                Assert.Same(host, unchanged.Children[0]);
                for (var step = 0; step < 16; step++)
                {
                    viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y - 125);
                    window.UpdateLayout();
                    foreach (var row in panel.Realized)
                    {
                        Assert.Same(row, panel.Find(row.Turn!));
                        var message = Assert.Single(row.GetVisualDescendants().OfType<StrataChatMessage>());
                        Assert.True(message.IsHostScrolling);
                        Assert.False(ToolTip.GetServiceEnabled(message));
                        var text = Assert.Single(message.GetVisualDescendants().OfType<TranscriptTextContent>());
                        if (message.DataContext is UserMessageItem user)
                        {
                            Assert.Same(user, row.Turn!.Items.OfType<UserMessageItem>().Single());
                            Assert.Equal(user.Content, text.Text);
                            Assert.Same(user.BeginEditCommand, message.EditCommand);
                            if (!sawHover && row.Bounds.Top > panel.ContentTop && row.Bounds.Bottom < panel.Bounds.Height - panel.ContentBottom)
                            {
                                var parts = message.GetVisualDescendants().OfType<Border>();
                                var bubble = parts.Single(b => b.Name == "PART_Bubble");
                                window.MouseMove(GetCenterPoint(window, bubble));
                                Assert.True(message.IsPointerOver);
                                Assert.False(parts.Single(b => b.Name == "PART_ActionLayer").IsHitTestVisible);
                                Assert.False(ToolTip.GetServiceEnabled(bubble));
                                sawHover = true;
                            }
                        }
                        else
                        {
                            var answer = row.Turn!.Items.OfType<AssistantMessageItem>().Single();
                            Assert.Same(answer, message.DataContext);
                            Assert.Equal(answer.Content, text.Text);
                        }
                    }
                }
                Assert.True(sawHover);
                Assert.True(TranscriptTurnControl.ReboundCount > rebound);
                Assert.All(initial.Values, turn => Assert.False(turn.IsViewportActive));
                await SettleAsync(vm, view);
                await WaitForAsync(() => ToolTip.GetServiceEnabled(panel));
                Assert.All(panel.GetVisualDescendants().OfType<StrataChatMessage>(), m => Assert.False(m.IsHostScrolling));
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FarTurnJump_RealizesIndexedTurnAndBringsItIntoView()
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
                await SettleAsync(viewModel, view);
                var viewport = view.FindControl<TranscriptViewport>("Transcript")!;

                var targetTurn = viewModel.TranscriptTurns.First(static turn => turn.Items.Count > 0);
                Assert.Null(viewport.Find(targetTurn));

                viewModel.RequestMessageJump(targetTurn.Items.OfType<UserMessageItem>().Single().Message.Id);
                await SettleAsync(viewModel, view);
                var control = viewport.Find(targetTurn);
                Assert.NotNull(control);
                Assert.Same(targetTurn, control.Turn);
                Assert.Same(control, viewport.Find(targetTurn));
                Assert.True(control.ShowsContent);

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
    public async Task TrimAppendAndResize_KeepTheReaderAndUnaffectedHosts()
    {
        using var session = HeadlessTestSession.Start();
        await DispatchAsync(session, async () =>
        {
            var chat = CreateLongChat(60);
            var data = new AppData { Settings = new UserSettings { ShowAnimations = false, AutoSaveChats = false } };
            data.Chats.Add(chat);
            using var vm = new ChatViewModel(new DataStore(data), TestCopilot.Shared);
            var view = new ChatView { DataContext = vm };
            var window = new Window { Width = 1100, Height = 820, Content = view };
            window.Show();
            try
            {
                await vm.LoadChatAsync(chat);
                var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
                await SettleAsync(vm, view);
                var viewer = view.FindControl<StrataChatShell>("ChatShell")!.TranscriptScrollViewer!;
                viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y / 2);
                await SettleAsync(vm, view);
                var reader = GetVisibleTurnControls(view, viewer).First(c => c.Bounds.Bottom > 0);
                var host = reader.Children[0];
                var top = reader.Bounds.Top;
                var above = viewport.Realized.First(c => c.Bounds.Bottom < 0);
                above.MinHeight = above.Bounds.Height + 137;
                vm.TranscriptTurns.RemoveAt(0);
                vm.TranscriptTurns.Add(CreateCompletedAssistantTailTurn());
                await SettleAsync(vm, view);
                Assert.Same(reader, viewport.Find(reader.Turn!));
                Assert.Same(host, reader.Children[0]);
                Assert.InRange(Math.Abs(reader.Bounds.Top - top), 0, 1);
                window.Width = 680;
                await SettleAsync(vm, view);
                Assert.Same(host, reader.Children[0]);
                Assert.InRange(Math.Abs(reader.Bounds.Top - top), 0, 1);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WheelOverChatThatFits_DoesNotLeaveFollowMode()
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
                await WaitUntilAsync(() => !view.IsChatSurfaceLoading);

                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var viewer = shell.TranscriptScrollViewer!;
                Assert.True(viewer.Viewport.Height > 0 && viewer.Extent.Height <= viewer.Viewport.Height);
                var point = GetCenterPoint(window, viewer.GetVisualDescendants().OfType<StrataChatMessage>().First());
                window.MouseWheel(point, new Vector(0, -1), RawInputModifiers.None);
                window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.None);
                shell.NotifyTranscriptContentChanged();
                await PumpAsync();
                Assert.True(shell.IsPinnedToBottom);
                Assert.False(shell.HasNewContent);
            }
            finally { window.Close(); }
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
                    && view.FindControl<TranscriptViewport>("Transcript") is { HasPendingWork: false, Children.Count: > 0 });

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
                await SettleAsync(viewModel, view);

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

                var transcriptMessage = GetVisibleTurnControls(view, scrollViewer).SelectMany(c => c.GetVisualDescendants())
                    .OfType<StrataChatMessage>()
                    .First(message => message.IsEffectivelyVisible);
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
                    && view.FindControl<TranscriptViewport>("Transcript") is { HasPendingWork: false, Children.Count: > 0 });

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
                await SettleAsync(viewModel, view);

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
                await SettleAsync(viewModel, view);

                var transcriptMessage = GetVisibleTurnControls(view, scrollViewer).SelectMany(c => c.GetVisualDescendants())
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
                var generation = shell.ScrollGeneration;
                var anchor = CaptureShownTurnAnchor(view, scrollViewer)!.Value;
                var fromDraft = Shortcut(Key.Up);
                input.RaiseEvent(fromDraft);
                Assert.False(fromDraft.Handled);
                Assert.InRange(Math.Abs(scrollViewer.Offset.Y - beforeDraft), 0, 0.5);
                await SettleAsync(viewModel, view);
                // Earlier rows can still finish measuring from the previous shortcut.
                // Compensation changes the absolute offset, never the reader or intent.
                Assert.Equal(generation, shell.ScrollGeneration);
                var after = GetTurnViewportY(view, scrollViewer, anchor.StableId)!.Value;
                Assert.InRange(Math.Abs(after - anchor.ViewportY), 0, 0.5);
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
                await SettleAsync(vm, view);
                var input = view.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                Assert.True(input.Focus());
                var reader = GetVisibleTurnControls(view, viewer).First();
                var initialY = reader.Bounds.Y;
                window.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.None, null);
                await SettleAsync(vm, view);
                Assert.True(reader.IsAttachedToVisualTree());
                Assert.True(reader.Bounds.Y - initialY > viewer.Viewport.Height / 2,
                    $"PageUp moved the first visible message from {initialY} to {reader.Bounds.Y}.");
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
                await SettleAsync(vm, view);
                reader = GetVisibleTurnControls(view, viewer).First();
                initialY = reader.Bounds.Y;
                window.KeyPress(Key.PageUp, RawInputModifiers.Alt, PhysicalKey.None, null);
                await SettleAsync(vm, view);
                Assert.False(shell.IsFollowingTail);
                Assert.True(reader.IsAttachedToVisualTree());
                Assert.True(reader.Bounds.Y - initialY > viewer.Viewport.Height / 2);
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
                await SettleAsync(vm, view);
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
                && view.FindControl<TranscriptViewport>("Transcript")!.Realized.Where(c => c.ShowsContent && c.Bounds.Height > 0)
                    .SelectMany(c => c.Turn!.Items).OfType<UserMessageItem>()
                    .Any(item => item.Content == "Question 0"));
            await SettleAsync(vm, view);
            Assert.Equal(0, viewer.Offset.Y);
            Assert.Same(viewer, window.FocusManager?.GetFocusedElement());

            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.None, null);
            await WaitUntilAsync(() => shell.IsFollowingTail && shell.IsPinnedToBottom);
            Assert.Same(viewer, window.FocusManager?.GetFocusedElement());
        });
    }

    [Fact]
    public async Task BackToMessage_ScrollingUpOffersThePromptAndClickLandsItBelowTheHeader()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var button = view.FindControl<Button>("BackToMessageButton")!;
            var prompt = vm.TranscriptTurns.Single(t => t.Items.OfType<UserMessageItem>().Any(m => m.Content == "Question 11"));
            var point = viewer.TranslatePoint(new Point(200, 240), window)!.Value;
            Assert.False(button.IsVisible);

            window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.None);
            await SettleAsync(vm, view);
            Assert.True(button.IsEffectivelyVisible);
            Assert.Equal("Question 11", ToolTip.GetTip(button));
            Assert.Equal(96, shell.ReadingLineInset, 1);
            var center = button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;

            // The button doesn't swallow the wheel if it appears under the pointer.
            var before = viewer.Offset.Y;
            window.MouseWheel(center, new Vector(0, 1), RawInputModifiers.None);
            await SettleAsync(vm, view);
            Assert.True(viewer.Offset.Y < before);
            window.MouseWheel(center, new Vector(0, -1), RawInputModifiers.None);
            await SettleAsync(vm, view);
            Assert.False(button.IsVisible);
            Assert.False(shell.IsFollowingTail);

            window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.None);
            await SettleAsync(vm, view);
            window.MouseMove(center);
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            await SettleAsync(vm, view);
            Assert.False(button.IsVisible);
            Assert.Same(viewer, window.FocusManager?.GetFocusedElement());
            Assert.DoesNotContain(":focus-visible", viewer.Classes);
            Assert.InRange(GetTurnViewportY(view, viewer, prompt.StableId)!.Value, shell.ReadingLineInset - 8, shell.ReadingLineInset + 8);
            Assert.False(shell.IsFollowingTail);
        }, arrange: chat => chat.Messages[^1].Content = string.Join("\n\n", Enumerable.Repeat("A long reply.", 90)));
    }

    [Fact]
    public async Task BackToMessage_PassesAVisiblePromptBeforeOfferingTheOlderOne()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
            var button = view.FindControl<Button>("BackToMessageButton")!;
            var prompt = vm.TranscriptTurns.Single(t => t.Items.OfType<UserMessageItem>().Any(m => m.Content == "Question 11"));
            var top = viewport.Surface!.Locate(prompt)!.Value.Top + viewport.ContentTop;
            viewer.Offset = new Vector(0, top - shell.ReadingLineInset - 20);
            await SettleAsync(vm, view);
            Assert.False(button.IsVisible);

            viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y - viewer.Viewport.Height);
            await SettleAsync(vm, view);
            Assert.True(button.IsEffectivelyVisible);
            Assert.Equal("Question 10", ToolTip.GetTip(button));

            shell.JumpToLatest();
            await SettleAsync(vm, view);
            Assert.False(button.IsVisible);
            shell.PreserveViewport();
            shell.ScrollToVerticalOffset(viewer.Offset.Y - 100);
            await SettleAsync(vm, view);
            Assert.False(button.IsVisible);
        }, arrange: chat => chat.Messages[^3].Content = chat.Messages[^1].Content =
            string.Join("\n\n", Enumerable.Repeat("A long reply.", 90)));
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
                if (target.GetValue(view) is not TranscriptTarget { Turn: { } turn }
                    || turn.Items.OfType<UserMessageItem>().FirstOrDefault() is not { } item)
                    break;

                await SettleAsync(viewModel, view);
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
    public async Task ColdJumps_YieldToNewInputAnotherJumpAndLatest()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var marks = shell.CollectTranscriptMarks();
            var before = viewer.Offset.Y;
            shell.InvokeTranscriptMark(marks[0]);
            Assert.False(shell.IsFollowingTail);
            viewer.Offset = viewer.Offset.WithY(before - 0.375);
            await SettleAsync(vm, view);
            Assert.InRange(shell.CurrentDistanceFromBottom, 0.374, 0.376);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<StrataChatMessage>(), m => m.Classes.Contains("reply-flash"));

            shell.InvokeTranscriptMark(marks[1]);
            shell.InvokeTranscriptMark(marks[5]);
            await WaitForAsync(() => view.GetVisualDescendants().OfType<StrataChatMessage>()
                .Any(m => m.Classes.Contains("reply-flash") && m.DataContext is UserMessageItem { Content: "Question 5" }));
            await SettleAsync(vm, view);
            var landed = vm.TranscriptTurns.Single(t => t.Items.OfType<UserMessageItem>().Any(u => u.Content == "Question 5"));
            Assert.InRange(GetTurnViewportY(view, viewer, landed.StableId)!.Value, shell.ReadingLineInset - 8, shell.ReadingLineInset + 8);

            shell.InvokeTranscriptMark(marks[8]);
            shell.JumpToLatest();
            await SettleAsync(vm, view);
            Assert.True(shell.IsFollowingTail);
            Assert.Equal(0, shell.CurrentDistanceFromBottom, 5);

            // No movement is possible here. A downward wheel at the end still beats the cold read.
            Assert.False(vm.TranscriptHistory.Segments[2].IsHydrated);
            shell.InvokeTranscriptMark(marks[2]);
            Assert.Equal(0, shell.CurrentDistanceFromBottom, 5);
            window.MouseWheel(viewer.TranslatePoint(new Point(220, 250), window)!.Value, new Vector(0, -1), RawInputModifiers.None);
            Assert.True(shell.IsFollowingTail, "The end push must win before the pending read returns.");
            await SettleAsync(vm, view);
            Assert.True(shell.IsFollowingTail);
            Assert.Equal(0, shell.CurrentDistanceFromBottom, 5);

            // Paging from inside the transcript is handled by the shell, not the composer.
            shell.InvokeTranscriptMark(marks[0]);
            Assert.False(shell.IsFollowingTail);
            var child = viewer.GetVisualDescendants().OfType<StrataChatMessage>().First();
            child.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageDown });
            Assert.True(shell.IsFollowingTail);
            await SettleAsync(vm, view);
            Assert.Equal(0, shell.CurrentDistanceFromBottom, 5);

            shell.InvokeTranscriptMark(marks[3]);
            view.DataContext = null;
            view.DataContext = vm;
            await SettleAsync(vm, view);
            Assert.True(shell.IsFollowingTail);
            Assert.Equal(0, shell.CurrentDistanceFromBottom, 5);
        });
    }

    [Fact]
    public async Task DisjointStoredSeek_KeepsTheLastScreenUntilDataArrivesAndCancelsDemandOnReversal()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, vm, viewer) =>
        {
            var panel = Assert.IsType<TranscriptViewport>(viewer.Content);
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var first = vm.TranscriptHistory.Segments[0];
            Assert.False(first.IsHydrated);
            var before = panel.Realized.Select(row => (row, row.Turn, row.Bounds)).ToArray();
            var end = viewer.Offset.Y;
            viewer.ScrollToHome();
            // Force the layout pass between the pointer report and the queued SQLite read.
            panel.InvalidateMeasure();
            window.UpdateLayout();
            Assert.True(first.IsVisible);
            Assert.True(panel.HasPendingOffset);
            Assert.False(shell.IsFollowingTail);
            Assert.Equal(0, viewer.Offset.Y);
            Assert.Equal(end, panel.LayoutOffset);
            Assert.Equal(before, panel.Realized.Select(row => (row, row.Turn, row.Bounds)));
            viewer.ScrollToEnd();
            window.UpdateLayout();
            Assert.False(first.IsVisible);
            await SettleAsync(vm, view);
            Assert.False(first.IsHydrated);
            Assert.True(shell.IsFollowingTail);
            Assert.Equal(viewer.Offset.Y, panel.LayoutOffset);

            viewer.ScrollToHome();
            await SettleAsync(vm, view);
            Assert.True(first.IsHydrated);
            Assert.False(panel.HasPendingOffset);
            Assert.Equal(0, panel.LayoutOffset);
            Assert.Same(first, panel.Realized.First().Turn!.HistorySegment);
        });
    }

    [Fact]
    public async Task HomeThenImmediateNextMessage_UsesTheNewOffsetBeforeTheNextFrame()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, vm, viewer) =>
        {
            var home = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Home };
            window.RaiseEvent(home);
            Assert.True(home.Handled);
            Assert.Equal(0, viewer.Offset.Y);
            viewer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down,
                KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta | KeyModifiers.Alt : KeyModifiers.Control });
            await WaitForAsync(() => view.GetVisualDescendants().OfType<StrataChatMessage>()
                .Any(m => m.Classes.Contains("reply-flash") && m.DataContext is UserMessageItem { Content: "Question 1" }));
            await SettleAsync(vm, view);
            var target = vm.TranscriptTurns.Single(t => t.Items.OfType<UserMessageItem>().Any(u => u.Content == "Question 1"));
            var line = view.FindControl<StrataChatShell>("ChatShell")!.ReadingLineInset;
            Assert.InRange(GetTurnViewportY(view, viewer, target.StableId)!.Value, line - 4, line + 4);
        });
    }

    [Fact]
    public async Task MessageLinkWhileTheViewportHasNoHeight_WaitsForLayoutWithoutStartingARead()
    {
        using var session = HeadlessTestSession.Start();
        var id = Guid.Empty;
        await WithStoredHistoryAsync(session, async (window, view, vm, viewer) =>
        {
            var panel = view.FindControl<TranscriptViewport>("Transcript")!;
            panel.Height = 0;
            window.UpdateLayout();
            Assert.Equal(0, panel.Viewport.Height);
            vm.RequestMessageJump(id);
            await PumpAsync();
            Assert.True(view.FindControl<StrataChatShell>("ChatShell")!.IsFollowingTail);
            Assert.False(panel.HasPendingWork);
            Assert.False(vm.TranscriptHistory.HasPendingWork);
            Assert.False(vm.TranscriptHistory.Segments[1].IsHydrated);

            panel.ClearValue(Control.HeightProperty);
            await WaitForAsync(() => panel.GetVisualDescendants().OfType<StrataChatMessage>()
                .Any(m => m.Classes.Contains("reply-flash") && m.DataContext is UserMessageItem { Content: "Question 1" }));
            await SettleAsync(vm, view);
            var line = view.FindControl<StrataChatShell>("ChatShell")!.ReadingLineInset;
            Assert.InRange(GetTurnViewportY(view, viewer, $"turn:message:{id}")!.Value, line - 4, line + 4);
        }, arrange: chat => id = chat.Messages.Single(m => m.Content == "Question 1").Id);
    }

    [Fact]
    public async Task RapidRailPicks_SkipSupersededReads_ButKeepTheOtherWindowsDestination()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var first = view.FindControl<StrataChatShell>("ChatShell")!;
            var otherView = new ChatView { DataContext = vm };
            var otherWindow = new Window { Width = 720, Height = 640, Content = otherView };
            otherWindow.Show();
            try
            {
                await SettleAsync(vm, otherView);
                var second = otherView.FindControl<StrataChatShell>("ChatShell")!;
                var marks = first.CollectTranscriptMarks();
                second.InvokeTranscriptMark(second.CollectTranscriptMarks()[0]);
                for (var i = 0; i <= 6; i++) first.InvokeTranscriptMark(marks[i]);
                Assert.InRange(vm.TranscriptHistory.Segments.Count(s => s.IsLoading), 0, 2);
                await WaitForAsync(() => vm.TranscriptHistory.Segments[0].IsVisible
                    && vm.TranscriptHistory.Segments.Single(s => s.FirstMessageStart == "Question 6").IsVisible);
                await SettleAsync(vm, view);
                await SettleAsync(vm, otherView);
                Assert.Equal(0, second.VerticalOffset, 4);
                var target = vm.TranscriptTurns.Single(t => t.Items.OfType<UserMessageItem>().Any(u => u.Content == "Question 6"));
                Assert.InRange(GetTurnViewportY(view, viewer, target.StableId)!.Value, first.ReadingLineInset - 8, first.ReadingLineInset + 8);
                Assert.False(vm.TranscriptHistory.Segments[3].IsHydrated, "A stale jump built an exchange neither window reached.");
                Assert.All(vm.TranscriptHistory.Segments.Where(s => !s.IsHydrated), s => Assert.Null(s.Seed));
            }
            finally { otherWindow.Close(); }
        });
    }

    [Fact]
    public async Task Search_EnterDuringDebounceLandsFirstStoredHit_AndEscapeCancelsPendingNavigation()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var input = view.FindControl<TextBox>("SearchInput")!;
            view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F,
                KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control });
            await PumpAsync();
            input.Text = "Question ";
            await PumpAsync();
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await WaitForAsync(() => viewer.Offset.Y < 1 && view.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(block => block.SelectedText == "Question " && block.Text == "Question 0"));
            Assert.False(shell.IsFollowingTail);
            shell.JumpToLatest();
            await SettleAsync(vm, view);
            input.Text = "Question 4";
            await PumpAsync();
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await SettleAsync(vm, view);
            Assert.True(shell.IsFollowingTail);
            Assert.Equal(0, shell.CurrentDistanceFromBottom, 5);
            Assert.Empty(view.FindControl<TextBlock>("SearchMatchCounter")!.Text!);
        });
    }

    [Fact]
    public async Task Search_FirstEnterRevealsAndSelectsInstructionsInAMountedJobCard()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var wake = Assert.Single(viewer.GetVisualDescendants().OfType<RevealPanel>());
            Assert.False(wake.IsOpen);
            view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F,
                KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control });
            var input = view.FindControl<TextBox>("SearchInput")!;
            input.Text = "orchard";
            await PumpAsync();
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await WaitForAsync(() => wake.IsOpen);
            await SettleAsync(vm, view);
            Assert.Contains(wake.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.SelectedText == "orchard");
        }, arrange: chat => chat.Messages.Add(new ChatMessage
        {
            Role = "user", Author = "Lumi Job - Watcher",
            Content = ChatViewModel.BuildBackgroundJobPrompt(
                new BackgroundJob { Name = "Watcher", Prompt = "Check the orchard." }, "Scheduled check"),
        }));
    }

    [Fact]
    public async Task Search_OpensALongMessageOnlyForAHitInItsHiddenPart()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var message = Assert.Single(viewer.GetVisualDescendants().OfType<StrataReadMore>(), static fold => fold.IsFoldable);
            var folded = message.Bounds.Height;
            view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F,
                KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control });
            var input = view.FindControl<TextBox>("SearchInput")!;

            await FindAsync("orchard");
            Assert.False(message.IsExpanded);
            Assert.Equal(folded, message.Bounds.Height);

            var hit = await FindAsync("vineyard");
            Assert.True(message.IsExpanded);
            Assert.True(((UserMessageItem)message.DataContext!).IsExpanded);
            Assert.InRange(hit.TranslatePoint(default, viewer)!.Value.Y, -hit.Bounds.Height, viewer.Viewport.Height);

            async Task<SelectableTextBlock> FindAsync(string word)
            {
                input.Text = word;
                await PumpAsync();
                input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                SelectableTextBlock? found = null;
                await WaitForAsync(() => (found = message.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .FirstOrDefault(block => block.SelectedText == word)) is not null);
                await SettleAsync(vm, view);
                return found!;
            }
        }, arrange: chat => chat.Messages.Add(new ChatMessage
        {
            Role = "user", Author = Lumi.Remote.Protocol.RemoteChatSender.AuthorFor("Farm manager"),
            Content = "Check the orchard first.\n\n" + string.Join("\n\n", Enumerable.Range(1, 30).Select(i => $"- Step {i}"))
                + "\n\nThen the vineyard."
        }));
    }

    [Fact]
    public async Task Search_RollingTheMatchedTurnKeepsItsHighlightAndPosition()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var chat = vm.CurrentChat!;
            for (var i = 0; i < ChatViewModel.TailRollThreshold; i++)
                Append(new ChatMessage { Role = "tool", ToolName = "report_intent", ToolStatus = "Completed", ToolCallId = $"intent-{i}" });
            Append(new ChatMessage { Role = "user", Content = "Question 12" });
            await SettleAsync(vm, view);
            view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F,
                KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control });
            var input = view.FindControl<TextBox>("SearchInput")!;
            input.Text = "Question ";
            await PumpAsync();
            Previous();
            await WaitForAsync(() => Selected(12));
            Previous();
            await WaitForAsync(() => Selected(11));
            await vm.RollTailIntoHistoryAsync(chat);
            Assert.Equal("Question 12", Assert.Single(chat.Messages).Content);
            await SettleAsync(vm, view);
            Assert.True(Selected(11));
            Previous();
            await WaitForAsync(() => Selected(10));

            void Append(ChatMessage message)
            {
                chat.Messages.Add(message);
                vm.Messages.Add(new ChatMessageViewModel(message));
            }
            void Previous() => input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter, KeyModifiers = KeyModifiers.Shift });
            bool Selected(int i) => viewer.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(t => t.Text == $"Question {i}" && t.SelectedText == "Question ");
        });
    }

    [Fact]
    public async Task Search_LandsOnTheMatchedLineInsideAVeryTallStoredParagraph()
    {
        using var session = HeadlessTestSession.Start();
        const string needle = "orchard-marker";
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F,
                KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control });
            var input = view.FindControl<TextBox>("SearchInput")!;
            input.Text = needle;
            await PumpAsync();
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            SelectableTextBlock? Hit() => view.GetVisualDescendants().OfType<SelectableTextBlock>().FirstOrDefault(t => t.SelectedText == needle);
            await WaitForAsync(() => Hit() is not null);
            await SettleAsync(vm, view);
            var text = Hit()!;
            var line = text.TextLayout.HitTestTextPosition(text.SelectionStart);
            Assert.True(line.Y > viewer.Viewport.Height);
            var y = text.TranslatePoint(new Point(0, line.Y + text.Padding.Top), viewer)!.Value.Y;
            Assert.InRange(y, viewer.Viewport.Height * 0.25 - 3, viewer.Viewport.Height * 0.25 + 3);
        }, arrange: chat =>
        {
            var body = string.Concat(Enumerable.Repeat("This sentence wraps across the column. ", 200));
            chat.Messages[5].Content = body + needle + " " + body;
        });
    }

    [Fact]
    public async Task ReceiptSource_LandsOnItsBlockNotTheTopOfTheStoredAnswer()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            shell.InvokeTranscriptMark(shell.CollectTranscriptMarks().Single(mark => mark.Label == "Form submitted"));
            await WaitForAsync(() => view.GetVisualDescendants().OfType<StrataActionReceipt>().Any(c => c.Classes.Contains("reply-flash")));
            var receipt = view.GetVisualDescendants().OfType<StrataActionReceipt>().Single();
            var request = new Avalonia.Interactivity.RoutedEventArgs(StrataActionReceipt.SourceRequestedEvent);
            receipt.RaiseEvent(request);
            Assert.True(request.Handled);
            StrataInteractiveBlock? Block() => view.GetVisualDescendants().OfType<StrataInteractiveBlock>()
                .FirstOrDefault(b => b.Definition?.Id == "trip");
            await WaitForAsync(() => Block() is { Bounds.Height: > 0 } block
                && block.TranslatePoint(default, viewer) is { } p && Math.Abs(p.Y - shell.ReadingLineInset) <= 4);
            await SettleAsync(vm, view);
            Assert.InRange(Block()!.TranslatePoint(default, viewer)!.Value.Y, shell.ReadingLineInset - 4, shell.ReadingLineInset + 4);
        }, withInputs: true, arrange: chat =>
        {
            var receipt = chat.Messages.Single(m => m.InteractionReceipt is not null).InteractionReceipt!;
            var source = chat.Messages.Single(m => m.Id == receipt.SourceMessageId);
            source.Content += "\n\n```form\n" + """{"id":"trip","title":"Trip","fields":[{"id":"dest","label":"Destination"}]}""" + "\n```";
        });
    }

    [Fact]
    public async Task Companion_StoredLinkAndSearchLandOnTheActualBubbles()
    {
        using var session = HeadlessTestSession.Start();
        var first = Guid.Empty;
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            vm.RequestMessageJump(first);
            await WaitForAsync(() => view.GetVisualDescendants().OfType<StrataChatBubble>()
                .Any(b => b.Classes.Contains("reply-flash") && b.DataContext is CompanionBubbleItem { Text: "Question 2" }));
            await SettleAsync(vm, view);
            var user = view.GetVisualDescendants().OfType<StrataChatBubble>()
                .Single(b => b.DataContext is CompanionBubbleItem { Text: "Question 2" });
            Assert.InRange(user.TranslatePoint(default, viewer)!.Value.Y, shell.ReadingLineInset - 4, shell.ReadingLineInset + 4);
            var glow = user.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Bubble").BoxShadow;
            Assert.True(glow.Count > 0 && glow[0].IsInset);

            view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F,
                KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control });
            var input = view.FindControl<TextBox>("SearchInput")!;
            input.Text = "apricots";
            await PumpAsync();
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await WaitForAsync(() => view.GetVisualDescendants().OfType<SelectableTextBlock>().Any(b => b.SelectedText == "apricots"));
            await SettleAsync(vm, view);
            var hit = view.GetVisualDescendants().OfType<SelectableTextBlock>().Single(b => b.SelectedText == "apricots");
            Assert.NotNull(hit.FindAncestorOfType<StrataChatBubble>());
            Assert.InRange(hit.TranslatePoint(default, viewer)!.Value.Y, shell.ReadingLineInset, viewer.Viewport.Height / 2);
        }, arrange: chat =>
        {
            chat.IsCompanion = true;
            first = chat.Messages.Single(m => m.Content == "Question 2").Id;
            var index = chat.Messages.FindIndex(m => m.Content == "Question 7");
            chat.Messages.Insert(index + 1, new ChatMessage { Role = "tool", ToolName = "send_message", ToolCallId = "fruit",
                ToolStatus = "Completed", Content = """{"message":"Checking the apricots."}""" });
        });
    }

    [Fact]
    public async Task WorkspaceActivity_LandsOnTheExactStepInsideStoredGroupedWork()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            await WaitForAsync(() => vm.Workspace.Activity.Items.Any(row => row.IsQuestion));
            var question = vm.Workspace.Activity.Items.Single(row => row.IsQuestion);
            question.JumpCommand.Execute(null);
            await WaitForAsync(() => view.GetVisualDescendants().OfType<StrataQuestionCard>().Any(card => card.IsEffectivelyVisible));
            await SettleAsync(vm, view);
            var card = view.GetVisualDescendants().OfType<StrataQuestionCard>().Single(c => c.IsEffectivelyVisible);
            Assert.InRange(card.TranslatePoint(default, viewer)!.Value.Y, shell.ReadingLineInset - 8, shell.ReadingLineInset + 8);

            var search = vm.Workspace.Activity.Items.Single(row => row.Title == "orchard opening hours");
            search.JumpCommand.Execute(null);
            Control? Step() => view.GetVisualDescendants().OfType<Control>().FirstOrDefault(c =>
                c.IsEffectivelyVisible && c.Bounds.Height > 0 && c.DataContext is ToolCallItemBase { StableId: "tool:orchard" });
            await WaitForAsync(() => Step() is not null);
            await SettleAsync(vm, view);
            var step = Step()!;
            var inner = step.FindAncestorOfType<ScrollViewer>()!;
            Assert.NotSame(viewer, inner);
            Assert.True(inner.Offset.Y > 0);
            Assert.InRange(step.TranslatePoint(default, inner)!.Value.Y, -1, inner.Viewport.Height - 1);
            Assert.InRange(step.TranslatePoint(default, viewer)!.Value.Y, shell.ReadingLineInset - 8, shell.ReadingLineInset + 8);
        }, withInputs: true, arrange: chat =>
        {
            var index = chat.Messages.FindIndex(m => m.Content == "Question 7") + 1;
            chat.Messages.Insert(index++, new ChatMessage { Role = "assistant", IsProgress = true, Content = "Checking hours." });
            for (var i = 0; i < 24; i++)
                chat.Messages.Insert(index++, new ChatMessage { Role = "tool", ToolName = "view", ToolStatus = "Completed",
                    ToolCallId = $"view-{i}", Content = """{"path":"README.md"}""" });
            chat.Messages.Insert(index, new ChatMessage { Role = "tool", ToolName = "web_search", ToolStatus = "Completed",
                ToolCallId = "orchard", Content = """{"query":"orchard opening hours"}""" });
        });
    }

    [Fact]
    public async Task DenseRail_AnUndrawnMessageCanStillBePreviewedAndClicked()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (window, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var rail = shell.TranscriptRail!;
            var panel = view.FindControl<TranscriptViewport>("Transcript")!;
            var origin = rail.TranslatePoint(default, window)!.Value;
            var x = origin.X + rail.Bounds.Width - 6;
            window.MouseMove(new Point(x, origin.Y + rail.Bounds.Height / 2));
            await WaitForAsync(() => rail.IsOpen);
            Assert.InRange(rail.Marks.Count, 1, (int)rail.Bounds.Height + 4);
            var drawn = rail.Marks.Select(mark => mark.Text).ToHashSet();
            var segment = vm.TranscriptHistory.Segments.Skip(700).First(s => !drawn.Contains(s.FirstMessageStart!));
            var row = panel.Surface!.Document.FindExchange(segment.StartSeq)!.Value;
            Assert.Null(row.Slot);
            var point = new Point(x, origin.Y + rail.CurrentLayout().MarkY(panel.ContentTop + row.Top));
            window.MouseMove(point);
            await PumpAsync();
            Assert.Equal(segment.FirstMessageStart, rail.FocusedMark?.Text);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await WaitForAsync(() => segment.IsHydrated && segment.IsVisible);
            await SettleAsync(vm, view);
            var target = segment.Turns!.Single(t => t.Items.OfType<UserMessageItem>().Any());
            Assert.InRange(GetTurnViewportY(view, viewer, target.StableId)!.Value, shell.ReadingLineInset - 8, shell.ReadingLineInset + 8);
        }, arrange: chat =>
        {
            for (var i = 0; i < 1800; i++)
            {
                chat.Messages.Add(new ChatMessage { Role = "user", Content = $"Prompt {i}" });
                chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "OK" });
            }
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
            Assert.True(Assert.IsType<TranscriptTarget>(mark.Tag).Segment is { StartsWithUserMessage: true, IsHydrated: false });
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
            await SettleAsync(viewModel, view);

            var landed = Assert.IsType<TranscriptTurn>(Assert.IsType<TranscriptTarget>(target.GetValue(view)).Turn);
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
            Assert.True(Assert.IsType<TranscriptTarget>(question.Tag).Segment is { IsHydrated: false });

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
            await SettleAsync(viewModel, view);

            var card = view.FindControl<TranscriptViewport>("Transcript")!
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
            var landed = Assert.IsType<TranscriptTurn>(Assert.IsType<TranscriptTarget>(target.GetValue(view)).Turn);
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
                foreach (var distance in new[] { 60, 240, 400, 260, 180, 120 })
                {
                    window.MouseMove(thumbCenter - new Vector(0, distance), RawInputModifiers.LeftMouseButton);
                    Assert.Contains(":dragging", rail.Classes);
                    Assert.False(shell.IsFollowingTail);
                }
                await PumpAsync();
                var viewport = Assert.IsType<TranscriptViewport>(scrollViewer.Content);
                Assert.Equal(scrollViewer.Offset.Y, viewport.LayoutOffset, 5);
                Assert.Contains(viewport.Realized, row => row.Bounds.Top < 300 && row.Bounds.Bottom >= 300);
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

                // A drag all the way back to the live edge follows again, even as heights settle.
                thumbCenter = GetRailThumbCenter(window, shell);
                var pastEnd = thumbCenter + new Vector(0, rail.Bounds.Height);
                window.MouseDown(thumbCenter, MouseButton.Left);
                window.MouseMove(pastEnd, RawInputModifiers.LeftMouseButton);
                window.MouseUp(pastEnd, MouseButton.Left);
                await SettleAsync(viewModel, view);
                Assert.True(shell.IsFollowingTail);
                Assert.Equal(0, shell.CurrentDistanceFromBottom, 4);
                Assert.DoesNotContain(":dragging", rail.Classes);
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

#if DEBUG
    [Fact]
    public async Task TranscriptBenchmark_DistinguishesHiddenContentFromVisibleStoredHistory()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var transcript = view.FindControl<TranscriptViewport>("Transcript")!;
            var probe = new MemoryDiagnostics.TranscriptViewportProbe(viewer);
            await WaitForAsync(() => transcript.Opacity == 1 && probe.BlankFraction() <= 0.02);
            transcript.Transitions = null;
            transcript.Opacity = 0;
            Assert.Equal(1, probe.BlankFraction());
            transcript.Opacity = 1;
            Assert.True(MemoryDiagnostics.TranscriptViewportProbe.MoveTo(viewer, 0) > 0);
            var first = vm.TranscriptHistory.Segments[0].StartSeq;
            await WaitForAsync(() => probe.Measure(out var exchange) <= 0.02 && exchange == first);
        });
    }
#endif

    [Fact]
    public async Task ScrollingUpThroughStoredHistory_KeepsWhatIsOnScreenInPlace()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, viewModel, scrollViewer) =>
        {
            // Where each built turn near the viewport is.
            Dictionary<string, double> Positions() => viewModel.TranscriptTurns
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
                await SettleAsync(viewModel, view);
                foreach (var (id, now) in Positions())
                {
                    if (before.TryGetValue(id, out var was) && Math.Abs(now - (was + scrolled)) > 2)
                        drifts.Add($"step {step}: {id} moved {now - (was + scrolled):0} px ({was:0.0} to {now:0.0} at {from:0.0} -> {scrollViewer.Offset.Y:0.0}, delta {scrolled:0.0})");
                }
            }

            Assert.True(scrollViewer.Offset.Y <= 1, "The scroll did not reach the top of the chat.");
            Assert.True(drifts.Count == 0, string.Join(Environment.NewLine, drifts));
        });
    }

    [Fact]
    public async Task RebuildingOnlyTheTail_KeepsTheStoredReaderAndItsMountedContent()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y / 2);
            await SettleAsync(vm, view);
            var reader = GetVisibleTurnControls(view, viewer).First(control => control.ShowsContent);
            var turn = reader.Turn!;
            Assert.NotNull(turn.HistorySegment);
            var y = reader.Bounds.Y;
            vm.RebuildTranscript();
            await SettleAsync(vm, view);
            Assert.Same(reader, view.FindControl<TranscriptViewport>("Transcript")!.Find(turn));
            Assert.Equal(y, reader.Bounds.Y, 2);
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
                await SettleAsync(viewModel, view);

                // A turn with folded work, shown, its top just above the viewport and its answer on screen.
                var turns = viewModel.TranscriptTurns.ToList();
                var work = turns.Where(static turn => turn.Items.OfType<TurnSummaryItem>().Any()).ElementAt(4);
                var next = turns[turns.IndexOf(work) + 1];
                var summary = work.Items.OfType<TurnSummaryItem>().First();
                Assert.False(summary.IsExpanded);
                Assert.True(view.FindControl<TranscriptViewport>("Transcript")!.RequestTurn(work));
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    await WaitUntilAsync(() => GetTurnViewportY(view, scrollViewer, work.StableId) is not null);
                    var y = GetTurnViewportY(view, scrollViewer, work.StableId)!.Value;
                    scrollViewer.Offset = scrollViewer.Offset.WithY(scrollViewer.Offset.Y + y + 8);
                    await SettleAsync(viewModel, view);
                }

                var top = GetTurnViewportY(view, scrollViewer, work.StableId)!.Value;
                var nextTop = GetTurnViewportY(view, scrollViewer, next.StableId)!.Value;
                Assert.InRange(top, -20, -1);
                Assert.InRange(nextTop, 0, scrollViewer.Viewport.Height);
                Assert.True(view.FindControl<TranscriptViewport>("Transcript")!.GetVisualDescendants()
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
        bool withInputs = false,
        Action<Chat>? arrange = null)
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

                arrange?.Invoke(chat);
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
                    await SettleAsync(viewModel, view);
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
    private static async Task SettleAsync(ChatViewModel viewModel, ChatView view)
    {
        var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
        await PumpAsync();
        await WaitUntilAsync(() =>
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            return !view.IsChatSurfaceLoading && !viewModel.TranscriptHistory.HasPendingWork
                && !viewport.HasPendingWork && viewport.IsMeasureValid && viewport.IsArrangeValid && viewport.Children.Count > 0
                && viewport.Opacity == 1 && (viewport.RenderTransform?.Value ?? Matrix.Identity).IsIdentity;
        }, 5000);
        await PumpAsync();
    }

    [Fact]
    public async Task SecondWindowOpeningSameChat_DoesNotHideOrMoveTheFirstReader()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var transcript = view.FindControl<TranscriptViewport>("Transcript")!;
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            viewer.ScrollToHome();
            await SettleAsync(vm, view);
            var reader = transcript.Realized.First();
            var exchange = vm.TranscriptHistory.Segments[0];
            Assert.Same(exchange, reader.Turn!.HistorySegment);
            var second = new ChatView { DataContext = vm };
            var other = new Window { Width = 680, Height = 640, Content = second };
            other.Show();
            try
            {
                Assert.Equal(1, transcript.Opacity);
                Assert.False(view.FindControl<Panel>("LoadingOverlay")!.IsVisible);
                await SettleAsync(vm, second);
                var secondShell = second.FindControl<StrataChatShell>("ChatShell")!;
                Assert.True(secondShell.IsPinnedToBottom);
                Assert.False(shell.IsFollowingTail);
                Assert.Equal(1, exchange.Viewers);
                secondShell.TranscriptScrollViewer!.ScrollToHome();
                await SettleAsync(vm, second);
                Assert.Equal(2, exchange.Viewers);
                var copy = second.FindControl<TranscriptViewport>("Transcript")!.Realized.First();
                Assert.Same(reader.Turn, copy.Turn);
                Assert.NotSame(reader.Children[0], copy.Children[0]);
            }
            finally { other.Close(); }
            Assert.Equal(1, exchange.Viewers);
            Assert.Same(reader, transcript.Realized.First());
            Assert.True(reader.ShowsContent);
            Assert.Equal(0, transcript.Offset.Y);
        });
    }

    [Fact]
    public async Task SwitchingChats_ResumesInsideTheGrowingAnswerButFollowsTheOtherChat()
    {
        using var session = HeadlessTestSession.Start();
        await DispatchAsync(session, async () =>
        {
            var reading = CreateLongChat(1);
            var following = CreateLongChat(1);
            var body = string.Join("\n\n", Enumerable.Range(1, 100).Select(i => $"Paragraph {i} of the answer."));
            foreach (var chat in new[] { reading, following })
            {
                chat.Messages[^1].Content = body;
                chat.Messages[^1].IsStreaming = true;
            }

            var data = new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false, ShowAnimations = false },
                Chats = [reading, following]
            };
            using var main = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(), startBackgroundJobs: false);
            var view = new ChatView();
            view.Bind(StyledElement.DataContextProperty, new Avalonia.Data.Binding(nameof(MainViewModel.ChatVM)) { Source = main });
            var window = new Window { Width = 1100, Height = 820, Content = view };
            window.Show();
            try
            {
                async Task Open(Chat chat)
                {
                    Assert.True(await main.OpenChatByIdAsync(chat.Id));
                    await SettleAsync(main.ChatVM, view);
                }

                await Open(reading);
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var viewer = shell.TranscriptScrollViewer!;
                var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
                var answer = main.ChatVM.TranscriptTurns.Single(turn => turn.Items.OfType<AssistantMessageItem>().Any());
                var stream = main.ChatVM.Messages[^1];
                const string paragraph = "Paragraph 50 of the answer.";
                viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + MarkerY(viewer, paragraph) - shell.ReadingLineInset + 3);
                await SettleAsync(main.ChatVM, view);
                var before = viewport.Find(answer)!.Bounds;
                var beforeY = MarkerY(viewer, paragraph);
                Assert.True(before.Top < -viewer.Viewport.Height);
                Assert.False(shell.IsFollowingTail);

                await Open(following);
                Assert.True(shell.IsFollowingTail);
                var tail = main.ChatVM.Messages[^1];
                var end = viewer.Offset.Y;
                stream.Message.Content += "\n\n" + body;
                stream.NotifyContentChanged();
                await Open(reading);
                Assert.False(shell.IsFollowingTail);
                var after = viewport.Find(answer)!.Bounds;
                Assert.True(after.Height > before.Height + viewer.Viewport.Height);
                Assert.InRange(MarkerY(viewer, paragraph) - beforeY, -1, 1);

                tail.Message.Content += "\n\n" + body;
                tail.NotifyContentChanged();
                await Open(following);
                Assert.True(shell.IsFollowingTail);
                Assert.Equal(0, shell.CurrentDistanceFromBottom, 4);
                Assert.True(viewer.Offset.Y > end + viewer.Viewport.Height);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReturningAfterStreamCompletion_KeepsTheAnswerWhenEarlierWorkFolds()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
            void Append(ChatMessage message)
            {
                vm.CurrentChat!.Messages.Add(message);
                vm.Messages.Add(new ChatMessageViewModel(message));
            }

            Append(new ChatMessage { Role = "user", Content = "Explain the results." });
            Append(new ChatMessage { Role = "assistant", Content = string.Concat(Enumerable.Repeat("Checking the source. ", 60)) });
            Append(new ChatMessage { Role = "tool", ToolName = "view", ToolCallId = "check", ToolStatus = "Completed", Content = "{}" });
            Append(new ChatMessage { Role = "reasoning", Content = "Comparing the results." });
            var prose = string.Concat(Enumerable.Repeat("The results show the following pattern. ", 180));
            const string marker = "start-of-the-interpretation";
            Append(new ChatMessage
            {
                Role = "assistant", IsStreaming = true,
                Content = $"## Analysis\n\n{prose}\n\n## Interpretation\n\n{marker}\n\n{prose}"
            });
            var stream = vm.Messages[^1];
            var turn = vm.TranscriptTurns[^1];
            await SettleAsync(vm, view);
            viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + MarkerY(viewer, marker) - shell.ReadingLineInset + 3);
            await SettleAsync(vm, view);
            var before = MarkerY(viewer, marker);
            Assert.InRange(before, shell.ReadingLineInset - 5, shell.ReadingLineInset);
            var height = viewport.Find(turn)!.Bounds.Height;

            view.DataContext = null;
            stream.Message.IsStreaming = false;
            stream.NotifyStreamingEnded();
            Assert.IsType<TurnSummaryItem>(turn.Items[0]);
            view.DataContext = vm;
            await SettleAsync(vm, view);
            Assert.True(viewport.Find(turn)!.Bounds.Height < height);
            Assert.InRange(MarkerY(viewer, marker) - before, -1, 1);
        });
    }

    [Fact]
    public async Task ReturningNearTheEnd_WaitsForTheFollowingCommentsToBeMeasured()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var answer = vm.TranscriptTurns[^1];
            var followUp = new ChatMessage
            {
                Role = "user", Content = "A few questions.",
                Comments = Enumerable.Range(1, 7).Select(i => new MessageComment
                {
                    MessageId = vm.CurrentChat!.Messages[^1].Id,
                    Quote = $"Excerpt {i}", Text = "Can you clarify this?\nHow does it affect the result?"
                }).ToList()
            };
            vm.CurrentChat!.Messages.Add(followUp);
            vm.Messages.Add(new ChatMessageViewModel(followUp));
            await SettleAsync(vm, view);
            Assert.True(viewport.RequestTurn(answer));
            await SettleAsync(vm, view);
            viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + viewport.Find(answer)!.Bounds.Bottom - shell.ReadingLineInset - 180);
            await SettleAsync(vm, view);
            var before = viewport.Find(answer)!.Bounds.Bottom;
            Assert.InRange(before - shell.ReadingLineInset, 178, 182);
            Assert.True(shell.CurrentDistanceFromBottom > 0);

            view.DataContext = null;
            view.DataContext = vm;
            await SettleAsync(vm, view);
            Assert.InRange(viewport.Find(answer)!.Bounds.Bottom - before, -1, 1);
        }, arrange: chat => chat.Messages[^1].Content = string.Concat(Enumerable.Repeat("An example from the answer. ", 350)));
    }

    private static double MarkerY(ScrollViewer viewer, string marker)
    {
        foreach (var block in StrataTextSelection.TextBlocksIn(viewer))
        {
            var index = StrataTextSelection.GetSelectableText(block).IndexOf(marker, StringComparison.Ordinal);
            if (index < 0) continue;
            var line = block.TextLayout.HitTestTextPosition(index);
            return block.TranslatePoint(new Point(0, line.Y + block.Padding.Top), viewer)!.Value.Y;
        }
        throw new InvalidOperationException($"Expected a rendered line containing {marker}.");
    }

    [Fact]
    public async Task ReturningToAReleasedExchange_RestoresTheSameLineOfTheStoredAnswer()
    {
        using var session = HeadlessTestSession.Start();
        const string marker = "reading-position-marker";
        var answerId = Guid.Empty;
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            var exchange = vm.TranscriptHistory.Segments[2];

            vm.RequestMessageJump(answerId);
            await WaitForAsync(() => StrataTextSelection.TextBlocksIn(viewer)
                .Any(t => StrataTextSelection.GetSelectableText(t).Contains(marker, StringComparison.Ordinal)));
            await SettleAsync(vm, view);
            viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + MarkerY(viewer, marker) - shell.ReadingLineInset + 3);
            await SettleAsync(vm, view);
            var before = MarkerY(viewer, marker);
            Assert.InRange(before, shell.ReadingLineInset - 5, shell.ReadingLineInset);

            view.DataContext = null;
            vm.ReleaseIdleHistory();
            Assert.False(exchange.IsHydrated);
            view.DataContext = vm;
            await SettleAsync(vm, view);
            Assert.False(shell.IsFollowingTail);
            Assert.True(exchange.IsHydrated);
            Assert.InRange(MarkerY(viewer, marker) - before, -1, 1);
        }, arrange: chat =>
        {
            var prose = string.Concat(Enumerable.Repeat("This sentence wraps across the column. ", 200));
            chat.Messages[5].Content = prose + "\n\n" + marker + "\n\n" + prose;
            answerId = chat.Messages[5].Id;
        });
    }

    [Fact]
    public async Task ReturningAfterTheLiveAnswerRolledIntoHistory_FindsTheTurnThatStartedWithATool()
    {
        using var session = HeadlessTestSession.Start();
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y - viewer.Viewport.Height);
            await SettleAsync(vm, view);
            var before = CaptureShownTurnAnchor(view, viewer)!.Value;
            Assert.StartsWith("turn:tool:", before.StableId);
            Assert.True(before.ViewportY < -viewer.Viewport.Height);
            view.DataContext = null;

            var chat = vm.CurrentChat!;
            var next = new ChatMessage { Role = "user", Content = "Next question" };
            chat.Messages.Add(next);
            vm.Messages.Add(new ChatMessageViewModel(next));
            await vm.RollTailIntoHistoryAsync(chat);
            Assert.Same(next, Assert.Single(chat.Messages));
            vm.ReleaseIdleHistory();

            view.DataContext = vm;
            await SettleAsync(vm, view);
            Assert.False(shell.IsFollowingTail);
            Assert.InRange(GetTurnViewportY(view, viewer, before.StableId)!.Value - before.ViewportY, -1, 1);
        }, arrange: chat =>
        {
            var answer = chat.Messages[^1];
            chat.Messages.RemoveAt(chat.Messages.Count - 1);
            chat.Messages.Add(new ChatMessage { Role = "tool", ToolName = "view", ToolCallId = "read", ToolStatus = "Completed", Content = "{}" });
            for (var i = 0; i < ChatViewModel.TailRollThreshold; i++)
                chat.Messages.Add(new ChatMessage { Role = "tool", ToolName = "report_intent", ToolCallId = $"intent-{i}", ToolStatus = "Completed" });
            answer.Content = string.Join("\n\n", Enumerable.Range(0, 120).Select(i => $"Line {i} of a long answer."));
            chat.Messages.Add(answer);
        });
    }

    [Fact]
    public async Task ReturningToAChat_MessageLinkAndJumpToLatestTakePrecedenceOverTheSavedPosition()
    {
        using var session = HeadlessTestSession.Start();
        var link = Guid.Empty;
        await WithStoredHistoryAsync(session, async (_, view, vm, viewer) =>
        {
            var shell = view.FindControl<StrataChatShell>("ChatShell")!;
            viewer.ScrollToHome();
            await SettleAsync(vm, view);
            view.DataContext = null;
            vm.ReleaseIdleHistory();
            view.DataContext = vm;
            vm.RequestMessageJump(link);
            await SettleAsync(vm, view);
            Assert.InRange(GetTurnViewportY(view, viewer, $"turn:message:{link}")!.Value, shell.ReadingLineInset - 8, shell.ReadingLineInset + 8);

            view.DataContext = null;
            vm.ReleaseIdleHistory();
            // Go to latest after the saved exchange has been read, but before its pending jump can land.
            var interrupted = false;
            vm.TranscriptHistory.ExchangeChanged += GoToLatest;
            view.DataContext = vm;
            await SettleAsync(vm, view);
            vm.TranscriptHistory.ExchangeChanged -= GoToLatest;
            Assert.True(interrupted);
            Assert.True(shell.IsFollowingTail);
            Assert.Equal(0, shell.CurrentDistanceFromBottom, 4);

            view.DataContext = null;
            view.DataContext = vm;
            await SettleAsync(vm, view);
            Assert.True(shell.IsFollowingTail);
            Assert.Equal(0, shell.CurrentDistanceFromBottom, 4);

            void GoToLatest(TranscriptHistorySegment segment, TranscriptHistory.Mutation change)
            {
                if (segment != vm.TranscriptHistory.Segments[4] || change != TranscriptHistory.Mutation.Hydrate) return;
                interrupted = true;
                shell.JumpToLatest();
            }
        }, arrange: chat => link = chat.Messages.Single(m => m.Content == "Question 4").Id);
    }

    [Fact]
    public async Task SwitchingLoadedSurfaces_StartsAtLatest_AndReattachingRestoresNavigation()
    {
        using var session = HeadlessTestSession.Start();
        await DispatchAsync(session, async () =>
        {
            var first = CreateLongChat();
            var second = CreateLongChat(30);
            var data = new AppData { Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false } };
            data.Chats.Add(first);
            data.Chats.Add(second);
            var store = new DataStore(data);
            using var left = new ChatViewModel(store, TestCopilot.Shared);
            using var right = new ChatViewModel(store, TestCopilot.Shared);
            await left.LoadChatAsync(first);
            await right.LoadChatAsync(second);
            var view = new ChatView { DataContext = left };
            var window = new Window { Width = 1100, Height = 820, Content = view };
            window.Show();
            try
            {
                await SettleAsync(left, view);
                var shell = view.FindControl<StrataChatShell>("ChatShell")!;
                var viewer = shell.TranscriptScrollViewer!;
                viewer.ScrollToHome();
                await SettleAsync(left, view);
                Assert.False(shell.IsFollowingTail);
                view.DataContext = right;
                await SettleAsync(right, view);
                Assert.True(shell.IsFollowingTail);
                Assert.Equal(viewer.Extent.Height - viewer.Viewport.Height, viewer.Offset.Y, 4);
                Assert.Same(right.TranscriptTurns[^1], view.FindControl<TranscriptViewport>("Transcript")!.Realized.Last().Turn);

                window.Content = null;
                await PumpAsync();
                window.Content = view;
                await SettleAsync(right, view);
                right.RequestMessageJump(second.Messages[0].Id);
                await WaitUntilAsync(() => !shell.IsFollowingTail && viewer.Offset.Y < 1);
                await SettleAsync(right, view);
                Assert.True(view.FindControl<TranscriptViewport>("Transcript")!.Find(right.TranscriptTurns[0])?.ShowsContent);

                shell.NotifyTranscriptContentChanged();
                Assert.True(shell.HasNewContent);
                view.DataContext = left;
                await SettleAsync(left, view);
                Assert.False(shell.IsFollowingTail);
                Assert.Equal(0, viewer.Offset.Y, 4);
                Assert.False(shell.HasNewContent);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ClearingDataContext_DetachesViewportAndReleasesHosts()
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
                await SettleAsync(viewModel, view);
                var viewport = view.FindControl<TranscriptViewport>("Transcript")!;
                var realized = viewport.Realized.ToArray();
                view.DataContext = null;
                viewModel.TranscriptTurns.Add(CreateCompletedAssistantTailTurn());
                await PumpAsync();
                Assert.Null(viewport.Surface);
                Assert.Empty(viewport.Children);
                Assert.All(realized, control => Assert.Empty(control.Children));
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
        var itemsHost = view.FindControl<TranscriptViewport>("Transcript");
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
        var itemsHost = view.FindControl<TranscriptViewport>("Transcript");
        var control = itemsHost?.GetVisualDescendants()
            .OfType<TranscriptTurnControl>()
            .FirstOrDefault(turnControl => turnControl.Turn?.StableId == stableId);
        return control?.TranslatePoint(default, scrollViewer)?.Y;
    }

    private static IReadOnlyList<TranscriptTurnControl> GetVisibleTurnControls(
        ChatView view,
        ScrollViewer scrollViewer)
    {
        var itemsHost = view.FindControl<TranscriptViewport>("Transcript");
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
