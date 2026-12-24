using System.Threading.Channels;
using Lumi.Mobile.ViewModels;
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
    public async Task ALongStepIsReadWholeWhenItOpensAndItsBeginningNeverReplacesIt()
    {
        var pc = new Pc();
        var beginning = new RemoteWorkStep { Id = "s", Command = "dotnet build", HasMore = true };
        var card = new RemoteWorkCard { Id = "work", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Build", Meta = "21s", Icon = "terminal", Steps = [beginning] };
        var chat = pc.Chat(Turn(card, new RemoteWorkCard { Id = "group", Label = "Finished 2 actions" }));
        var step = Assert.IsType<StepCardViewModel>(chat.Turns[0].Items[0]);
        Assert.Equal(("dotnet build", true, false), (step.TerminalCommand, step.IsTerminal, step.HasDetails));
        Assert.Equal(0, pc.Requests);

        step.IsExpanded = true;
        await pc.AnswerAsync("work", null, Steps(new RemoteWorkStep { Id = "s", Command = "dotnet build", Output = "Build succeeded." }));
        Assert.Equal("Build succeeded.", step.TerminalOutput);
        chat.ApplyTranscript(pc.Transcript(2, Turn(card, new RemoteWorkCard { Id = "group", Label = "Finished 2 actions" })));
        Assert.Equal("Build succeeded.", step.TerminalOutput);
        Assert.Equal(1, pc.Requests);

        // The same for a step in a card's list, which is read on its own.
        var group = Assert.IsType<WorkGroupViewModel>(chat.Turns[0].Items[1]);
        group.IsExpanded = true;
        await pc.AnswerAsync("group", null, Steps(beginning, new() { Id = "t", Name = "Reading file", Parameters = "**Path:** a.cs" }));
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
            Id = "work", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Run the tests", Meta = "4s", Icon = "terminal",
            Steps = [new() { Id = "s", Command = "dotnet test", HasMore = true }]
        })));
        var done = Assert.IsType<StepCardViewModel>(chat.Turns[0].Items[0]);
        Assert.True(done.IsExpanded);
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

    [Fact]
    public async Task AThoughtBeingWrittenIsReadAgainWhenItOpensAgain()
    {
        var pc = new Pc();
        var chat = pc.Chat(Turn(new RemoteWorkCard { Id = "thought", Kind = RemoteProtocol.WorkCardKinds.Reasoning, IsActive = true, DetailVersion = 1 }));
        var thought = Assert.IsType<ReasoningCardViewModel>(chat.Turns[0].Items[0]);
        thought.IsExpanded = true;
        await pc.AnswerAsync("thought", null, new RemoteActivityDetails { Text = "It races" });
        thought.IsExpanded = false;

        // The PC says nothing of each word, so its version is still the one held.
        thought.IsExpanded = true;
        await pc.AnswerAsync("thought", null, new RemoteActivityDetails { Text = "It races its own server" });
        Assert.Equal("It races its own server", thought.Content);
    }

    [Fact]
    public void WorkFoldsWhereThePcSaysAndOpensAroundACardTheUserHasOpen()
    {
        var pc = new Pc();
        var chat = pc.Chat(Conversation(fold: null));
        var turn = Assert.Single(chat.Turns);
        // Each card is a row of its own, as on the desktop.
        Assert.Equal(new[] { "user", "thought", "work", "progress", "check", "answer" }, turn.DisplayItems.Select(item => item.Id));
        var thought = Assert.IsType<ReasoningCardViewModel>(turn.DisplayItems[1]);
        var work = Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[2]);
        work.IsExpanded = true;

        chat.ApplyTranscript(pc.Transcript(2, Conversation(fold: "Worked for 2m 14s · 1 failed")));
        Assert.Equal(new[] { "user", "fold", "answer", "files-user" }, turn.DisplayItems.Select(item => item.Id));
        var fold = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        Assert.Equal(("Worked for 2m 14s · 1 failed", true, true), (fold.Label, fold.HasFailures, fold.IsExpanded));
        Assert.Equal(new[] { "thought", "work", "progress", "check" }, fold.InnerItems.Select(item => item.Id));
        Assert.Same(thought, fold.InnerItems[0]);
        Assert.Same(work, fold.InnerItems[1]);

        var files = Assert.IsType<FileChangesItemViewModel>(turn.DisplayItems[^1]);
        Assert.Equal(("2 files changed", "+18", "\u22125", true), (files.Label, files.TotalStatsAdded, files.TotalStatsRemoved, files.HasTotalRemovals));
        Assert.Equal(new[] { ("App.cs", "\u2026\\Lumi\\Views", "edit"), ("notes.md", "docs", "create") },
            files.FileChanges.Select(file => (file.FileName, file.DirectoryHint!, file.IconKey)));

        // What folds is the PC's to say, so an answer's words don't unfold the work before it.
        Assert.True(chat.ApplyDelta(new RemoteStreamDelta { ChatId = chat.ChatId, ItemId = "answer", Offset = 4, Text = " more" }));
        Assert.Same(fold, turn.DisplayItems[1]);

        static RemoteTranscriptTurn Conversation(string? fold)
        {
            var id = fold is null ? null : "fold";
            return new()
            {
                Id = "turn", FinalAnswerId = fold is null ? null : "answer",
                Folds = fold is null ? [] : [new() { Id = "fold", Label = fold, HasFailures = true }],
                FileChangeCount = fold is null ? 0 : 2,
                FileChanges = fold is null ? null :
                [
                    new() { Path = @"C:\src\Lumi\Views\App.cs", FileName = "App.cs", Operation = "Modified", LinesAdded = 10, LinesRemoved = 5 },
                    new() { Path = "docs/notes.md", FileName = "notes.md", Operation = "Created", LinesAdded = 8 }
                ],
                Items =
                [
                    new() { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "Fix it" },
                    Row(id, new() { Id = "thought", Kind = RemoteProtocol.WorkCardKinds.Reasoning, Meta = "Looking" }, new() { Id = "work", Label = "Finished 2 actions" }),
                    new() { Id = "progress", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Found it.", IsProgress = true, FoldId = id },
                    Row(id, new RemoteWorkCard { Id = "check", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Run the tests" }),
                    new() { Id = "answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Done" }
                ]
            };
        }
    }

    [Fact]
    public void ACardTheUserHasOpenStaysInViewUntilTheTurnEnds()
    {
        var pc = new Pc();
        var chat = pc.Chat(Live([], ["thought", "work"]));
        var turn = Assert.Single(chat.Turns);
        var work = Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[2]);
        work.IsExpanded = true;

        chat.ApplyTranscript(pc.Transcript(2, Live(["thought", "work", "second"], ["third"])));
        Assert.Equal(new[] { "user", "fold", "work", "second", "third" }, turn.DisplayItems.Select(item => item.Id));
        Assert.False(Fold().IsExpanded);

        // Closed, it folds away with the rest.
        work.IsExpanded = false;
        chat.ApplyTranscript(pc.Transcript(3, Live(["thought", "work", "second", "third"], ["fourth"])));
        Assert.Equal(new[] { "user", "fold", "fourth" }, turn.DisplayItems.Select(item => item.Id));

        // The end of the turn folds an open card too, and the line opens around it.
        var fourth = Assert.IsType<WorkGroupViewModel>(turn.DisplayItems[2]);
        fourth.IsExpanded = true;
        chat.ApplyTranscript(pc.Transcript(4, Live(["thought", "work", "second", "third", "fourth"], [], isSettled: true)));
        Assert.Equal(new[] { "user", "fold" }, turn.DisplayItems.Select(item => item.Id));
        Assert.True(Fold().IsExpanded);

        // So does an open line whose work another line takes in.
        chat = pc.Chat(Live(["thought", "work"], ["second"]));
        turn = Assert.Single(chat.Turns);
        Fold().IsExpanded = true;
        var ended = Live(["thought", "work", "second"], [], isSettled: true);
        ended.Folds![0].Id = ended.Items[1].FoldId = "another";
        chat.ApplyTranscript(pc.Transcript(2, ended));
        Assert.Equal(("another", true), (Fold().Id, Fold().IsExpanded));

        WorkSummaryItemViewModel Fold() => Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
    }

    /// <summary>A turn at work: what the PC folded, then what it is doing.</summary>
    private static RemoteTranscriptTurn Live(string[] folded, string[] now, bool isSettled = false) => new()
    {
        Id = "turn", IsSettled = isSettled,
        Folds = folded.Length == 0 ? [] : [new() { Id = "fold", Label = "Earlier work" }],
        Items =
        [
            new() { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "Go" },
            .. folded.Length == 0 ? Array.Empty<RemoteTranscriptItem>() : [Row("fold", [.. folded.Select(id => new RemoteWorkCard { Id = id })])],
            .. now.Length == 0 ? Array.Empty<RemoteTranscriptItem>() : [Row(null, [.. now.Select(id => new RemoteWorkCard { Id = id })])]
        ]
    };

    private static RemoteTranscriptItem Row(string? fold, params List<RemoteWorkCard> cards) =>
        new() { Id = $"activity-{cards[0].Id}", Kind = RemoteProtocol.ItemKinds.Activity, FoldId = fold, Cards = cards };

    private static RemoteTranscriptTurn Turn(params List<RemoteWorkCard> cards) =>
        new() { Id = "turn", Folds = [], Items = [Row(null, cards)] };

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

        public MobileChatViewModel Chat(RemoteTranscriptTurn turn)
        {
            var chat = new MobileChatViewModel(this);
            chat.Reset(_chatId, "Work");
            chat.ApplyTranscript(Transcript(1, turn));
            return chat;
        }

        public RemoteTranscript Transcript(long revision, RemoteTranscriptTurn turn) => new()
        {
            ChatId = _chatId, Revision = revision, IsLatestWindow = true, Turns = [turn],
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