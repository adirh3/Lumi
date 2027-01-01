using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>What a chat's rows do from the tap on another chat until they are gone.</summary>
[Collection("Headless mobile UI")]
public sealed class LeavingChatTests
{
    [Fact]
    public Task TheRowsOfTheChatBeingLeftGoOnceTheNextOneIsOnScreen() => RunAsync(async (model, view, transcript) =>
    {
        await OpenAsync(model, "first");
        var left = Shown(transcript);
        Assert.NotEmpty(left);

        model.Chat.Reset(Guid.NewGuid(), "second", isLoading: true);
        // Nothing of it is on screen any more, and the tap didn't wait for it to be taken apart.
        Assert.All(left, message => Assert.False(message.IsAttachedToVisualTree()));
        Assert.All(left, message => Assert.True(((ILogical)message).IsAttachedToLogicalTree));

        Fill(model, "second");
        await PumpAsync();
        Assert.False(view.IsAwaitingChatEntrance);
        Assert.NotEmpty(Shown(transcript));
        Assert.All(Shown(transcript), message => Assert.StartsWith("second", TurnOf(message).Id));
        Assert.Same(model.Chat.Turns[^1], transcript.ContainerFromIndex(transcript.ItemCount - 1)!.DataContext);

        await WaitUntilAsync(() => transcript.LeavingRows == 0);
        Assert.Equal(model.Chat.Turns, transcript.Items);
        Assert.All(left, message => Assert.False(((ILogical)message).IsAttachedToLogicalTree));
    });

    [Fact]
    public Task OnlyOneChatsRowsWait() => RunAsync(async (model, _, transcript) =>
    {
        await OpenAsync(model, "first");
        var first = Shown(transcript);
        model.Chat.Reset(Guid.NewGuid(), "second", isLoading: true);
        Fill(model, "second");

        model.Chat.Reset(Guid.NewGuid(), "third", isLoading: true);

        Assert.All(first, message => Assert.False(((ILogical)message).IsAttachedToLogicalTree));
        Assert.Equal(Turns, transcript.LeavingRows);
        Assert.Equal(Turns, transcript.ItemCount);
    });

    [Fact]
    public Task ChangesToTheNextChatMeetItsOwnRowsWhileTheOldOnesWait() => RunAsync(async (model, _, transcript) =>
    {
        await OpenAsync(model, "first");
        model.Chat.Reset(Guid.NewGuid(), "second", isLoading: true);
        Fill(model, "second");

        var turns = model.Chat.Turns;
        turns.Move(0, 3);
        turns.RemoveAt(2);
        turns.Insert(1, new TranscriptTurnViewModel("added"));
        turns.Add(new TranscriptTurnViewModel("last"));
        turns[0] = new TranscriptTurnViewModel("replaced");

        Assert.Equal(Turns, transcript.LeavingRows);
        Assert.Equal(turns, transcript.Items.Skip(transcript.LeavingRows));
        Assert.Equal(turns, transcript.ItemsPanelRoot!.Children.Where(row => row.IsVisible).Select(row => row.DataContext));
    });

    [Fact]
    public Task WhatAMessageShowsFullScreenClosesAtOnceWithItsChat() => RunAsync(async (model, view, transcript) =>
    {
        await OpenAsync(model, "first");
        Assert.NotNull(StrataFullScreenOverlay.Open(Shown(transcript)[^1], "Viewer", new Border(), () => { }));
        Assert.True(StrataFullScreenOverlay.IsPresented(view));

        model.Chat.Reset(Guid.NewGuid(), "second", isLoading: true);

        Assert.False(StrataFullScreenOverlay.IsPresented(view));
    });

    [Fact]
    public Task ARowThatIsLeavingIsNeverThePlaceBeingRead() => RunAsync(async (model, view, transcript) =>
    {
        await OpenAsync(model, "first");
        await OpenAsync(model, "second");
        Assert.Equal(Turns, transcript.LeavingRows);

        var shell = view.FindControl<StrataChatShell>("ChatShell")!;
        shell.PreserveViewport();
        shell.ScrollToVerticalOffset(shell.VerticalOffset - 300);
        await PumpAsync();

        var place = (MobileResumePosition?)typeof(MobileShellViewModel)
            .GetField("_resumePosition", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model);
        Assert.StartsWith("second", Assert.IsType<MobileResumePosition>(place).MessageId);
    });

    [Fact]
    public async Task AChatDoesNotKeepAPageThatIsGone()
    {
        using var session = HeadlessMobileSession.Start();
        ObservableCollection<TranscriptTurnViewModel> turns = [new("first")];
        WeakReference? list = null;
        await session.Dispatch(() => { list = Abandon(turns); }, CancellationToken.None);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(list!.IsAlive);
        GC.KeepAlive(turns);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference Abandon(ObservableCollection<TranscriptTurnViewModel> turns) => new(new TranscriptList { Turns = turns });
    }

    private const int Turns = 24;

    private static TranscriptTurnViewModel TurnOf(Control message) =>
        (TranscriptTurnViewModel)message.FindAncestorOfType<TranscriptTurnView>()!.DataContext!;

    private static List<StrataChatMessage> Shown(TranscriptList transcript) =>
        [.. transcript.GetVisualDescendants().OfType<StrataChatMessage>().Where(message => message.IsEffectivelyVisible)];

    private static async Task OpenAsync(MobileShellViewModel model, string name)
    {
        model.Chat.Reset(Guid.NewGuid(), name, isLoading: true);
        Fill(model, name);
        await PumpAsync();
    }

    private static void Fill(MobileShellViewModel model, string name)
    {
        model.Chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = model.Chat.ChatId, Title = name, Revision = 1, IsLatestWindow = true,
            WindowEndMessageIndex = Turns * 2, TotalRawMessageCount = Turns * 2,
            Status = new RemoteChatStatus { ChatId = model.Chat.ChatId },
            Turns = [.. Enumerable.Range(0, Turns).Select(index => new RemoteTranscriptTurn
            {
                Id = $"{name}-{index}",
                Items =
                [
                    new() { Id = $"{name}-question-{index}", Kind = RemoteProtocol.ItemKinds.User, Text = $"Explain step {index}." },
                    new() { Id = $"{name}-answer-{index}", Kind = RemoteProtocol.ItemKinds.Assistant,
                        Text = $"### Step {index}\n\nA **longer answer** that wraps on a phone.\n\n- First detail\n- Second detail" }
                ]
            })]
        });
        model.Chat.IsLoading = false;
    }

    private static async Task RunAsync(Func<MobileShellViewModel, ChatDetailView, TranscriptList, Task> test)
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(store: session.NewStore(), post: action => action()) { IsPaired = true };
            var view = new ChatDetailView { DataContext = model };
            var window = new Window { Width = 412, Height = 892, Content = view };
            window.Show();
            try
            {
                await PumpAsync();
                await test(model, view, view.FindControl<TranscriptList>("Transcript")!);
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { window.Close(); }
        }, CancellationToken.None);
        failure?.Throw();
    }

    private static async Task WaitUntilAsync(Func<bool> reached)
    {
        for (var i = 0; i < 100 && !reached(); i++)
            await Task.Delay(50);
        Assert.True(reached());
    }

    private static async Task PumpAsync()
    {
        await Task.Delay(100);
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }
}
