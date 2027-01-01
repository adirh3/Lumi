using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>The cards of Lumi's work on a phone: when they read what they hold, and how they keep their place.</summary>
public sealed class WorkCardTests
{
    [Fact]
    public async Task ACardReadsWhatItHoldsWhenItOpensAndKeepsIt()
    {
        var pc = new Pc();
        var chat = pc.Chat(Turn(new RemoteWorkCard { Id = "work", Label = "Finished 2 actions", Meta = "2/2 done", Icon = "mixed" }));
        var card = Assert.IsType<WorkGroupViewModel>(Assert.Single(Assert.Single(chat.Turns).Items));
        Assert.Equal(("Finished 2 actions", "2/2 done", "mixed"), (card.Label, card.Meta, card.IconKey));
        Assert.Empty(card.ToolCalls);
        Assert.Equal(0, pc.Requests);

        card.IsExpanded = true;
        await pc.AnswerAsync("work", null, Steps(
            new() { Id = "read", Name = "Reading file", Detail = "App.cs", Icon = "read", IsCompact = true, Parameters = "**Path:** App.cs" },
            new() { Id = "run", Name = "Run the tests", Icon = "terminal", Status = "Failed", DurationMs = 1200, Command = "dotnet test", HasMore = true },
            new() { Id = "plan", Name = "Update the plan", Plan = [new() { Title = "Read", State = "done" }, new() { Title = "Fix", State = "current" }, new() { Title = "Ship" }] }));

        var read = Assert.IsType<ToolStepViewModel>(card.ToolCalls[0]);
        Assert.Equal(("Reading file", "App.cs", true, StrataAiToolCallStatus.Completed), (read.ToolName, read.LiveDetail, read.IsCompact, read.Status));
        var run = Assert.IsType<TerminalStepViewModel>(card.ToolCalls[1]);
        Assert.Equal(("dotnet test", StrataAiToolCallStatus.Failed, 1200d), (run.Command, run.Status, run.DurationMs));
        var plan = Assert.IsType<PlanStepsViewModel>(card.ToolCalls[2]);
        Assert.Equal(new[] { (true, false), (false, true), (false, false) }, plan.Steps.Select(step => (step.IsDone, step.IsCurrent)));

        card.IsExpanded = false;
        card.IsExpanded = true;
        Assert.Equal(1, pc.Requests);
    }

    [Fact]
    public async Task ACardThatChangesWhileItIsReadIsReadAgain()
    {
        var pc = new Pc();
        var chat = pc.Chat(Turn(Live(version: 1)));
        var card = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[0]);
        card.IsExpanded = true;
        var first = await pc.NextAsync("work", null);

        chat.ApplyTranscript(pc.Transcript(2, Turn(Live(version: 2))));
        Assert.Equal(1, pc.Requests);
        first.SetResult(Steps(new RemoteWorkStep { Id = "a", Name = "Searching code", Status = "InProgress" }));
        await pc.AnswerAsync("work", null, Steps(
            new() { Id = "a", Name = "Searching code" },
            new() { Id = "b", Name = "Reading file", Status = "InProgress" }));

        Assert.Equal(new[] { "a", "b" }, card.ToolCalls.Select(step => step.Id));
        Assert.Equal(StrataAiToolCallStatus.Completed, Assert.IsType<ToolStepViewModel>(card.ToolCalls[0]).Status);

        // Rows keep their place and whether they are open as the list moves on.
        var row = card.ToolCalls[1];
        row.IsExpanded = true;
        chat.ApplyTranscript(pc.Transcript(3, Turn(Live(version: 3))));
        await pc.AnswerAsync("work", null, Steps(new() { Id = "b", Name = "Reading file" }, new() { Id = "c", Name = "Editing file" }));
        Assert.Same(row, card.ToolCalls[0]);
        Assert.True(row.IsExpanded);
        Assert.Same(card, chat.Turns[0].Items[0]);

        static RemoteWorkCard Live(long version) => new()
        {
            Id = "work", Label = $"Working on {version} actions", IsActive = true, DetailVersion = version
        };
    }

    [Fact]
    public async Task AReadThatFailsSaysSoAndOpeningAgainTriesAgain()
    {
        var pc = new Pc();
        var chat = pc.Chat(Turn(
            new RemoteWorkCard { Id = "thought", Kind = RemoteProtocol.WorkCardKinds.Reasoning, Meta = "Checking the layout" },
            new RemoteWorkCard { Id = "work", Label = "Finished 2 actions" }));
        var thought = Assert.IsType<ReasoningCardViewModel>(chat.Turns[0].Items[0]);
        Assert.Equal("Checking the layout", thought.Summary);
        thought.IsExpanded = true;
        // The desktop hides a thought's first line while the whole of it shows.
        Assert.Null(thought.Summary);
        await pc.AnswerAsync("thought", null, null);
        Assert.Equal("Activity details could not be loaded.", thought.Content);

        thought.IsExpanded = false;
        thought.IsExpanded = true;
        await pc.AnswerAsync("thought", null, new RemoteActivityDetails { Text = "Checking the layout\n\nIt overflows." });
        Assert.Equal("Checking the layout\n\nIt overflows.", thought.Content);

        var work = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[1]);
        work.IsExpanded = true;
        (await pc.NextAsync("work", null)).SetException(new HttpRequestException("offline"));
        await UntilAsync(() => work.ToolCalls.Count == 1);
        Assert.Equal(StrataAiToolCallStatus.Failed, Assert.IsType<ToolStepViewModel>(work.ToolCalls[0]).Status);
        // The next change to an open card tries again by itself.
        chat.ApplyTranscript(pc.Transcript(2, Turn(new RemoteWorkCard { Id = "work", Label = "Finished 2 actions" })));
        await pc.AnswerAsync("work", null, Steps(new RemoteWorkStep { Id = "a", Name = "Reading file" }));
        Assert.Equal("a", Assert.Single(work.ToolCalls).Id);
    }

    [Fact]
    public async Task AStepIsReadWholeWhenItOpensAndKept()
    {
        var pc = new Pc();
        var card = new RemoteWorkCard { Id = "work", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Build", Meta = "21s", Icon = "terminal" };
        var chat = pc.Chat(Turn(card, new RemoteWorkCard { Id = "group", Label = "Finished 2 actions" }));
        var step = Assert.IsType<StepCardViewModel>(chat.Turns[0].Items[0]);
        Assert.Equal(("Build", "21s", "terminal"), (step.Label, step.Meta, step.IconKey));
        Assert.Equal(0, pc.Requests);

        step.IsExpanded = true;
        await pc.AnswerAsync("work", null, Steps(new RemoteWorkStep { Id = "s", Command = "dotnet build", Output = "Build succeeded." }));
        Assert.Equal(("dotnet build", "Build succeeded."), (step.TerminalCommand, step.TerminalOutput));
        chat.ApplyTranscript(pc.Transcript(2, Turn(card, new RemoteWorkCard { Id = "group", Label = "Finished 2 actions" })));
        Assert.Equal("Build succeeded.", step.TerminalOutput);
        Assert.Equal(1, pc.Requests);

        // A long step in a card's list is read on its own. The others came whole.
        var group = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[1]);
        group.IsExpanded = true;
        await pc.AnswerAsync("group", null, Steps(
            new() { Id = "s", Command = "dotnet build", HasMore = true }, new() { Id = "t", Name = "Reading file", Parameters = "**Path:** a.cs" }));
        var row = Assert.IsType<TerminalStepViewModel>(group.ToolCalls[0]);
        group.ToolCalls[1].IsExpanded = true;
        Assert.Equal(2, pc.Requests);
        row.IsExpanded = true;
        await pc.AnswerAsync("group", "s", Steps(new RemoteWorkStep { Id = "s", Command = "dotnet build", Output = "All of it" }));
        Assert.Equal("All of it", row.Output);
    }

    [Fact]
    public async Task ALoneStepAtWorkStandsAsItsRowThenStaysOpenAsAChip()
    {
        var pc = new Pc();
        var started = DateTimeOffset.UtcNow;
        var chat = pc.Chat(Turn(new RemoteWorkCard
        {
            Id = "work", Kind = RemoteProtocol.WorkCardKinds.StepAtWork, Label = "Run the tests", IsActive = true, DetailVersion = 1,
            Steps = [new() { Id = "s", Name = "Run the tests", Icon = "terminal", Status = "InProgress", StartedAt = started, Command = "dotnet test", HasMore = true }]
        }));
        var live = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[0]);
        Assert.True(live.IsSingleTool);
        var row = Assert.IsType<TerminalStepViewModel>(live.SingleTool);
        Assert.Equal((StrataAiToolCallStatus.InProgress, started), (row.Status, row.RunningSince!.Value));
        row.IsExpanded = true;
        await pc.AnswerAsync("work", "s", Steps(new RemoteWorkStep { Id = "s", Name = "Run the tests", Status = "InProgress", Command = "dotnet test", Output = "Starting" }));
        Assert.Equal("Starting", row.Output);

        chat.ApplyTranscript(pc.Transcript(2, Turn(new RemoteWorkCard
        {
            Id = "work", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Run the tests", Meta = "4s", Icon = "terminal"
        })));
        var done = Assert.IsType<StepCardViewModel>(chat.Turns[0].Items[0]);
        Assert.True(done.IsExpanded);
        // What the user was reading stays there until the whole of it comes.
        Assert.Equal(("dotnet test", "Starting"), (done.TerminalCommand, done.TerminalOutput));
        await pc.AnswerAsync("work", null, Steps(new RemoteWorkStep { Id = "s", Command = "dotnet test", Output = "Passed" }));
        Assert.Equal("Passed", done.TerminalOutput);
    }

    [Fact]
    public async Task ALoneStepTheUserOpenedStaysOpenInTheCardAnotherStepMakesOfIt()
    {
        var pc = new Pc();
        var first = new RemoteWorkStep { Id = "a", Name = "Reading file", Parameters = "**Path:** a.cs" };
        var chat = pc.Chat(Turn(new RemoteWorkCard { Id = "work", Kind = RemoteProtocol.WorkCardKinds.StepAtWork, IsActive = true, DetailVersion = 1, Steps = [first] }));
        var card = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[0]);
        var row = card.SingleTool!;
        row.IsExpanded = true;

        chat.ApplyTranscript(pc.Transcript(2, Turn(new RemoteWorkCard { Id = "work", Label = "Working…", IsActive = true, DetailVersion = 2 })));
        Assert.True(card.IsExpanded);
        // It is there at once, also if the card's steps don't come, and is still the same row when they do.
        Assert.Same(row, Assert.Single(card.ToolCalls));
        await pc.AnswerAsync("work", null, null);
        Assert.Same(row, Assert.Single(card.ToolCalls));
        chat.ApplyTranscript(pc.Transcript(3, Turn(new RemoteWorkCard { Id = "work", Label = "Working…", IsActive = true, DetailVersion = 3 })));
        await pc.AnswerAsync("work", null, Steps(first, new() { Id = "b", Name = "Searching code", Status = "InProgress" }));
        Assert.Equal(new[] { "a", "b" }, card.ToolCalls.Select(step => step.Id));
        Assert.Same(row, card.ToolCalls[0]);
        Assert.True(row.IsExpanded);
    }

    /// <summary>The phone's copy shows no work as running, so what it kept of a step at work isn't all there is to it.</summary>
    [Fact]
    public void AStepKeptOnThePhoneGoesOnWithWhatThePcHasOfIt()
    {
        var pc = new Pc();
        var chat = pc.Chat(Turn(Work(new() { Id = "s", Command = "dotnet test" })));
        var row = Assert.IsType<TerminalStepViewModel>(Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[0]).SingleTool);

        chat.ApplyTranscript(pc.Transcript(2, Turn(Work(new() { Id = "s", Command = "dotnet test", Status = "InProgress", Output = "Starting" }))));
        Assert.Equal((StrataAiToolCallStatus.InProgress, "Starting"), (row.Status, row.Output));
        chat.ApplyTranscript(pc.Transcript(3, Turn(Work(new() { Id = "s", Command = "dotnet test", IsInBackground = true, Output = "Listening" }))));
        Assert.Equal((true, "Listening"), (row.IsRunningInBackground, row.Output));

        static RemoteWorkCard Work(RemoteWorkStep step) => new() { Id = "work", Kind = RemoteProtocol.WorkCardKinds.StepAtWork, Steps = [step] };
    }

    [Fact]
    public async Task AnOpenPlanAdvancesAndALateAnswerNeverSetsAStepBack()
    {
        var pc = new Pc();
        var chat = pc.Chat(Turn(Live(1)));
        var card = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[0]);
        card.IsExpanded = true;
        await pc.AnswerAsync("work", null, Held("current", "InProgress"));
        var plan = Assert.IsType<PlanStepsViewModel>(card.ToolCalls[0]);
        var command = Assert.IsType<TerminalStepViewModel>(card.ToolCalls[1]);
        Assert.True(plan.Steps[0].IsCurrent);

        // The command is read while it runs, and ends before that answer comes.
        command.IsExpanded = true;
        var late = await pc.NextAsync("work", "run");
        chat.ApplyTranscript(pc.Transcript(2, Turn(Live(2))));
        await pc.AnswerAsync("work", null, Held("done", null));
        Assert.True(plan.Steps[0].IsDone);
        Assert.Equal(StrataAiToolCallStatus.Completed, command.Status);
        late.SetResult(Steps(new RemoteWorkStep { Id = "run", Command = "dotnet test", Status = "InProgress", Output = "Starting" }));
        await pc.AnswerAsync("work", "run", Steps(new RemoteWorkStep { Id = "run", Command = "dotnet test", Output = "Starting\nPassed" }));
        Assert.Equal((StrataAiToolCallStatus.Completed, "Starting\nPassed"), (command.Status, command.Output));

        static RemoteWorkCard Live(long version) => new() { Id = "work", Label = "Working…", IsActive = true, DetailVersion = version };
        static RemoteActivityDetails Held(string planned, string? status) => Steps(
            new() { Id = "plan", Plan = [new() { Title = "Run the tests", State = planned }] },
            new() { Id = "run", Command = "dotnet test", Status = status, HasMore = true });
    }

    /// <summary>
    /// A phone hears nothing of a thought's words until it is opened. Then the PC streams them, and is asked for the
    /// whole only when it opens, when some went missing and once it is done.
    /// </summary>
    [Fact]
    public async Task AnOpenThoughtGoesOnWithTheWordsThePcStreams()
    {
        var pc = new Pc();
        var chat = pc.Chat(Turn(Writing));
        var told = Told(chat);
        var thought = Assert.IsType<ReasoningCardViewModel>(chat.Turns[0].Items[0]);
        chat.ShowStreamedWork(Words(chat, "thought", -1, "It races"));
        Assert.Equal((0, 0), (told.Count, pc.Requests));

        thought.IsExpanded = true;
        Assert.Equal("thought", Assert.Single(told));
        var read = await pc.NextAsync("thought", null);
        chat.ShowStreamedWork(Words(chat, "thought", -1, "It races its own"));
        chat.ShowStreamedWork(Words(chat, "thought", 16, " server"));
        Assert.Equal("It races its own server", thought.Content);
        // What was read is older than the words streamed since.
        read.SetResult(new RemoteActivityDetails { Text = "It races" });
        await Task.Delay(30);
        Assert.Equal("It races its own server", thought.Content);

        chat.ShowStreamedWork(Words(chat, "thought", 40, "later"));
        await pc.AnswerAsync("thought", null, new RemoteActivityDetails { Text = "It races its own server. The lock goes " });
        chat.ShowStreamedWork(Words(chat, "thought", 39, "first."));
        Assert.Equal("It races its own server. The lock goes first.", thought.Content);
        // Another step refreshes the turn, which is no reason to read a thought that is streamed.
        chat.ApplyTranscript(pc.Transcript(2, Turn(Writing, new RemoteWorkCard { Id = "work", Label = "Working…", IsActive = true, DetailVersion = 5 })));
        Assert.Equal(2, pc.Requests);

        // Opened again, it is sent what it says by now.
        thought.IsExpanded = false;
        thought.IsExpanded = true;
        Assert.Equal(new[] { "thought", "", "thought" }, told);
        chat.ShowStreamedWork(Words(chat, "thought", -1, "It races its own server. The lock goes first. Then the test.\n\n"));
        Assert.EndsWith("Then the test.\n\n", thought.Content);
        Assert.Equal(2, pc.Requests);

        // The PC knows by itself that it ended. Its final text is all of it, also without the blank lines a model ends with.
        chat.ApplyTranscript(pc.Transcript(3, Turn(new RemoteWorkCard { Id = "thought", Kind = RemoteProtocol.WorkCardKinds.Reasoning, DetailVersion = 9 })));
        await pc.AnswerAsync("thought", null, new RemoteActivityDetails { Text = "It races its own server. The lock goes first. Then the test." });
        Assert.EndsWith("Then the test.", thought.Content);
        Assert.Empty(chat.OpenWork);
        Assert.Equal(3, told.Count);
    }

    [Fact]
    public async Task AnOpenConsoleGoesOnWithWhatItsCommandPrintsUntilItsCardCloses()
    {
        var pc = new Pc();
        var chat = pc.Chat(Turn(Live(1)));
        var told = Told(chat);
        var card = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[0]);
        card.IsExpanded = true;
        await pc.AnswerAsync("work", null, Held());
        Assert.Empty(told);
        var command = Assert.IsType<TerminalStepViewModel>(card.ToolCalls[0]);
        command.IsExpanded = true;
        // Nothing was printed when it was listed, so there is nothing to read.
        Assert.Equal((1, "terminal:run"), (pc.Requests, Assert.Single(told)));
        chat.ShowStreamedWork(Words(chat, "terminal:run", -1, "Starting"));
        chat.ShowStreamedWork(Words(chat, "terminal:run", 8, "\nPassed 1"));
        Assert.Equal("Starting\nPassed 1", command.Output);
        // Past what a console shows, its end is sent anew.
        chat.ShowStreamedWork(Words(chat, "terminal:run", -1, "Passed 1\nPassed 2"));
        Assert.Equal("Passed 1\nPassed 2", command.Output);
        // Its card lists it anew without what it printed.
        chat.ApplyTranscript(pc.Transcript(2, Turn(Live(2))));
        await pc.AnswerAsync("work", null, Held());
        Assert.Equal("Passed 1\nPassed 2", command.Output);

        card.IsExpanded = false;
        Assert.False(command.IsExpanded);
        Assert.Equal(new[] { "terminal:run", "" }, told);
        chat.ShowStreamedWork(Words(chat, "terminal:run", 17, "\nPassed 3"));
        Assert.Equal("Passed 1\nPassed 2", command.Output);

        static RemoteWorkCard Live(long version) => new() { Id = "work", Label = "Working…", IsActive = true, DetailVersion = version };
        static RemoteActivityDetails Held() => Steps(
            new() { Id = "terminal:run", Name = "Run the tests", Command = "dotnet test", Status = "InProgress" },
            new() { Id = "read", Name = "Reading file" });
    }

    /// <summary>
    /// Of a long output a read and the stream each hold the end, from another place on. So while the command runs, a read
    /// never takes the place of what the next words go on from.
    /// </summary>
    [Fact]
    public async Task WhatIsReadOfARunningCommandLeavesItsStreamAsItIs()
    {
        var pc = new Pc();
        var chat = pc.Chat(Turn(Live(1)));
        var card = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[0]);
        card.IsExpanded = true;
        await pc.AnswerAsync("work", null, Held("InProgress"));
        var command = Assert.IsType<TerminalStepViewModel>(card.ToolCalls[0]);
        command.IsExpanded = true;
        var late = await pc.NextAsync("work", "terminal:run");
        chat.ShowStreamedWork(Words(chat, "terminal:run", -1, "3\n4\n5"));
        late.SetResult(Steps(new RemoteWorkStep { Id = "terminal:run", Command = "count", Status = "InProgress", Output = "2\n3\n4" }));
        await Task.Delay(30);
        chat.ShowStreamedWork(Words(chat, "terminal:run", 5, "\n6"));
        Assert.Equal("3\n4\n5\n6", command.Output);

        // Its card lists it anew with more to read, which the stream brings already. How it ended is read.
        chat.ApplyTranscript(pc.Transcript(2, Turn(Live(2))));
        await pc.AnswerAsync("work", null, Held("InProgress"));
        Assert.Equal(3, pc.Requests);
        chat.ApplyTranscript(pc.Transcript(3, Turn(Live(3))));
        await pc.AnswerAsync("work", null, Held(null));
        await pc.AnswerAsync("work", "terminal:run", Steps(new RemoteWorkStep { Id = "terminal:run", Command = "count", Output = "5\n6\n7" }));
        Assert.Equal("5\n6\n7", command.Output);

        static RemoteWorkCard Live(long version) => new() { Id = "work", Label = "Working…", IsActive = true, DetailVersion = version };
        static RemoteActivityDetails Held(string? status) => Steps(
            new() { Id = "terminal:run", Command = "count", Status = status, HasMore = true },
            new() { Id = "read", Name = "Reading file" });
    }

    /// <summary>In a desktop's window another computer's chat opens and closes with that computer's own transcript.</summary>
    [Fact]
    public async Task ADesktopsWindowOpensWhatThePcsTranscriptOpensAndAPhoneLeavesItToATap()
    {
        var pc = new Pc();
        var phone = pc.Chat(Turn(Open(true)));
        Assert.False(Assert.IsType<ReasoningCardViewModel>(phone.Turns[0].Items[0]).IsExpanded);
        Assert.Equal(0, pc.Requests);

        pc = new Pc { ShowsLikePc = true };
        var chat = pc.Chat(Turn(Open(true)));
        var thought = Assert.IsType<ReasoningCardViewModel>(chat.Turns[0].Items[0]);
        Assert.True(thought.IsExpanded);
        Assert.Equal(["thought"], chat.OpenWork);
        await pc.AnswerAsync("thought", null, new RemoteActivityDetails { Text = "It races" });
        // It is no card the user opened, so nothing keeps it in view once it folds.
        Assert.False(thought.IsOpen);
        chat.ApplyTranscript(pc.Transcript(2, Turn(Open(false))));
        Assert.False(thought.IsExpanded);
        Assert.Equal(1, pc.Requests);

        // Closed by the user, it stays closed while it goes on. Opened again, it stays open when it ends.
        chat.ApplyTranscript(pc.Transcript(3, Turn(Open(true))));
        thought.IsExpanded = false;
        chat.ApplyTranscript(pc.Transcript(4, Turn(Open(true))));
        Assert.False(thought.IsExpanded);
        thought.IsExpanded = true;
        chat.ApplyTranscript(pc.Transcript(5, Turn(Open(false))));
        Assert.True(thought.IsExpanded);

        // A command left running keeps its card and its console open.
        pc = new Pc { ShowsLikePc = true };
        chat = pc.Chat(Turn(new RemoteWorkCard { Id = "work", Label = "Serve the site", IsActive = true, IsOpen = true }));
        await pc.AnswerAsync("work", null, Steps(
            new() { Id = "terminal:serve", Command = "npm start", IsInBackground = true, IsOpen = true },
            new() { Id = "read", Name = "Reading file" }));
        var card = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[0]);
        Assert.Equal((true, true, false), (card.IsExpanded, card.ToolCalls[0].IsExpanded, card.ToolCalls[1].IsExpanded));
        Assert.Equal(["terminal:serve"], chat.OpenWork);

        static RemoteWorkCard Open(bool isOpen) => new()
        {
            Id = "thought", Kind = RemoteProtocol.WorkCardKinds.Reasoning, IsActive = isOpen, IsOpen = isOpen, DetailVersion = isOpen ? 1 : 2
        };
    }

    [Fact]
    public async Task WorkFoldsWhereThePcSaysAndIsReadWhenItsLineOpens()
    {
        var pc = new Pc();
        var chat = pc.Chat(Conversation(fold: null));
        var turn = Assert.Single(chat.Turns);
        // Each card is a row of its own, as on the desktop.
        Assert.Equal(new[] { "user", "thought", "work", "answer" }, turn.DisplayItems.Select(item => item.Id));
        var work = Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[2]);
        work.IsExpanded = true;
        await pc.AnswerAsync("work", null, Steps(new RemoteWorkStep { Id = "a", Name = "Reading file" }));

        // The line opens around a card the user has open: with that at once, and with the rest once it is read.
        // The answer below stays where it is: a view builds what moves again, however long it is.
        var changed = new List<string>();
        turn.DisplayItems.CollectionChanged += (_, change) =>
            changed.AddRange((change.OldItems ?? change.NewItems)!.Cast<TranscriptItemViewModel>().Select(item => item.Id));
        chat.ApplyTranscript(pc.Transcript(2, Conversation(fold: "Worked for 2m 14s · 1 failed")));
        Assert.Equal(new[] { "user", "fold", "answer", "files-user" }, turn.DisplayItems.Select(item => item.Id));
        Assert.DoesNotContain("answer", changed);
        var fold = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        Assert.Equal(("Worked for 2m 14s · 1 failed", true, true), (fold.Label, fold.HasFailures, fold.IsExpanded));
        Assert.Same(work, Assert.Single(fold.InnerItems));
        await pc.AnswerAsync("fold", null, Folded());
        Assert.Equal(new[] { "thought", "work", "progress", "check" }, fold.InnerItems.Select(item => item.Id));
        Assert.Same(work, fold.InnerItems[1]);
        Assert.True(work.IsExpanded);

        // What it folds is the chat's as much as any row: an update there can be replied to and copied.
        chat.OpenMessageActionsCommand.Execute(fold.InnerItems[2]);
        Assert.True(chat.IsMessageActionsOpen);
        chat.IsMessageActionsOpen = false;

        // Closed and opened again, it is all there. Only more work is read.
        fold.IsExpanded = false;
        fold.IsExpanded = true;
        chat.ApplyTranscript(pc.Transcript(3, Conversation(fold: "Worked for 2m 14s · 1 failed")));
        Assert.Equal(2, pc.Requests);
        var more = Conversation(fold: "Worked for 3m");
        more.Items[1].Cards![0].DetailVersion = 2;
        chat.ApplyTranscript(pc.Transcript(4, more));
        await pc.AnswerAsync("fold", "check", new RemoteActivityDetails { After = "check", Rows = [Row(new RemoteWorkCard { Id = "late" })] });
        Assert.Equal(new[] { "thought", "work", "progress", "check", "late" }, fold.InnerItems.Select(item => item.Id));
        Assert.Same(work, fold.InnerItems[1]);

        var files = Assert.IsType<FileChangesItemViewModel>(turn.DisplayItems[^1]);
        Assert.Equal(("2 files changed", "+18", "\u22125", true), (files.Label, files.TotalStatsAdded, files.TotalStatsRemoved, files.HasTotalRemovals));
        Assert.Equal(new[] { ("App.cs", "\u2026\\Lumi\\Views", "edit"), ("notes.md", "docs", "create") },
            files.FileChanges.Select(file => (file.FileName, file.DirectoryHint!, file.IconKey)));

        // What folds is the PC's to say, so an answer's words don't unfold the work before it.
        Assert.True(chat.ApplyDelta(new RemoteStreamDelta { ChatId = chat.ChatId, ItemId = "answer", Offset = 4, Text = " more" }));
        Assert.Same(fold, turn.DisplayItems[1]);

        static RemoteActivityDetails Folded() => new()
        {
            Rows =
            [
                Row(new() { Id = "thought", Kind = RemoteProtocol.WorkCardKinds.Reasoning, Meta = "Looking" }, new() { Id = "work", Label = "Finished 2 actions" }),
                new() { Id = "progress", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Found it.", IsProgress = true },
                Row(new RemoteWorkCard { Id = "check", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Run the tests" })
            ]
        };

        static RemoteTranscriptTurn Conversation(string? fold) => new()
        {
            Id = "turn", HasWorkCards = true, FinalAnswerId = fold is null ? null : "answer",
            FileChangeCount = fold is null ? 0 : 2,
            FileChanges = fold is null ? null :
            [
                new() { Path = @"C:\src\Lumi\Views\App.cs", FileName = "App.cs", Operation = "Modified", LinesAdded = 10, LinesRemoved = 5 },
                new() { Path = "docs/notes.md", FileName = "notes.md", Operation = "Created", LinesAdded = 8 }
            ],
            Items =
            [
                new() { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "Fix it" },
                fold is null ? Folded().Rows![0] : Row(new RemoteWorkCard { Id = "fold", Kind = RemoteProtocol.WorkCardKinds.Fold, Label = fold, HasFailures = true }),
                new() { Id = "answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Done" }
            ]
        };
    }

    [Fact]
    public async Task ACardTheUserHasOpenStaysInViewUntilTheTurnEnds()
    {
        var pc = new Pc();
        var chat = pc.Chat(Live(0, "thought", "work"));
        var turn = Assert.Single(chat.Turns);
        var work = Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[2]);
        work.IsExpanded = true;
        await pc.AnswerAsync("work", null, Steps(new RemoteWorkStep { Id = "a" }));

        // The PC folded it with the step after it, and goes on.
        chat.ApplyTranscript(pc.Transcript(2, Live(3, "third")));
        chat.ApplyTranscript(pc.Transcript(3, Live(4, "fourth")));
        Assert.Equal(new[] { "user", "fold", "work", "fourth" }, turn.DisplayItems.Select(item => item.Id));
        Assert.Same(work, turn.DisplayItems[2]);
        Assert.False(Fold().IsExpanded);

        // The PC is asked once how it ended, and again when it didn't say, also when it answers with nothing new.
        Assert.Equal(2, pc.Requests);
        await pc.AnswerAsync("work", "work", null);
        Assert.True(chat.ApplyUnchangedTranscript(pc.Unchanged(3), statusVersionAtRequest: null));
        await pc.AnswerAsync("work", "work", new RemoteActivityDetails { Rows = [Row(new RemoteWorkCard { Id = "work", Label = "Finished 2 actions" })] });
        chat.ApplyTranscript(pc.Transcript(5, Live(4, "fourth")));
        Assert.Equal(("Finished 2 actions", 3), (work.Label, pc.Requests));

        // A step that ends right after the line is a new card in its place, not one that folded.
        var step = Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[3]);
        step.IsExpanded = true;
        await pc.AnswerAsync("fourth", null, Steps(new RemoteWorkStep { Id = "a" }));
        var done = Live(4, "fourth");
        done.Items[^1].Cards![0].Kind = RemoteProtocol.WorkCardKinds.Step;
        work.IsExpanded = false;
        chat.ApplyTranscript(pc.Transcript(6, done));
        await pc.AnswerAsync("fourth", null, Steps(new RemoteWorkStep { Id = "a" }));
        Assert.Equal(new[] { "user", "fold", "fourth" }, turn.DisplayItems.Select(item => item.Id));
        Assert.True(Assert.IsType<StepCardViewModel>(turn.DisplayItems[2]).IsExpanded);

        // Its chip says how it ended, so nothing is asked of that. Closed, it folds away with the rest.
        var requests = pc.Requests;
        chat.ApplyTranscript(pc.Transcript(7, Live(5, "fifth")));
        Assert.Equal(new[] { "user", "fold", "fourth", "fifth" }, turn.DisplayItems.Select(item => item.Id));
        Assert.Equal(requests, pc.Requests);
        Assert.IsType<StepCardViewModel>(turn.DisplayItems[2]).IsExpanded = false;
        chat.ApplyTranscript(pc.Transcript(8, Live(5, "fifth")));
        Assert.Equal(new[] { "user", "fold", "fifth" }, turn.DisplayItems.Select(item => item.Id));

        // The end of the turn folds an open card too, and the line opens around it.
        Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[2]).IsExpanded = true;
        await pc.AnswerAsync("fifth", null, Steps(new RemoteWorkStep { Id = "b" }));
        var ended = Live(6);
        ended.IsSettled = true;
        chat.ApplyTranscript(pc.Transcript(9, ended));
        Assert.Equal(new[] { "user", "fold" }, turn.DisplayItems.Select(item => item.Id));
        Assert.True(Fold().IsExpanded);
        Assert.Equal("fifth", Assert.Single(Fold().InnerItems).Id);

        // So does an open line whose work another one takes in, with the rows it had.
        chat = pc.Chat(Live(2, "third"));
        turn = Assert.Single(chat.Turns);
        Fold().IsExpanded = true;
        await pc.AnswerAsync("fold", null, new RemoteActivityDetails { Rows = [Row(new() { Id = "thought" }, new() { Id = "work" })] });
        var rows = Fold().InnerItems.ToArray();
        ended = Live(3);
        ended.IsSettled = true;
        ended.Items[1].Cards![0].Id = "another";
        chat.ApplyTranscript(pc.Transcript(2, ended));
        Assert.Equal(("another", true), (Fold().Id, Fold().IsExpanded));
        Assert.Equal(rows, Fold().InnerItems);

        WorkSummaryItemViewModel Fold() => Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
    }

    /// <summary>
    /// A line opened while Lumi works takes in the card that stayed in view, so nothing shows twice, and from then on
    /// what folds while it is open.
    /// </summary>
    [Fact]
    public async Task AnOpenLineTakesInACardThatStayedInViewAndReadsOnlyWhatFoldsNext()
    {
        var pc = new Pc();
        var chat = pc.Chat(Live(0, "thought", "work"));
        var turn = Assert.Single(chat.Turns);
        var work = Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[2]);
        work.IsExpanded = true;
        await pc.AnswerAsync("work", null, Steps(new RemoteWorkStep { Id = "a" }));
        chat.ApplyTranscript(pc.Transcript(2, Live(2, "third")));
        await pc.AnswerAsync("work", "work", Folded(after: null, "work"));
        Assert.Equal(new[] { "user", "fold", "work", "third" }, turn.DisplayItems.Select(item => item.Id));

        // Closed again before its rows came, it doesn't take the card along.
        var fold = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        fold.IsExpanded = true;
        var late = await pc.NextAsync("fold", null);
        fold.IsExpanded = false;
        late.SetResult(Folded(after: null, "thought", "work"));
        await Task.Delay(30);
        Assert.Equal(new[] { "user", "fold", "work", "third" }, turn.DisplayItems.Select(item => item.Id));

        fold.IsExpanded = true;
        await pc.AnswerAsync("fold", null, Folded(after: null, "thought", "work"));
        Assert.Equal(new[] { "user", "fold", "third" }, turn.DisplayItems.Select(item => item.Id));
        Assert.Same(work, fold.InnerItems[1]);
        Assert.True(work.IsExpanded);

        // An open card folds into the open line too. Its last words come with what is read.
        var third = Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[2]);
        third.IsExpanded = true;
        await pc.AnswerAsync("third", null, Steps(new RemoteWorkStep { Id = "b" }));
        chat.ApplyTranscript(pc.Transcript(3, Live(4, "fifth")));
        Assert.Equal(new[] { "user", "fold", "fifth" }, turn.DisplayItems.Select(item => item.Id));
        Assert.Same(third, fold.InnerItems[^1]);
        await pc.AnswerAsync("fold", "work", Folded(after: "work", "third", "fourth"));
        Assert.Equal(new[] { "thought", "work", "third", "fourth" }, fold.InnerItems.Select(item => item.Id));
        Assert.Same(third, fold.InnerItems[2]);
        Assert.Equal("Finished third", third.Label);

        // A PC that no longer knows the last row sends all of them.
        chat.ApplyTranscript(pc.Transcript(4, Live(5, "sixth")));
        await pc.AnswerAsync("fold", "fourth", Folded(after: null, "thought", "fifth"));
        Assert.Equal(new[] { "thought", "fifth" }, fold.InnerItems.Select(item => item.Id));

        // A card that folds into the line while its rows are on their way stays open there until its own row comes.
        chat = pc.Chat(Live(2, "third"));
        turn = Assert.Single(chat.Turns);
        fold = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        third = Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[2]);
        third.IsExpanded = true;
        await pc.AnswerAsync("third", null, Steps(new RemoteWorkStep { Id = "b" }));
        fold.IsExpanded = true;
        late = await pc.NextAsync("fold", null);
        chat.ApplyTranscript(pc.Transcript(2, Live(3, "fourth")));
        late.SetResult(Folded(after: null, "thought", "work"));
        await pc.AnswerAsync("fold", "work", Folded(after: "work", "third"));
        Assert.Equal(new[] { "thought", "work", "third" }, fold.InnerItems.Select(item => item.Id));
        Assert.Same(third, fold.InnerItems[2]);
        Assert.Equal((true, "Finished third"), (third.IsExpanded, third.Label));

        static RemoteActivityDetails Folded(string? after, params string[] ids) =>
            new() { After = after, Rows = [Row([.. ids.Select(id => new RemoteWorkCard { Id = id, Label = $"Finished {id}" })])] };
    }

    /// <summary>
    /// What an agent was asked and answered comes when its line opens, and again when it ends. An answer from before it ended
    /// doesn't set it back to work.
    /// </summary>
    [Fact]
    public async Task AnAgentsTaskAndAnswerAreReadWhenItsLineOpens_AndOnceMoreWhenItEnds()
    {
        RemoteWorkCard Agent(string status) => new()
        {
            Id = "agent", Kind = RemoteProtocol.WorkCardKinds.Agent,
            Agents = [new() { Id = "run", Name = "Explorer", Title = "Look for races", Initial = "E", Status = status }]
        };
        RemoteActivityDetails Run(string status, string? answer) =>
            Steps(new RemoteWorkStep
            {
                Id = "run", Status = status, Parameters = "List them.", Result = answer,
                Agent = new() { Id = "run", Name = "Explorer", Title = "Look for races", Initial = "E", Status = status }
            });
        var pc = new Pc();
        var chat = pc.Chat(Turn(Agent("InProgress")));
        AgentRunViewModel Line() => Assert.Single(Assert.IsType<AgentCardViewModel>(Assert.Single(Assert.Single(chat.Turns).Items)).Agents);
        Assert.Equal(0, pc.Requests);

        Line().OpenRunCommand!.Execute(null);
        Assert.True(chat.IsAgentSheetOpen);
        var asked = await pc.NextAsync("agent", "run");
        chat.ApplyTranscript(pc.Transcript(2, Turn(Agent("Completed"))));
        asked.SetResult(Run("InProgress", null));
        await Task.Delay(30);
        Assert.Equal(("List them.", (string?)null), (chat.SelectedAgent!.Prompt, chat.SelectedAgent.Answer));
        Assert.Equal(StrataAiToolCallStatus.Completed, chat.SelectedAgent.Status);
        await pc.AnswerAsync("agent", "run", Run("Completed", "None found."));
        Assert.Equal("None found.", chat.SelectedAgent.Answer);

        // Read once, it opens again as it was.
        chat.IsAgentSheetOpen = false;
        Line().OpenRunCommand!.Execute(null);
        Assert.Equal("None found.", chat.SelectedAgent.Answer);
        Assert.Equal(2, pc.Requests);
    }

    /// <summary>
    /// In a desktop window the plan and an agent's work open where a file does, as on the window's own Workspace: one takes
    /// the other's place without the pane ever being empty, and what closes keeps its words until the pane is gone.
    /// </summary>
    [Fact]
    public async Task InADesktopWindowThePlanAndAnAgentOpenWhereAFileDoes()
    {
        var pc = new Pc { ShowsLikePc = true };
        var chat = pc.Chat(Turn(new RemoteWorkCard
        {
            Id = "agents", Kind = RemoteProtocol.WorkCardKinds.Agents,
            Agents = [new() { Id = "a", Name = "Explorer", Title = "Look for races" }, new() { Id = "b", Name = "Tester", Title = "Run the tests", Status = "Failed" }]
        }));
        var runs = Assert.IsType<AgentGroupViewModel>(Assert.Single(Assert.Single(chat.Turns).Items)).Subagents;
        chat.PlanContent = "# Ship it\n\n- [x] One\n- [ ] Two";
        var emptied = 0;
        chat.PropertyChanged += (_, e) => emptied += e.PropertyName == nameof(chat.HasPreview) && !chat.HasPreview ? 1 : 0;

        chat.OpenPlanCommand.Execute(null);
        var plan = chat.Page!;
        Assert.False(chat.IsPlanSheetOpen || chat.HasOpenSheet || chat.HasSidePanelOpen);
        Assert.Equal(("Ship it", "1 of 2 done"), (plan.Title, plan.Subtitle));
        chat.PlanContent = "# Ship it\n\n- [x] One\n- [x] Two";
        Assert.Equal("2 of 2 done", plan.Subtitle);

        runs[0].OpenRunCommand!.Execute(null);
        await pc.AnswerAsync("agents", "a", Steps(new RemoteWorkStep
        {
            Id = "a", Parameters = string.Join('\n', Enumerable.Range(1, 9).Select(line => $"- Task {line}")), Result = "None found.",
            Agent = new() { Id = "a", Name = "Explorer", Title = "Look for races", Model = "GPT 6 Luna", Facts = "2 steps" }
        }));
        var page = chat.Page!;
        Assert.False(chat.IsPlanOpen || chat.IsAgentSheetOpen || chat.HasOpenSheet);
        Assert.Contains("One", plan.Text);
        Assert.Equal(("Explorer", "Agents", runs[0]), (page.Title, page.Subtitle, page.Run));
        Assert.Equal(("GPT 6 Luna", "2 steps", true, false), (runs[0].ModelName, runs[0].Facts, runs[0].ShowsAnswer, runs[0].HasError));
        // Its long task folds to plain lines until asked for.
        Assert.Equal((true, null), (runs[0].IsPromptLong, runs[0].ExpandedPrompt));
        Assert.StartsWith("Task 1\nTask 2", runs[0].PromptPreview);
        runs[0].TogglePromptCommand.Execute(null);
        Assert.Equal(runs[0].Prompt, runs[0].ExpandedPrompt);

        // The next agent takes its place on the same page, and says why it failed.
        runs[1].OpenRunCommand!.Execute(null);
        await pc.AnswerAsync("agents", "b", Steps(new RemoteWorkStep { Id = "b", Status = "Failed", Parameters = "All of them.", Result = "It ran out of time." }));
        Assert.Same(page, chat.Page);
        Assert.Equal(("Tester", runs[1]), (page.Title, page.Run));
        Assert.Equal((true, "It ran out of time.", false), (runs[1].HasError, runs[1].ErrorText, runs[1].ShowsAnswer));

        chat.OpenFilePreviewCommand.Execute(new RemoteAttachment { FileName = "notes.md", Extension = ".md", MessageId = Guid.NewGuid() });
        Assert.True(chat is { Page: null, IsAgentOpen: false, IsFilePreviewOpen: true });
        chat.OpenPlanCommand.Execute(null);
        Assert.True(chat is { Page.Run: null, FilePreview: null });
        Assert.Equal(0, emptied);

        Assert.True(chat.DismissTopmostSheet());
        Assert.True(chat is { Page: null, IsPlanOpen: false, HasPreview: false });
        chat.OpenPlanCommand.Execute(null);
        chat.CloseFilePreviewCommand.Execute(null);
        Assert.True(chat is { Page: null, IsPlanOpen: false });
        chat.OpenPlanCommand.Execute(null);
        chat.PlanContent = null;
        Assert.Null(chat.Page);
    }

    /// <summary>As on the desktop, another agent's run starts at its top. The same one, drawn anew as its line folds, stays where it was read.</summary>
    [Fact]
    public async Task AnotherAgentsRunStartsAtItsTop()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(() =>
        {
            var page = new ChatPageViewModel(Lumi.ViewModels.WorkspaceCategory.Agents, new RelayCommand(() => { }), new RelayCommand(() => { })).Show(Run("a"));
            var window = new Window { Width = 420, Height = 320, Content = new ChatPageView { DataContext = page } };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single(static viewer => viewer.Name == "ChatPageScroller");
            scroller.Offset = new Vector(0, 200);

            page.Show(Run("a"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(200, scroller.Offset.Y);
            page.Show(Run("b"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, scroller.Offset.Y);
            window.Close();
        }, CancellationToken.None);

        static AgentRunViewModel Run(string id) => new(new RemoteAgentRun { Id = id, Name = id, Title = "Look for races" }, "agents", null)
        {
            Answer = string.Join("\n\n", Enumerable.Range(1, 60).Select(static line => $"Finding {line}"))
        };
    }

    /// <summary>As on the desktop, a chip after the chat's last answer opens its plan, and waits there while Lumi works on the next one.</summary>
    [Fact]
    public void ThePlansChipFollowsTheChatsLastAnswer()
    {
        var pc = new Pc();
        var id = Guid.NewGuid();
        var chat = new MobileChatViewModel(pc);
        chat.Reset(id, "Plan");
        RemoteTranscriptTurn Exchange(int number, bool isAnswered) => new()
        {
            Id = $"turn-{number}", FinalAnswerId = isAnswered ? $"answer-{number}" : null,
            Items =
            [
                new() { Id = $"user-{number}", Kind = RemoteProtocol.ItemKinds.User, Text = "Go on" },
                new() { Id = $"answer-{number}", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Done" }
            ]
        };
        void Show(long revision, string? plan, bool isLatest, params RemoteTranscriptTurn[] turns) => chat.ApplyTranscript(new()
        {
            ChatId = id, Revision = revision, IsLatestWindow = isLatest, TranscriptVersion = $"{revision}", Turns = [.. turns],
            Status = new() { ChatId = id, PlanContent = plan, IsBusy = turns.Any(turn => turn.FinalAnswerId is null) }
        });
        string[] Places() => [.. chat.Turns.Where(turn => turn.DisplayItems.Any(item => item is PlanCardViewModel)).Select(turn => turn.Id)];

        Show(1, null, isLatest: true, Exchange(1, isAnswered: true));
        Assert.Empty(Places());
        Show(2, "# Plan", isLatest: true, Exchange(1, isAnswered: true), Exchange(2, isAnswered: false));
        Assert.Equal(["turn-1"], Places());
        Show(3, "# Plan", isLatest: true, Exchange(1, isAnswered: true), Exchange(2, isAnswered: true));
        Assert.Equal(["turn-2"], Places());

        var chip = Assert.IsType<PlanCardViewModel>(chat.Turns[1].DisplayItems[^1]);
        Assert.Equal("Plan", chip.StatusText);
        chip.OpenCommand!.Execute(null);
        Assert.True(chat.IsPlanSheetOpen && chat.HasOpenSheet);
        Assert.Null(chat.Page);

        // An earlier page of the conversation isn't where it ends.
        Show(4, "# Plan", isLatest: false, Exchange(1, isAnswered: true));
        Assert.Empty(Places());
    }

    [Fact]
    public async Task AFoldThatCouldNotBeReadIsReadOnceThePcAnswersAgain()
    {
        var pc = new Pc();
        var chat = pc.Chat(Live(2, "third"));
        var fold = Assert.IsType<WorkSummaryItemViewModel>(chat.Turns[0].Items[1]);
        fold.IsExpanded = true;
        await pc.AnswerAsync("fold", null, null);
        Assert.Equal("Activity details could not be loaded.", Assert.IsType<StepCardViewModel>(Assert.Single(fold.InnerItems)).Label);

        Assert.True(chat.ApplyUnchangedTranscript(pc.Unchanged(1), statusVersionAtRequest: null));
        await pc.AnswerAsync("fold", null, new RemoteActivityDetails { Rows = [Row(new RemoteWorkCard { Id = "work" })] });
        Assert.Equal("work", Assert.Single(fold.InnerItems).Id);
    }

    private static readonly RemoteWorkCard Writing = new() { Id = "thought", Kind = RemoteProtocol.WorkCardKinds.Reasoning, IsActive = true, DetailVersion = 1 };

    private static RemoteStreamDelta Words(MobileChatViewModel chat, string id, int offset, string text) =>
        new() { ChatId = chat.ChatId, ItemId = id, Offset = offset, Text = text, IsWork = true };

    /// <summary>What the PC is told is open, each time that changes.</summary>
    private static List<string> Told(MobileChatViewModel chat)
    {
        var told = new List<string>();
        chat.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MobileChatViewModel.OpenWork))
                told.Add(string.Join(',', chat.OpenWork));
        };
        return told;
    }

    /// <summary>A turn at work: how much the PC folded, then what it is doing.</summary>
    private static RemoteTranscriptTurn Live(int folded, params string[] now) => new()
    {
        Id = "turn", HasWorkCards = true,
        Items =
        [
            new() { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "Go" },
            .. folded == 0 ? Array.Empty<RemoteTranscriptItem>()
                : [Row(new RemoteWorkCard { Id = "fold", Kind = RemoteProtocol.WorkCardKinds.Fold, Label = "Earlier work", DetailVersion = folded })],
            .. now.Length == 0 ? Array.Empty<RemoteTranscriptItem>() : [Row([.. now.Select(id => new RemoteWorkCard { Id = id })])]
        ]
    };

    private static RemoteTranscriptItem Row(params List<RemoteWorkCard> cards) =>
        new() { Id = $"activity-{cards[0].Id}", Kind = RemoteProtocol.ItemKinds.Activity, Cards = cards };

    private static RemoteTranscriptTurn Turn(params List<RemoteWorkCard> cards) =>
        new() { Id = "turn", HasWorkCards = true, Items = [Row(cards)] };

    private static RemoteActivityDetails Steps(params List<RemoteWorkStep> steps) => new() { Steps = steps };

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; !condition(); attempt++)
        {
            Assert.True(attempt < 200, "The card never got there.");
            await Task.Delay(10);
        }
    }

    /// <summary>A PC whose answers wait until the test gives them.</summary>
    private sealed class Pc : IRemoteCommandSink, IRemoteActivityDetailSink
    {
        private readonly Channel<(string Card, string? Step, TaskCompletionSource<RemoteActivityDetails?> Answer)> _requests =
            Channel.CreateUnbounded<(string, string?, TaskCompletionSource<RemoteActivityDetails?>)>();
        private readonly Guid _chatId = Guid.NewGuid();

        public int Requests { get; private set; }
        public bool ShowsLikePc { get; init; }

        public MobileChatViewModel Chat(RemoteTranscriptTurn turn)
        {
            var chat = new MobileChatViewModel(this);
            chat.Reset(_chatId, "Work");
            chat.ApplyTranscript(Transcript(1, turn));
            return chat;
        }

        public RemoteTranscript Transcript(long revision, RemoteTranscriptTurn turn) => new()
        {
            ChatId = _chatId, Revision = revision, IsLatestWindow = true, TranscriptVersion = $"{revision}", Turns = [turn],
            Status = new RemoteChatStatus { ChatId = _chatId }
        };

        public RemoteTranscript Unchanged(long revision) => new()
        {
            ChatId = _chatId, Revision = revision, IsUnchanged = true, IsLatestWindow = true, TranscriptVersion = $"{revision}",
            Status = new RemoteChatStatus { ChatId = _chatId }
        };

        public async Task<TaskCompletionSource<RemoteActivityDetails?>> NextAsync(string card, string? step)
        {
            var request = await _requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((card, step), (request.Card, request.Step));
            return request.Answer;
        }

        public async Task AnswerAsync(string card, string? step, RemoteActivityDetails? details)
        {
            (await NextAsync(card, step)).SetResult(details);
            // What waits for the answer runs on, as it does on a phone's UI thread.
            await Task.Delay(30);
        }

        public Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId)
        {
            Assert.Equal(_chatId, chatId);
            Requests++;
            var answer = new TaskCompletionSource<RemoteActivityDetails?>();
            Assert.True(_requests.Writer.TryWrite((cardId, stepId, answer)));
            return answer.Task;
        }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }
}