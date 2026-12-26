// The design preview, which only Debug builds carry, answers for the PC.
#if DEBUG
using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>What a finger opens in the chat: where it opens, and that nothing in it catches a scroll.</summary>
[Collection("Headless mobile UI")]
public sealed class WorkCardTouchTests
{
    /// <summary>
    /// At the end of a chat Lumi's words are followed, and following a thought taller than the screen would show its end.
    /// It opens from its first line instead, even when its text comes late, and once closed the chat follows Lumi again.
    /// </summary>
    [Fact]
    public Task ATallCardOpensFromItsHeaderAndTheChatFollowsAgainOnceItCloses() => RunAsync(async (window, shell) =>
    {
        var text = new TaskCompletionSource<RemoteActivityDetails?>();
        shell.DesignPreviewWork = (_, _) => text.Task;
        Show(shell, new RemoteWorkCard { Id = "thought", Kind = RemoteProtocol.WorkCardKinds.Reasoning, Meta = "The gap" });
        await SettleAsync(window);
        var chat = Single<StrataChatShell>(window, "ChatShell");
        var card = window.GetVisualDescendants().OfType<StrataThink>().Single(control => control.IsEffectivelyVisible);
        var header = Single<Border>(card, "PART_Header");
        Assert.True(chat.IsFollowingTail);
        Assert.True(Top(header) > 400, $"The card starts at {Top(header):0}, not at the end of the chat.");

        Tap(window, header);
        await SettleAsync(window);
        text.SetResult(new() { Text = string.Join("\n\n", Enumerable.Range(1, 40).Select(line => $"Line {line} of a thought that goes on for longer than the screen is tall.")) });
        await SettleAsync(window);
        Assert.True(card.Bounds.Height > window.Height);
        Assert.InRange(Top(header), chat.ReadingLineInset - 1, chat.ReadingLineInset + 60);
        Assert.False(chat.IsFollowingTail);

        Tap(window, header);
        await SettleAsync(window);
        Assert.False(card.IsExpanded);
        Assert.True(chat.IsFollowingTail);

        double Top(Visual visual) => visual.TranslatePoint(default, window)!.Value.Y;
    });

    /// <summary>The chat holds still for as long as the card is open, whatever else is opened and closed in it.</summary>
    [Fact]
    public Task ClosingAStepLeavesTheChatStillUntilItsCardClosesToo() => RunAsync(async (window, shell) =>
    {
        shell.DesignPreviewWork = (_, _) => Task.FromResult<RemoteActivityDetails?>(new() { Steps = Steps });
        Show(shell, new RemoteWorkCard { Id = "work", Label = "Finished 2 actions", Icon = "mixed" });
        await SettleAsync(window);
        var chat = Single<StrataChatShell>(window, "ChatShell");
        var card = window.GetVisualDescendants().OfType<StrataThink>().Single(control => control.IsEffectivelyVisible);
        await TapAsync(card);
        var step = card.GetVisualDescendants().OfType<StrataTerminalPreview>().Single();
        await TapAsync(step);
        Assert.True(step.IsExpanded);
        await TapAsync(step);
        Assert.False(step.IsExpanded);
        Assert.False(chat.IsFollowingTail);
        await TapAsync(card);
        Assert.False(card.IsExpanded);
        Assert.True(chat.IsFollowingTail);

        async Task TapAsync(Control row)
        {
            // An open card has its steps' headers in it too.
            Tap(window, row.GetVisualDescendants().OfType<Border>().First(border => border.Name == "PART_Header"));
            await SettleAsync(window);
        }
    });

    /// <summary>A row that is rebuilt while the reader has it open closes without them, which mustn't take them to the chat's end.</summary>
    [Fact]
    public Task ACardThatClosesByItselfLeavesTheReaderWhereTheyAre() => RunAsync(async (window, shell) =>
    {
        shell.DesignPreviewWork = (_, _) => Task.FromResult<RemoteActivityDetails?>(new() { Steps = Steps });
        Show(shell, new RemoteWorkCard { Id = "work", Label = "Finished 2 actions", Icon = "mixed" });
        await SettleAsync(window);
        var chat = Single<StrataChatShell>(window, "ChatShell");
        Tap(window, Single<Border>(window, "PART_Header"));
        await SettleAsync(window);
        var card = shell.Chat.Turns[^1].Items.OfType<WorkCardViewModel>().Single();
        Assert.True(card.IsExpanded);

        card.IsExpanded = false;
        await SettleAsync(window);
        Assert.False(chat.IsFollowingTail);
    });

    [Fact]
    public Task AStepThatHoldsNothingLeavesTheChatFollowingLumi() => RunAsync(async (window, shell) =>
    {
        Show(shell, new RemoteWorkCard
        {
            Id = "work", Kind = RemoteProtocol.WorkCardKinds.StepAtWork, IsActive = true,
            Steps = [new() { Id = "step", Name = "Applying changes", Icon = "edit", Status = "InProgress" }]
        });
        await SettleAsync(window);
        var chat = Single<StrataChatShell>(window, "ChatShell");
        var step = window.GetVisualDescendants().OfType<StrataAiToolCall>().Single(control => control.IsEffectivelyVisible);
        var header = Single<Border>(step, "PART_Header");
        Tap(window, header);
        await SettleAsync(window);
        Assert.True(chat.IsFollowingTail);

        // The open row can still get a long result from the PC after the tap.
        var row = Assert.IsType<ToolStepViewModel>(step.DataContext);
        row.ResultText = string.Join("\n\n", Enumerable.Range(1, 50).Select(line => $"Line {line} of the result."));
        await SettleAsync(window);
        Assert.True(step.Bounds.Height > window.Height);
        Assert.False(chat.IsFollowingTail);
        Assert.InRange(header.TranslatePoint(default, window)!.Value.Y, chat.ReadingLineInset - 1, chat.ReadingLineInset + 60);
    });

    [Fact]
    public Task WhatAStepHoldsScrollsWithThePageHoweverLongItIs() => RunAsync(async (window, shell) =>
    {
        var output = string.Join('\n', Enumerable.Range(1, 150).Select(line => $"line {line}"));
        shell.DesignPreviewWork = (_, _) => Task.FromResult<RemoteActivityDetails?>(new()
        {
            Steps =
            [
                new() { Id = "long", Name = "Build", Icon = "terminal", Command = string.Join('\n', Enumerable.Range(1, 60).Select(line => $"echo {line}")), Output = output },
                new() { Id = "page", Name = "Reading website", Icon = "page", Parameters = "**Url:** https://example.com", Result = output.Replace("\n", "\n\n") }
            ]
        });
        Show(shell, new RemoteWorkCard { Id = "work", Label = "Finished 2 actions", Icon = "mixed" },
            new RemoteWorkCard { Id = "step", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Build", Icon = "terminal" });
        await SettleAsync(window);
        foreach (var card in shell.Chat.Turns[^1].Items.OfType<WorkCardViewModel>())
            card.IsExpanded = true;
        await SettleAsync(window);
        foreach (var step in shell.Chat.Turns[^1].Items.OfType<WorkGroupViewModel>().Single().ToolCalls)
            step.IsExpanded = true;
        await SettleAsync(window);

        var cards = window.GetVisualDescendants().OfType<StrataThink>().Where(control => control.IsEffectivelyVisible).ToList();
        Assert.Equal(2, cards.Count);
        Assert.All(cards.SelectMany(card => card.GetVisualDescendants().OfType<ScrollViewer>()).Where(scroller => scroller.IsEffectivelyVisible),
            scroller => Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 1, $"A finger would scroll {scroller.Name ?? "a list"} instead of the page."));
        // Nothing is cut off at the end either.
        foreach (var body in cards[0].GetVisualDescendants().OfType<Border>().Where(border => border.Name is "PART_TerminalBody" or "PART_Detail"))
            Assert.True(body.Child!.DesiredSize.Height <= body.Bounds.Height + 1 && body.Bounds.Height > 1500, $"{body.Name} is {body.Bounds.Height:0} tall.");
    });

    private static readonly List<RemoteWorkStep> Steps =
    [
        new() { Id = "read", Name = "Reading file", Icon = "file", Parameters = "**Path:** a.cs" },
        new() { Id = "build", Name = "Build", Icon = "terminal", Command = "dotnet build", Output = "Build succeeded." }
    ];

    private static void Show(MobileShellViewModel shell, params List<RemoteWorkCard> cards)
    {
        shell.IsPaired = true;
        shell.Chat.Reset(Guid.NewGuid(), "Work");
        shell.Chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = shell.Chat.ChatId, Revision = 1, IsLatestWindow = true, Status = new() { ChatId = shell.Chat.ChatId },
            Turns =
            [
                .. Enumerable.Range(0, 6).Select(turn => new RemoteTranscriptTurn
                {
                    Id = $"turn-{turn}", HasWorkCards = true,
                    Items =
                    [
                        new() { Id = $"user-{turn}", Kind = RemoteProtocol.ItemKinds.User, Text = "Go on" },
                        new() { Id = $"answer-{turn}", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "An answer long enough that the chat fills more than the screen." }
                    ]
                }),
                new RemoteTranscriptTurn { Id = "last", HasWorkCards = true, Items = [new() { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "Fix it" }, new() { Id = "row", Kind = RemoteProtocol.ItemKinds.Activity, Cards = cards }] }
            ]
        });
    }

    private static T Single<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name && control.IsEffectivelyVisible);

    private static void Tap(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        var finger = window.TouchBegin(point);
        window.TouchEnd(finger, point);
    }

    private static async Task SettleAsync(Window window)
    {
        for (var pass = 0; pass < 40; pass++)
        {
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
    }

    private static async Task RunAsync(Func<Window, MobileShellViewModel, Task> body)
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            await using var shell = new MobileShellViewModel(store: session.NewStore(), post: action => action());
            var window = new Window { Width = 412, Height = 892, Content = new ChatDetailView { DataContext = shell } };
            try
            {
                window.Show();
                await body(window, shell);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
        failure?.Throw();
    }
}
#endif