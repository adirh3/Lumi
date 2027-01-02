using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using Lumi.UI;
using Lumi.Localization;
using Lumi.Mobile.ViewModels;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using StrataTheme.Controls;
using StrataTheme.Diff;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// The phone and the desktop show Lumi's work with the same templates, so what those read has to be the same too.
/// One reader reads both apps' items through the contracts the templates bind to.
/// </summary>
public sealed class RemoteWorkCardsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly DataStore _store = new(new AppData());

    public RemoteWorkCardsTests() => Loc.Load("en");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APhoneShowsWhatTheDesktopShows(bool opened)
    {
        var messages = FinishedWork();
        var desktop = Desktop(messages, isWorking: false);
        using var phone = Phone(messages, isWorking: false);

        var shown = Read(desktop, opened);
        Assert.Contains("fold | Worked for 1m 56s · 1 failed | failures", shown);
        Assert.Contains(shown, line => line.StartsWith("files | 2 files changed | +7 | −2", StringComparison.Ordinal));
        AssertSame(shown, Read(phone.DisplayItems, opened));
        // A phone knows the project's files by their place in it, never by where the PC keeps them.
        Assert.Equal(["src/Lumi", "docs"], Assert.Single(phone.DisplayItems.OfType<FileChangesItemViewModel>()).FileChanges.Select(file => file.DirectoryHint));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APhoneShowsWorkAtHandAsTheDesktopDoes(bool opened)
    {
        List<ChatMessage> several =
        [
            User("Run everything."),
            Thought("The suite takes a while, so I'll read meanwhile."),
            Step("a", "view", """{"path":"docs/testing.md"}"""),
            Step("b", "powershell", """{"command":"dotnet test Lumi.slnx","description":"Run all tests"}""", "InProgress"),
            Step("c", "web_search", """{"query":"xunit parallel collections"}""", "InProgress"),
            Step("d", "view", """{"path":"README.md"}""", "InProgress"),
            Step("e", "grep", """{"pattern":"Trait"}""", "InProgress"),
            Step("f", "update_todo", """{"todos":"- [x] Start the suite\n- [ ] Read the results\n- [ ] Report"}""")
        ];
        List<ChatMessage> alone = [User("Build it."), Step("a", "powershell", """{"command":"dotnet build"}""", "InProgress")];
        alone[1].ToolOutput = "Restoring…";

        foreach (var messages in new[] { several, alone })
        {
            var shown = Read(Desktop(messages, isWorking: true), opened);
            using var phone = Phone(messages, isWorking: true);
            AssertSame(shown, Read(phone.DisplayItems, opened));
        }
    }

    /// <summary>
    /// A turn as it happens. The phone's view of it is made anew at every change, and at every change it is what a
    /// window that watched it all along shows: what folded, under which name, and what is still in view.
    /// </summary>
    [Fact]
    public void APhoneFollowsATurnAsAWindowThatWatchesItDoes()
    {
        var turns = new ObservableCollection<TranscriptTurn>();
        var window = Builder();
        window.SetLiveTarget(turns);
        var messages = new List<ChatMessage>();
        var rows = new Dictionary<ChatMessage, ChatMessageViewModel>();
        var seen = new HashSet<string>();
        using var other = Window(messages, isWorking: true);
        // One whose lines are all open reads each row that folds once.
        var read = new List<string>();
        using var open = new TranscriptTurnViewModel("turn-0", new WorkSource((cardId, stepId) =>
        {
            var details = Travel(new RemoteWorkCards(_store).BuildDetails(Guid.Empty, Copies(messages), cardId, stepId, isWorking: true, null));
            read.AddRange(RowIds(details?.Rows ?? []));
            return Task.FromResult(details);
        }));

        Add(User("Fix the flaky test."));
        var thought = Add(Writing(Thought("**Finding")));
        Write(thought, "**Finding the test**\n\nIt is in the hub's tests.");
        Assert.Equal("Finding the test", Assert.Single(Cards(), card => card.Kind == RemoteProtocol.WorkCardKinds.Reasoning).Meta);
        Finish(thought);
        var search = Add(Step("a", "grep", """{"pattern":"Flaky"}""", "InProgress"));
        Finish(search);
        var first = Add(Step("b", "view", """{"path":"tests/Hub.cs"}""", "InProgress"));
        var second = Add(Step("c", "powershell", """{"command":"dotnet test","description":"Run the hub tests"}""", "InProgress"));
        Finish(second, "Failed: 1");
        Finish(first);
        Add(Thought("The test races its own server."));
        var docs = Add(Step("d", "lumi_fetch", """{"url":"https://xunit.net"}""", "InProgress"));
        Finish(docs, "It did not answer.", "Failed");
        var update = Add(Writing(Said("The test races.")));
        Write(update, "The test races its own server. I'll lock the list.");
        Finish(update, isProgress: true);
        var plan = Add(Step("e", "update_todo", """{"todos":"- [x] Find it\n- [ ] Fix it\n- [ ] Run the tests"}""", "InProgress"));
        Finish(plan);
        var edit = Add(Step("f", "edit", """{"path":"tests/Hub.cs","old_str":"a","new_str":"b"}""", "InProgress"));
        Finish(edit);
        Finish(Add(Writing(Said("The list is locked. I'll check the other tests."))), isProgress: true);
        Add(Thought("Someone should check the other tests."));
        var agent = Add(Step("g", "task", """{"description":"Look for races","prompt":"List them.","agent_type":"explore"}""", "InProgress"));
        var inner = Step("h", "view", """{"path":"tests/Other.cs"}""", "InProgress");
        inner.ParentToolCallId = "g";
        Add(inner);
        Finish(inner);
        Finish(agent, "None.");
        // The third update folds the first on both surfaces, including a phone reading the open fold.
        Finish(Add(Writing(Said("No other races turned up. I'll run the suite."))), isProgress: true);
        plan = Add(Step("i", "update_todo", """{"todos":"- [x] Find it\n- [x] Fix it\n- [ ] Run the tests"}""", "InProgress"));
        Finish(plan);
        Add(Thought("Now the whole suite."));
        var suite = Add(Step("j", "powershell", """{"command":"dotnet test Lumi.slnx","description":"Run all tests"}""", "InProgress"));
        Finish(suite, "Passed!");
        var answer = Add(Writing(Said("Fixed.")));
        Write(answer, "Fixed: the list is locked while the test reads it.");
        Finish(answer, isProgress: false);
        foreach (var state in new[] { "fold | Earlier work · reasoned", "now | Run the hub tests", "at work | command | Run all tests", "fold | Worked for" })
            Assert.True(seen.Any(line => line.Contains(state, StringComparison.Ordinal)), $"Never saw: {state}\n{string.Join('\n', seen)}");
        // Only the end of the turn joins its lines into one, which is read whole.
        var folded = open.Items.OfType<WorkSummaryItemViewModel>().Sum(line => line.InnerItems.Count);
        Assert.InRange(read.Count, folded, 2 * folded);

        ChatMessage Add(ChatMessage message)
        {
            messages.Add(message);
            window.ProcessMessageToTranscript(rows[message] = new ChatMessageViewModel(message));
            Compare($"added {message.ToolName ?? message.Role}");
            return message;
        }

        void Write(ChatMessage message, string text)
        {
            message.Content = text;
            rows[message].NotifyContentChanged();
            Compare($"wrote {message.Role}");
        }

        void Finish(ChatMessage message, string? output = null, string status = "Completed", bool? isProgress = null)
        {
            if (message.Role == "tool")
            {
                (message.ToolStatus, message.ToolOutput, message.ToolDurationMs) = (status, output, 1_000);
                rows[message].NotifyToolStatusChanged();
            }
            else
            {
                (message.IsStreaming, message.IsProgress) = (false, isProgress);
                rows[message].NotifyStreamingEnded();
            }

            Compare($"finished {message.ToolName ?? message.Role}");
        }

        void Compare(string after)
        {
            using var phone = Phone(messages, isWorking: true);
            var shown = Read(turns.SelectMany(turn => turn.Items), null);
            seen.UnionWith(shown);
            AssertSame([$"after {messages.Count}: {after}", .. shown], [$"after {messages.Count}: {after}", .. Read(phone.DisplayItems, null)]);

            // Another desktop's window that watched it too has open what this one opened by itself.
            other.Apply(Sent(messages, isWorking: true));
            AssertSame([after, .. Opened(turns.SelectMany(turn => turn.Items))], [after, .. Opened(other.DisplayItems)]);

            open.Apply(Sent(messages, isWorking: true));
            foreach (var line in open.DisplayItems.OfType<WorkSummaryItemViewModel>())
                line.IsExpanded = true;
            AssertSame([after, .. InLines(turns.SelectMany(turn => turn.Items))], [after, .. InLines(open.DisplayItems)]);
        }

        static List<string> InLines(IEnumerable<object> items) =>
            Read(items.OfType<IWorkSummary>().SelectMany(line => line.InnerItems.Cast<object>()).ToList(), null);

        IEnumerable<RemoteWorkCard> Cards() => Project(messages, isWorking: true).Turns[0].Items.SelectMany(item => item.Cards ?? []);

        static ChatMessage Writing(ChatMessage message)
        {
            message.IsStreaming = true;
            return message;
        }
    }

    /// <summary>
    /// A phone hears no more of a card that folded while the user has it open, and work often folds in the very update
    /// that ends it. So it asks once how the card ended.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACardHeldOpenShowsHowItEnded(bool isAnnounced)
    {
        List<ChatMessage> messages = [User("Fix it."), Thought("First."), Step("a", "view", """{"path":"a.cs"}"""), Thought("It races")];
        messages[^1].IsStreaming = true;
        using var phone = Phone(messages, isWorking: true);
        var thought = Assert.IsType<ReasoningCardViewModel>(phone.Items[^1]);
        thought.IsExpanded = true;
        Assert.Equal((true, "It races"), (thought.IsActive, thought.Content));

        (messages[^1].Content, messages[^1].IsStreaming) = ("It races its own server.", false);
        // What Lumi says it is about to do names the card, and isn't a step of it.
        if (isAnnounced)
            messages.Add(Step("i", "report_intent", """{"intent":"Testing the fix"}"""));
        messages.Add(Step("b", "powershell", """{"command":"dotnet test","description":"Run the tests"}""", "InProgress"));
        phone.Apply(Sent(messages, isWorking: true));
        Assert.Equal([typeof(WorkSummaryItemViewModel), typeof(ReasoningCardViewModel), typeof(WorkGroupViewModel)], phone.Items.Skip(1).Select(item => item.GetType()));
        Assert.Same(thought, phone.Items[2]);
        Assert.Equal((false, "It races its own server."), (thought.IsActive, thought.Content));
        thought.IsExpanded = false;

        // A command is a chip once it ended, as on the desktop.
        Assert.IsType<WorkGroupViewModel>(phone.Items[^1]).SingleTool!.IsExpanded = true;
        (messages[^1].ToolStatus, messages[^1].ToolOutput, messages[^1].ToolDurationMs) = ("Failed", "Failed: 1", 4_000);
        messages.Add(Thought("Now the lock."));
        phone.Apply(Sent(messages, isWorking: true));
        var command = Assert.IsType<StepCardViewModel>(phone.Items[2]);
        Assert.Equal(("Run the tests", "dotnet test · 4.0s", true, true, "Failed: 1"), (command.Label, command.Meta, command.HasError, command.IsExpanded, command.TerminalOutput));
        Assert.Equal(4, phone.Items.Count);
    }

    [Fact]
    public void AReceiptStaysByEarlierWorkUntilTheTurnEnds()
    {
        _store.Data.Settings.ShowToolCalls = false;
        var chat = new Chat();
        var phone = new MobileChatViewModel(new Nothing());
        phone.Reset(chat.Id, chat.Title);
        List<ChatMessage> messages = [User("Publish it."), Said("I'll check the build.", isProgress: true)];
        var request = new RemoteApproval { Id = "session/publish", Title = "Publish", Answers = [RemoteProtocol.ApprovalAnswers.Deny] };
        Show(request);
        var rows = Assert.Single(phone.Turns).DisplayItems;
        var receipt = Assert.IsType<ApprovalItemViewModel>(rows[^1]);
        var denied = request with { State = RemoteApprovalState.Denied, Receipt = "Denied by you", Answers = [] };
        phone.ApplyStatus(new RemoteChatStatus { ChatId = chat.Id, IsBusy = true, Approvals = [denied] });

        messages.Add(Said("I'll leave it local.", isProgress: true));
        messages.Add(Said("Checking the files.", isProgress: true));
        Show(denied);
        var fold = Assert.Single(rows.OfType<WorkSummaryItemViewModel>());
        Assert.Same(receipt, rows[rows.IndexOf(fold) + 1]);
        Assert.Equal("Denied by you", receipt.ReceiptText);
        Assert.False(fold.IsExpanded);

        messages.Add(Said("Nothing was published."));
        Show(null);
        Assert.DoesNotContain(receipt, rows);

        void Show(RemoteApproval? approval) => phone.ApplyTranscript(RemoteProjector.BuildTranscript(
            chat, Copies(messages), new RemoteChatStatus
            {
                ChatId = chat.Id, IsBusy = approval is not null, Approvals = approval is null ? null : [approval]
            }, showReasoning: true, showToolCalls: false, revision: messages.Count, compact: true, workCards: new RemoteWorkCards(_store)));
    }

    [Fact]
    public void ALivePlanOpensWithThePcInDevicesButWaitsForATapOnThePhone()
    {
        List<ChatMessage> messages =
        [
            User("Check the task plan."),
            Step("plan", "sql", """{"description":"Read task plan","query":"SELECT * FROM todos"}"""),
            Step("read", "view", """{"path":"README.md"}"""),
            Thought("Checking the steps."),
            Said("Ready to proceed.", isProgress: true)
        ];
        var desktop = Opened(Desktop(messages, isWorking: true));
        Assert.Equal(["fold open"], desktop);
        using var other = Window(messages, isWorking: true);
        using var phone = Phone(messages, isWorking: true);
        AssertSame(desktop, Opened(other.DisplayItems));
        Assert.NotEmpty(Assert.Single(other.Items.OfType<WorkSummaryItemViewModel>()).InnerItems);
        Assert.Equal(["fold"], Opened(phone.DisplayItems));
        Assert.Empty(Assert.Single(phone.Items.OfType<WorkSummaryItemViewModel>()).InnerItems);

        messages.Add(Said("All done."));
        other.Apply(Sent(messages, isWorking: false));
        Assert.Equal(["fold"], Opened(other.DisplayItems));
    }

    /// <summary>Alone it shows its console. With other steps its card opens onto all of them.</summary>
    [Theory]
    [InlineData(true, "command open")]
    [InlineData(false, "group open")]
    public void ACommandLeftRunningIsOpenInAnotherDesktopsWindowUntilItEnds(bool isAlone, string open)
    {
        List<ChatMessage> messages =
        [
            User("Serve the site."),
            Step("a", "view", """{"path":"site.md"}"""),
            Step("b", "powershell", """{"command":"npm start","mode":"async"}""", output: "Listening"),
            Thought("It is up.")
        ];
        if (isAlone)
            messages.RemoveAt(1);
        var command = messages.Single(message => message.ToolCallId == "b");
        var turns = new ObservableCollection<TranscriptTurn>();
        var window = Builder();
        window.SetLiveTarget(turns);
        foreach (var message in messages)
            window.ProcessMessageToTranscript(new ChatMessageViewModel(message));
        window.SetTerminalRunningInBackground("b", true);
        HashSet<string> running = ["b"];
        using var other = Window(messages, isWorking: false, running);
        Assert.Contains(open, Opened(other.DisplayItems));
        AssertSame(Opened(turns.SelectMany(turn => turn.Items)), Opened(other.DisplayItems));
        // Its console is streamed, by the id the hub knows its command by.
        var group = Assert.Single(other.Items.OfType<WorkGroupViewModel>());
        Assert.Contains(RemoteWorkCards.ConsoleOf(command).StepId, (isAlone ? [group.SingleTool!] : group.ToolCalls.AsEnumerable()).Select(step => step.Id));

        // Once it ends its card closes again, and folds with the rest.
        other.Apply(Sent(messages, isWorking: false));
        Assert.Equal(["fold"], Opened(other.DisplayItems));
    }

    /// <summary>What the PC opened stays the PC's to close, also once another step joins the one it showed.</summary>
    [Fact]
    public void ACommandThatAnotherStepJoinsStillClosesWithThePcsTranscript()
    {
        List<ChatMessage> messages = [User("Serve the site."), Step("a", "powershell", """{"command":"npm start","mode":"async"}""", output: "Listening")];
        var turns = new ObservableCollection<TranscriptTurn>();
        var window = Builder();
        window.SetLiveTarget(turns);
        foreach (var message in messages)
            window.ProcessMessageToTranscript(new ChatMessageViewModel(message));
        window.SetTerminalRunningInBackground("a", true);
        HashSet<string> running = ["a"];
        using var other = Window(messages, isWorking: true, running);
        Compare("command open");

        messages.Add(Step("b", "view", """{"path":"site.md"}"""));
        window.ProcessMessageToTranscript(new ChatMessageViewModel(messages[^1]));
        other.Apply(Sent(messages, isWorking: true, running));
        Compare("group open");

        window.SetTerminalRunningInBackground("a", false);
        other.Apply(Sent(messages, isWorking: true));
        Compare("group");

        void Compare(string shown)
        {
            Assert.Equal(shown, Opened(other.DisplayItems)[0]);
            AssertSame(Opened(turns.SelectMany(turn => turn.Items)), Opened(other.DisplayItems));
        }
    }

    /// <summary>The words of a thought go to the card that shows them, which goes on from the thoughts right before it.</summary>
    [Fact]
    public void AThoughtBeingWrittenIsStreamedToTheCardItBelongsTo()
    {
        var announced = Step("a", "announce_file", """{"filePath":"C:\\report.pdf"}""");
        List<ChatMessage> messages = [User("Go"), Thought("First."), Thought("Second."), announced, Thought("Third."), Thought("Fourth")];
        messages[^1].IsStreaming = true;
        var rows = messages.Select(message => new ChatMessageViewModel(message)).ToList();
        var cards = Sent(messages, isWorking: true).Items.SelectMany(item => item.Cards ?? []).ToList();

        var (cardId, text) = RemoteWorkCards.ThoughtOf(rows, rows[^1]);
        Assert.Equal((messages[4].Id.ToString("N"), "Third.\n\nFourth"), (cardId, text));
        // A file between two thoughts parts them, as on the desktop.
        Assert.Equal([messages[1].Id.ToString("N"), cardId], cards.Select(card => card.Id));
        Assert.True(cards[^1].IsOpen);
        Assert.Equal(text, new RemoteWorkCards(_store).BuildDetails(Guid.Empty, messages, cardId, stepId: null, isWorking: true, null)!.Text);
    }

    /// <summary>What folded stays on the PC until its line opens, and then comes as it was in view.</summary>
    [Fact]
    public void AFoldLeavesItsRowsOnThePcAndReadsThemAsTheyWere()
    {
        var messages = FinishedWork();
        var file = Step("t10", "announce_file", """{"filePath":"C:\\report.pdf"}""");
        messages.Insert(10, file);
        var turn = Sent(messages, isWorking: false);
        Assert.Equal(["user", "activity", "file", "assistant"], turn.Items.Select(item => item.Kind));
        var fold = Assert.Single(turn.Items[1].Cards!);
        Assert.Equal((RemoteProtocol.WorkCardKinds.Fold, "Worked for 1m 56s · 1 failed", true), (fold.Kind, fold.Label!, fold.HasFailures));
        Assert.DoesNotContain("I'll go by the code", JsonSerializer.Serialize(turn, RemoteJsonContext.Default.RemoteTranscriptTurn));

        var cards = new RemoteWorkCards(_store);
        Assert.Equal(messages[1].Id.ToString("N"), RemoteWorkCards.FirstRowOf(fold.Id));
        var rows = cards.BuildDetails(Guid.Empty, messages, fold.Id, stepId: null, isWorking: false, null)!.Rows!;
        Assert.Equal(["activity", "assistant", "activity"], rows.Select(row => row.Kind));
        Assert.Contains("I'll go by the code", rows[1].Text);
        // Each of its cards says what its line shows, and is read as it opens.
        Assert.All(rows.SelectMany(row => row.Cards ?? []), card => Assert.Null(card.Steps));
        Assert.Null(cards.BuildDetails(Guid.Empty, messages, $"fold-{Guid.NewGuid():N}", stepId: null, isWorking: false, null));
        // One that has the first of them needs only the rest.
        var ids = RowIds(rows).ToList();
        Assert.Equal(6, ids.Count);
        for (var index = 0; index < ids.Count; index++)
        {
            var rest = cards.BuildDetails(Guid.Empty, messages, fold.Id, ids[index], isWorking: false, null)!;
            Assert.Equal(ids[index], rest.After);
            Assert.Equal(ids.Skip(index + 1), RowIds(rest.Rows!));
        }
        var whole = cards.BuildDetails(Guid.Empty, messages, fold.Id, "gone", isWorking: false, null)!;
        Assert.Null(whole.After);
        Assert.Equal(ids, RowIds(whole.Rows!));
        // The turn may have ended since the phone was told of the line, which then covers more and is named anew.
        Assert.Equal(rows.Select(row => row.Id), cards.BuildDetails(Guid.Empty, messages, $"fold-{rows[1].Id}", stepId: null, isWorking: false, null)!.Rows!.Select(row => row.Id));

        // Only more work changes what a line covers, not that its turn ended.
        List<ChatMessage> live = [.. messages.Take(4), Thought("Next."), Step("u", "view", "{}", "InProgress")];
        long Version() => Assert.Single(Sent(live, isWorking: true).Items.SelectMany(item => item.Cards ?? []), card => card.Kind == RemoteProtocol.WorkCardKinds.Fold).DetailVersion;
        var first = Version();
        live[^1].ToolOutput = "Reading";
        Assert.Equal(first, Version());
        live[^1].ToolStatus = "Completed";
        live.Add(Step("v", "view", "{}", "InProgress"));
        live.Insert(live.Count - 1, Thought("And then."));
        Assert.NotEqual(first, Version());
    }

    [Fact]
    public void AQuotedUpdatesFoldHasTheSameIdWhenASkillAlreadyShowedInAnEarlierTurn()
    {
        _store.Data.Skills.Add(new() { Name = "Review" });
        var update = Said("Checking the tests.", isProgress: true);
        List<ChatMessage> exchange =
        [
            User("Again."), Step("again", "fetch_skill", """{"name":"Review"}"""),
            Said("Checking the code.", isProgress: true), update, Said("All clear.")
        ];
        var sent = Project([User("Review."), Step("first", "fetch_skill", """{"name":"Review"}"""), Said("Done."), .. exchange], isWorking: false);
        var fold = Assert.Single(sent.Turns[^1].Items.SelectMany(row => row.Cards ?? []));
        var id = update.Id.ToString("N");
        var location = new RemoteWorkCards(_store).BuildDetails(Guid.Empty, exchange, id, id, isWorking: false, null);
        Assert.Equal(fold.Id, Assert.Single(Assert.Single(location!.Rows!).Cards!).Id);
    }

    /// <summary>
    /// A row of the Workspace leads to the row of the transcript that shows it, behind the fold that covers it: a step to its
    /// card, an agent's own step to that agent's, and what shows nowhere to what came next.
    /// </summary>
    [Fact]
    public void AStepIsFoundOnTheRowThatShowsIt()
    {
        var inner = Step("inner", "web_search", """{"query":"data races"}""");
        inner.ParentToolCallId = "agent";
        List<ChatMessage> messages =
        [
            User("Review it."),
            Step("intent", "report_intent", """{"intent":"Reading the hub"}"""),
            Step("a", "view", """{"path":"a.cs"}"""),
            Step("b", "view", """{"path":"b.cs"}"""),
            Said("Now the agents.", isProgress: true),
            Step("docs", "task", """{"description":"Check the docs","agent_type":"explore"}"""),
            Step("agent", "task", """{"description":"Look for races","agent_type":"explore"}"""),
            inner,
            Said("There are two.")
        ];
        var fold = Assert.Single(Sent(messages, isWorking: false).Items.SelectMany(item => item.Cards ?? [])).Id;
        var (steps, agents) = (Id(2), Id(5));
        Assert.Equal([steps, Id(4), agents], RowIds(Folded(messages)));

        foreach (var (message, row) in new[] { (1, steps), (2, steps), (3, steps), (4, Id(4)), (5, agents), (6, agents), (7, agents) })
            Assert.Equal((row, fold), PlaceOf(message, isWorking: false));
        foreach (var message in new[] { 0, 8 })
            Assert.Equal((Id(message), null), PlaceOf(message, isWorking: false));
        Assert.Null(new RemoteWorkCards(_store).BuildDetails(Guid.Empty, messages, "gone", RemoteProtocol.PlaceOfMessage, isWorking: false, null));

        // My Lumi shows none of its work, only what it said next.
        foreach (var (message, row) in new[] { (0, 0), (2, 8), (6, 8), (8, 8) })
            Assert.Equal((Id(row), null), PlaceOf(message, isWorking: false, isCompanion: true));

        // Nothing covers the agents while they are at work.
        messages.RemoveAt(8);
        Assert.Equal((agents, null), PlaceOf(7, isWorking: true));
        Assert.Equal((Id(0), null), PlaceOf(7, isWorking: true, isCompanion: true));

        string Id(int message) => messages[message].Id.ToString("N");
        (string Row, string? Fold) PlaceOf(int message, bool isWorking, bool isCompanion = false)
        {
            var rows = Travel(new RemoteWorkCards(_store).BuildDetails(
                Guid.Empty, messages, Id(message), RemoteProtocol.PlaceOfMessage, isWorking, null, isCompanion: isCompanion))!.Rows!;
            return (rows[0].Id, rows.Count == 1 ? null : Assert.Single(rows[1].Cards!).Id);
        }
    }

    [Fact]
    public void AWorkspaceSearchInsideAnAgentLeadsToThatAgent_NotTheNextSearch()
    {
        var agent = Step("agent", "task", """{"description":"Check the docs","agent_type":"explore"}""");
        var nested = Step("inner", "web_search", """{"query":"API docs"}""");
        nested.ParentToolCallId = agent.ToolCallId;
        List<ChatMessage> messages =
        [
            User("Compare them."), agent, nested,
            Step("other", "web_search", """{"query":"release notes"}"""), Said("Done.")
        ];
        using var surface = new ChatViewModel(_store, TestCopilot.Shared);
        foreach (var message in messages)
            surface.Messages.Add(new ChatMessageViewModel(message));
        surface.RebuildTranscript();

        var activity = Assert.Single(surface.Workspace.Activity.All, row => row.Title == "API docs");
        var place = new RemoteWorkCards(_store).BuildDetails(
            Guid.Empty, messages, activity.MessageId.ToString("N"), RemoteProtocol.PlaceOfMessage, isWorking: false, null);
        Assert.Equal(agent.Id.ToString("N"), place!.Rows![0].Id);
    }

    /// <summary>What only the desktop used to read of a live step: the plan its query changed, and the skill it loaded.</summary>
    [Fact]
    public void APlanKeptInTheAgentsTodosAndASkillsNameReachThePhone()
    {
        var query = Step("a", "sql", """{"query":"UPDATE todos SET status = 'done'","description":"Mark the first step done"}""");
        query.PlanSnapshot = """{"todos":"- [x] Read the hub\n- [ ] Fix the race"}""";
        var skill = Step("b", "skill", """{"skill":"code-reviewer-pro"}""");
        skill.ToolSkillName = "Code Reviewer Pro";
        List<ChatMessage> messages = [User("Fix it."), query, Thought("Now the review."), skill];

        var shown = Read(Desktop(messages, isWorking: true), opened: true);
        Assert.Contains(shown, line => line.Contains("Read the hub done, Fix the race current", StringComparison.Ordinal));
        Assert.Contains(shown, line => line.Contains("Code Reviewer Pro", StringComparison.Ordinal));
        using var phone = Phone(messages, isWorking: true);
        AssertSame(shown, Read(phone.DisplayItems, opened: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AgentsAtWorkTogetherAreTheLinesTheDesktopShows(bool isWorking)
    {
        List<ChatMessage> messages =
        [
            User("Review it."),
            Step("a", "task", """{"description":"Look for races","prompt":"List them.","agent_type":"explore"}""", output: "Two."),
            Step("b", "task", """{"description":"Check the docs","prompt":"Read them.","agent_type":"code-review"}""", "Failed", "It ran out of time."),
            Step("c", "task", """{"description":"Run the tests","prompt":"All of them.","agent_type":"general-purpose"}""", isWorking ? "InProgress" : "Completed")
        ];
        if (!isWorking)
            messages.Add(Said("There are two."));

        var shown = Read(Desktop(messages, isWorking), opened: true);
        Assert.Equal(3, shown.Count(line => line.Contains("agent | ", StringComparison.Ordinal)));
        using var phone = Phone(messages, isWorking);
        AssertSame(shown, Read(phone.DisplayItems, opened: true));
        // They are listed while they work in another desktop's window too. A phone leaves that to a tap.
        using var window = Window(messages, isWorking);
        AssertSame(Opened(Desktop(messages, isWorking)), Opened(window.DisplayItems));
        Assert.Equal(["agents"], Opened(phone.DisplayItems));
    }

    /// <summary>
    /// What an agent was asked and what it answered travels when its line is opened, and not before. Its answer is its last
    /// finished message, or what it had written when it was cut short.
    /// </summary>
    [Theory]
    [InlineData("""[{"k":"a","c":"Reading the hub."},{"k":"a","c":"Two races found."},{"k":"r","c":"Done."}]""", "")]
    [InlineData("""[{"k":"a","c":"Reading the hub."}]""", "Two races found.")]
    public void AnAgentsLineOpensOntoItsTaskAndItsAnswer(string finished, string unfinished)
    {
        var run = Step("agent", "task", $$"""
            {"description":"Look for races","prompt":"Read the hub and list races.","agent_type":"explore","model":"gpt-6-luna",
             "transcript":"{{unfinished}}","entries":{{finished}}}
            """);
        var inner = Step("inner", "view", """{"path":"hub.cs"}""");
        inner.ParentToolCallId = "agent";
        List<ChatMessage> messages = [User("Review it."), run, inner, Said("There are two.")];
        AssertSame(Read(Desktop(messages, isWorking: false), opened: true), Read(Phone(messages, isWorking: false).DisplayItems, opened: true));

        var card = Assert.Single(Sent(messages, isWorking: false).Items.SelectMany(item => item.Cards ?? []));
        var line = JsonSerializer.Serialize(card, RemoteJsonContext.Default.RemoteWorkCard);
        Assert.DoesNotContain("Read the hub", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Two races", line, StringComparison.Ordinal);
        var whole = Assert.Single(new RemoteWorkCards(_store).BuildDetails(
            Guid.Empty, messages, card.Id, Assert.Single(card.Agents!).Id, isWorking: false, null)!.Steps!);
        Assert.Equal(("Read the hub and list races.", "Two races found."), (whole.Parameters, whole.Result));
        // It says how its line stands, which a phone may hold from before it ended, and what only its own page shows.
        Assert.Equal((card.Agents![0].StatusText, card.Agents[0].Name), (whole.Agent!.StatusText, whole.Agent.Name));
        Assert.Equal((null, null), (card.Agents[0].Model, card.Agents[0].Facts));
        Assert.Equal("GPT 6 Luna", whole.Agent.Model);
        Assert.StartsWith("1 step · Started ", whole.Agent.Facts);
    }

    /// <summary>
    /// What goes with the messages of a chat: what a message answers, brings and asks for, the skills Lumi used (each
    /// shown once), the chat tools it ran, and the pages an answer came from.
    /// </summary>
    [Fact]
    public void MessagesCarryWhatTheDesktopShowsWithThem()
    {
        var file = Path.Combine(Path.GetTempPath(), $"lumi-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, new string('x', 2_048));
        try
        {
            SkillReference Skill(string name) => new() { Name = name, Description = $"What {name} does" };
            var ask = User("Compare these.");
            ask.Attachments = [file, Path.Combine(Path.GetTempPath(), "gone.pdf")];
            ask.ActiveSkills = [Skill("Web Researcher")];
            ask.ReferencedChats = [new() { ChatId = Guid.NewGuid(), Title = "Last week's plan" }, new() { ChatId = Guid.NewGuid(), Title = "" }];
            ask.RunOptions = ChatRunOptions.Autopilot | ChatRunOptions.Parallel;
            var chat = Step("a", "manage_chats", """{"action":"create","title":"Read the docs"}""");
            (chat.LinkedChatId, chat.LinkedChatTitle) = (Guid.NewGuid(), "Read the docs");
            _store.Data.Skills.AddRange([new() { Name = "Code Reviewer Pro", Description = "Reviews" }, new() { Name = "Web Researcher", Description = "Searches" }]);
            var loaded = Step("b", "fetch_skill", """{"name":"Code Reviewer Pro"}""");
            var loadedAgain = Step("c", "fetch_skill", """{"name":"Web Researcher"}""");
            var answer = Said("They match.");
            answer.ActiveSkills = [Skill("Web Researcher"), Skill("Code Reviewer Pro"), Skill("Debug Expert")];
            answer.Sources = [new() { Title = "The docs", Url = "https://docs.example.com/a" }, new() { Title = "", Url = "https://www.example.org/b" }];
            var reply = User("And this?");
            reply.ReplyTo = new() { MessageId = answer.Id, Quote = "They **match**.", Author = "Lumi" };
            reply.Comments = [new() { MessageId = answer.Id, Quote = "match", Text = "Which ones?" }, new() { MessageId = answer.Id, Quote = "They" }];
            reply.ActiveSkills = [Skill("Debug Expert")];
            var failed = new ChatMessage { Role = "error", Content = "The connection was lost." };
            List<ChatMessage> messages = [ask, Thought("Both."), chat, loaded, loadedAgain, answer, reply, failed];

            var shown = Read(Desktop(messages, isWorking: false), opened: true);
            Assert.DoesNotContain("chat | Read the docs", shown);
            foreach (var part in new[] { "2.0 KB", "Last week's plan", "Orchestrating chats", "reply | Lumi | They match.", "comment | match | Which ones?", "source | docs.example.com" })
                Assert.Contains(shown, line => line.Contains(part, StringComparison.Ordinal));
            foreach (var skill in new[] { "Web Researcher", "Code Reviewer Pro", "Debug Expert" })
                Assert.Single(shown, line => line.Contains($"skill | {skill}", StringComparison.Ordinal));
            var phone = Exchanges(messages);
            AssertSame(shown, Read(phone.SelectMany(turn => turn.DisplayItems), opened: true));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>What a job's wake says is read from the same text on both sides: why it ran, what came of it and what it printed.</summary>
    [Fact]
    public void AJobsWakeSaysWhatTheDesktopSaysOfIt()
    {
        ChatMessage Wake(string name, string context) => At1(new()
        {
            Role = "user", Author = $"Lumi Job - {name}",
            Content = ChatViewModel.BuildBackgroundJobPrompt(new BackgroundJob { Name = name, Prompt = $"Do {name}." }, context)
        });
        List<ChatMessage> messages =
        [
            Wake("Report", $"{BackgroundJobService.ScheduledRunContextPrefix}{At:yyyy-MM-dd HH:mm:ss zzz}."), Said("All quiet."),
            Wake("Watcher", BackgroundJobService.ParseScriptOutput("Checking…", "error: no answer", 1, "PowerShell", At, At.AddMinutes(2)).Context), Said("I'll try again."),
            Wake("Follow", BackgroundJobService.BuildChatEventTriggerContext(new ChatLifecycleEvent(Guid.NewGuid(), "Docs", ChatLifecycleEventTypes.Idle, At))), Said("Docs is done.")
        ];

        var shown = Read(Desktop(messages, isWorking: false), opened: true);
        foreach (var part in new[] { "Report | Scheduled run", "Wake script failed with exit code 1 | ran 2m | error: no answer", "Follow | “Docs” finished" })
            Assert.Contains(shown, line => line.Contains(part, StringComparison.Ordinal));
        AssertSame(shown, Read(Exchanges(messages).SelectMany(turn => turn.DisplayItems), opened: true));
    }

    /// <summary>My Lumi's chat is a messaging app's on both: the same bubbles, cards and quiet lines.</summary>
    [Fact]
    public void MyLumisChatReadsTheSame()
    {
        var work = new Chat { Title = "Parser speed-up", IsRunning = true };
        var chat = new Chat { Title = "Pixel", IsCompanion = true };
        var question = User("Morning! Anything I should know?");
        chat.Messages.AddRange(
        [
            question,
            Said("Your release build is green."),
            User("Start on the parser."),
            User("And keep the notes short."),
            Step("c1", "manage_chats", """{"action":"create","title":"Parser"}"""),
            Said("On it."),
            Said("```chart\n{\"type\":\"bar\"}\n```"),
            User("Nice, thanks!"),
            Said("Two things left."),
            User(ChatViewModel.BuildBackgroundJobPrompt(new BackgroundJob { Name = "Water", Prompt = "Remind me to drink." },
                $"{BackgroundJobService.ScheduledRunContextPrefix}2026-12-01 12:20:00 +00:00.")),
            Said("Time for a glass of water 💧"),
            User("The notes are ready."),
            Said("The release notes are ready.")
        ]);
        chat.Messages[1].Reaction = "❤️";
        chat.Messages[3].EditedAt = At.AddMinutes(1);
        (chat.Messages[4].LinkedChatId, chat.Messages[4].LinkedChatTitle) = (work.Id, "Parser");
        chat.Messages[7].ReplyTo = new MessageReply { MessageId = question.Id, Quote = "Morning!", Author = "Lumi" };
        chat.Messages[9].Author = "Lumi Job - Water";
        chat.Messages[11].Author = RemoteChatSender.AuthorFor("Release notes");
        // Hours after the exchange before it, so the time stands over it.
        foreach (var message in chat.Messages.Skip(9))
            message.Timestamp = message.Timestamp.AddHours(2);
        var store = new DataStore(new AppData { Chats = [work, chat] });

        var builder = new TranscriptBuilder(store, _ => { }, (_, _) => { }, _ => { }, (_, _) => Task.CompletedTask, () => null) { IsCompanionChat = true };
        var desktop = builder.Rebuild(chat.Messages.Select(message => new ChatMessageViewModel(message))).SelectMany(turn => turn.Items).SelectMany(Companion).ToList();
        Assert.Contains("chat | Parser speed-up | Working", desktop);

        var phone = new MobileChatViewModel(new Nothing());
        phone.Reset(chat.Id, chat.Title);
        var sent = RemoteProjector.BuildTranscript(chat, Copies(chat.Messages), new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: true, showToolCalls: true, revision: 1, compact: true, workCards: new RemoteWorkCards(store));
        RemoteProjector.ShowLinkedChat(Assert.Single(RemoteProjector.LinkedChatCards(sent)), work);
        phone.ApplyTranscript(sent);
        AssertSame(desktop, phone.Turns.SelectMany(turn => turn.Items).SelectMany(Companion).ToList());

        static IEnumerable<string> Companion(object item)
        {
            if (item is ICompanionItem { HasTimeHeader: true } row)
                yield return $"at | {row.TimeHeader}";
            yield return item switch
            {
                ICompanionBubble bubble => $"{(bubble.IsOutgoing ? "you" : "lumi")} | {bubble.Text} | tucked={bubble.IsContinuation} media={bubble.IsMedia}"
                    + $" | {(bubble.QuoteText is { } quote ? $"{bubble.QuoteAuthor}: {quote}" : "")} | {bubble.Reaction} | {bubble.Receipt} | {bubble.Delivery}",
                ICompanionChatCard card => $"chat | {card.LinkedChat?.Title ?? card.FallbackTitle} | {card.LinkedChat?.ListState}",
                ICompanionEvent line => $"woke | {line.Text} | chat={line.IsChatEvent}",
                _ => $"unread {item.GetType().Name}"
            };
        }
    }

    private sealed class Nothing : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) => Task.FromResult(new RemoteCommandResult());
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) => throw new NotSupportedException();
    }

    /// <summary>Trying again belongs to the end of a chat that isn't at work, for a failure that may pass.</summary>
    [Fact]
    public void OnlyTheErrorAChatEndedOnOffersToTryAgain()
    {
        ChatMessage Error(SessionFailureDisposition disposition) => new() { Role = "error", Content = "Failed.", FailureDisposition = disposition };
        bool[] Offered(bool isWorking, params ChatMessage[] messages) =>
            [.. Project([.. messages], isWorking).Turns.SelectMany(turn => turn.Items).Where(item => item.Kind == RemoteProtocol.ItemKinds.Error).Select(item => item.CanRetry)];

        Assert.Equal([true], Offered(false, User("Go"), Error(SessionFailureDisposition.RetrySameSession)));
        Assert.Equal([false], Offered(true, User("Go"), Error(SessionFailureDisposition.RetrySameSession)));
        Assert.Equal([false], Offered(false, User("Go"), Error(SessionFailureDisposition.Fatal)));
        Assert.Equal([false, true], Offered(false, User("Go"), Error(SessionFailureDisposition.RetrySameSession), User("Again"), Error(SessionFailureDisposition.RetrySameSession)));
        Assert.Equal([false], Offered(false, User("Go"), Error(SessionFailureDisposition.RetrySameSession), Said("Done")));
    }

    [Fact]
    public async Task EveryDiffIsTheOneTheDesktopDraws()
    {
        const string view = """E:\\Git\\Lumi\\src\\Lumi\\Views\\ChatView.axaml""";
        List<ChatMessage> messages =
        [
            User("Rename the card and write it down."),
            Step("a", "edit", $$"""{"path":"{{view}}","old_str":"<Grid>\n  <Old />\n</Grid>","new_str":"<Grid>\n  <New />\n  <More />\n</Grid>"}"""),
            Step("b", "view", """{"path":"README.md"}"""),
            Step("c", "create", """{"path":"E:\\Git\\Lumi\\docs\\notes.md","file_text":"# Notes\n\nThe card is called New."}"""),
            Step("d", "edit", $$"""{"path":"{{view}}","old_str":"Width=\"1\"","new_str":"Width=\"2\""}"""),
            Step("e", "apply_patch", """{"input":"*** Begin Patch\n*** Update File: src/a.cs\n@@\n-one\n+two\n*** Add File: src/b.cs\n+new\n*** Delete File: src/c.cs\n*** End Patch"}"""),
            Step("f", "edit", $$"""{"path":"{{view}}","old_str":"x","new_str":"y"}""", "Failed", "No match"),
            Said("Renamed."),
            User("And the title."),
            Step("g", "edit", """{"path":"docs/notes.md","old_str":"# Notes","new_str":"# The card"}"""),
            Said("Done."),
        ];

        // Opens each diff there is to open and draws what it shows.
        FileChangeItem? opened = null;
        var desktop = Builder(item => opened = item).Rebuild(messages.Select(message => new ChatMessageViewModel(message)))
            .SelectMany(turn => turn.Items).SelectMany(DiffCommands).Select(command =>
            {
                command.Execute(null);
                return Draw(opened!.FileName, opened.ActionLabel, UnifiedDiffBuilder.BuildFromEdits(opened.ReadEdits(), opened.IsCreate));
            }).ToList();

        var phone = new List<string>();
        foreach (var turn in Exchanges(messages))
        {
            foreach (var command in turn.DisplayItems.SelectMany(DiffCommands))
            {
                command.Execute(null);
                var diff = await _openedDiff!;
                Assert.False(diff.IsTruncated);
                phone.Add(Draw(Path.GetFileName(diff.Path), diff.Operation, UnifiedDiffBuilder.BuildFromUnifiedDiff(diff.UnifiedDiff)));
            }
            turn.Dispose();
        }

        Assert.Contains(desktop, drawn => drawn.StartsWith("ChatView.axaml | Modified | +3 | -2\nEdit 1\n", StringComparison.Ordinal));
        // A phone also says of a deleted file that it is.
        Assert.Contains(phone, drawn => drawn.StartsWith("c.cs | Deleted", StringComparison.Ordinal));
        AssertSame(desktop, phone.Select(drawn => drawn.Replace("| Deleted |", "| Modified |")).ToList());
    }

    [Fact]
    public async Task AFileMadeSomeOtherWayShowsWhatIsInItAndAnotherSaysItsChangesAreUnknown()
    {
        var folder = Directory.CreateTempSubdirectory("lumi-diff-");
        try
        {
            var made = Path.Combine(folder.FullName, "report.txt");
            await File.WriteAllTextAsync(made, "First\nSecond");
            List<ChatMessage> messages =
            [
                User("Write the report."),
                Changed(made, "create"),
                Changed(Path.Combine(folder.FullName, "gone.txt"), "create"),
                Changed(Path.Combine(folder.FullName, "log.txt"), "modify"),
                Step("a", "edit", """{"path":"notes.md","old_str":"a","new_str":"b"}"""),
                Said("Done."),
            ];

            var files = Sent(messages, isWorking: false);
            // What Lumi edited itself comes first, as on the desktop.
            Assert.Equal(["notes.md", "report.txt", "gone.txt", "log.txt"], files.FileChanges!.Select(file => file.FileName));
            async Task<RemoteFileDiff> Diff(int place) => (await new RemoteWorkCards(_store).BuildDiffAsync(
                Guid.Empty, messages, files.FileChangesId!, stepId: null, place, isWorking: false, folder.FullName, default))!.Diff!;

            var report = await Diff(1);
            Assert.Equal(("report.txt", "Created"), (report.Path, report.Operation));
            Assert.Equal(["First", "Second"], Assert.Single(UnifiedDiffBuilder.BuildFromUnifiedDiff(report.UnifiedDiff).Hunks).Lines.Select(line => line.Text));
            Assert.Equal(InteractiveLabels.Current["diffNoVisibleChanges"], (await Diff(2)).UnifiedDiff);
            Assert.Equal(InteractiveLabels.Current["diffNotCaptured"], (await Diff(3)).UnifiedDiff);
            Assert.Null(await new RemoteWorkCards(_store).BuildDiffAsync(
                Guid.Empty, messages, files.FileChangesId!, stepId: null, place: 4, isWorking: false, folder.FullName, default));
        }
        finally
        {
            folder.Delete(recursive: true);
        }

        ChatMessage Changed(string path, string operation) => Step(path, ToolDisplayHelper.WorkspaceFileChangedToolName,
            JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = path, ["operation"] = operation }));
    }

    [Fact]
    public async Task ALongDiffSendsItsBeginning()
    {
        var text = string.Join("\\n", Enumerable.Range(1, RemoteProtocol.GitDiffLineLimit + 500));
        List<ChatMessage> messages =
        [
            User("Write numbers."),
            Step("a", "create", $$"""{"path":"numbers.txt","file_text":"{{text}}"}"""),
            Step("b", "create", $$"""{"path":"line.txt","file_text":"{{new string('x', RemoteProtocol.GitDiffCharacterLimit + 10)}}"}"""),
            Said("Done."),
        ];
        var files = Sent(messages, isWorking: false);
        async Task<RemoteFileDiff> Diff(int place) => (await new RemoteWorkCards(_store).BuildDiffAsync(
            Guid.Empty, messages, files.FileChangesId!, stepId: null, place, isWorking: false, null, default))!.Diff!;

        var numbers = await Diff(0);
        Assert.True(numbers.IsTruncated);
        var lines = Assert.Single(UnifiedDiffBuilder.BuildFromUnifiedDiff(numbers.UnifiedDiff).Hunks).Lines;
        Assert.Equal((RemoteProtocol.GitDiffLineLimit - 1, "1999"), (lines.Count, lines[^1].Text));
        var line = await Diff(1);
        Assert.Equal((true, RemoteProtocol.GitDiffCharacterLimit), (line.IsTruncated, line.UnifiedDiff.Length));
    }

    [Fact]
    public void ALongStepComesWithItsBeginningAndIsReadWholeOnItsOwn()
    {
        var output = string.Join('\n', Enumerable.Range(0, 3_000).Select(line => $"line {line}"));
        List<ChatMessage> messages =
        [
            User("Go"),
            Step("a", "lumi_fetch", """{"url":"https://example.com"}""", "Failed", new string('x', 3_000)),
            Step("b", "powershell", """{"command":"dotnet build"}""", output: output),
            Said("Done")
        ];
        var cards = new RemoteWorkCards(_store);
        var card = Assert.Single(Sent(messages, isWorking: false).Items.SelectMany(item => item.Cards ?? []));
        Assert.Null(card.Steps);

        var listed = cards.BuildDetails(Guid.Empty, messages, card.Id, stepId: null, isWorking: false, null)!.Steps!;
        Assert.All(listed, step => Assert.True(step.HasMore));
        Assert.Equal(RemoteProtocol.WorkStepListedTextLimit, listed[0].Result!.Length);
        Assert.Null(listed[1].Output);

        var whole = Assert.Single(cards.BuildDetails(Guid.Empty, messages, card.Id, listed[1].Id, isWorking: false, null)!.Steps!);
        Assert.False(whole.HasMore);
        // A console shows how a command ended.
        Assert.EndsWith("line 2999", whole.Output);
        Assert.InRange(whole.Output!.Length, RemoteProtocol.WorkConsoleTextLimit - 1, RemoteProtocol.WorkConsoleTextLimit + 1);
        Assert.Null(cards.BuildDetails(Guid.Empty, messages, "gone", stepId: null, isWorking: false, null));
        Assert.Null(cards.BuildDetails(Guid.Empty, messages, card.Id, "gone", isWorking: false, null));

        // On its own it says as little of what it holds until it is opened.
        messages.RemoveAt(1);
        var alone = Assert.Single(Sent(messages, isWorking: false).Items.SelectMany(item => item.Cards ?? []));
        Assert.Equal((RemoteProtocol.WorkCardKinds.Step, null), (alone.Kind, alone.Steps));
    }

    [Fact]
    public void ACardsVersionMovesWithItsStepsAndTheLongestRunIsListedWhole()
    {
        List<ChatMessage> messages = [User("Go"), Step("a", "view", "{}"), Step("b", "powershell", """{"command":"dotnet test"}""", "InProgress")];
        long Version() => Assert.Single(Project(messages, isWorking: true).Turns[0].Items.SelectMany(item => item.Cards ?? [])).DetailVersion;
        var first = Version();
        Assert.NotEqual(0, first);
        Assert.Equal(first, Version());
        // The first words of a running command make it something to open. The rest are streamed to who has it open.
        messages[2].ToolOutput = "Passed 12";
        var second = Version();
        Assert.NotEqual(first, second);
        messages[2].ToolOutput = "Passed 12\nPassed 13";
        Assert.Equal(second, Version());
        messages[2].ToolStatus = "Completed";
        Assert.NotEqual(second, Version());
        // Nor do they count while it goes on in the background, only that it does.
        long InBackground() => Assert.Single(Project(messages, isWorking: true, new HashSet<string> { "b" }).Turns[0].Items.SelectMany(item => item.Cards ?? [])).DetailVersion;
        var left = InBackground();
        Assert.NotEqual(left, Version());
        messages[2].ToolOutput += "\nPassed 14";
        Assert.Equal(left, InBackground());
        // A card left open when its turn ends has nothing new to read.
        var ended = Version();
        Assert.Equal(ended, Assert.Single(Sent(messages, isWorking: false).Items.SelectMany(item => item.Cards ?? [])).DetailVersion);

        List<ChatMessage> run = [User("Go")];
        for (var index = 0; index < 100; index++)
            run.AddRange([Thought($"Thought {index}"), Step($"s{index}", "view", """{"path":"a.cs"}""")]);
        run.Add(Said("Done"));
        Assert.Equal(200, Assert.Single(Folded(run)).Cards!.Count);
    }

    // ── Both apps' items ────────────────────────────────────────────────────

    private TranscriptBuilder Builder(Action<FileChangeItem>? showDiff = null) =>
        new(_store, showDiff ?? (_ => { }), (_, _) => { }, _ => { }, (_, _) => Task.CompletedTask, () => null);

    private IEnumerable<object> Desktop(List<ChatMessage> messages, bool isWorking)
    {
        var builder = Builder();
        if (!isWorking)
            return builder.Rebuild(messages.Select(message => new ChatMessageViewModel(message))).SelectMany(turn => turn.Items);

        // A window that watches Lumi work.
        var turns = new ObservableCollection<TranscriptTurn>();
        builder.SetLiveTarget(turns);
        foreach (var message in messages)
        {
            // Every step is seen starting before it ends.
            var status = message.ToolStatus;
            message.ToolStatus = status is null ? null : "InProgress";
            var row = new ChatMessageViewModel(message);
            builder.ProcessMessageToTranscript(row);
            message.ToolStatus = status;
            row.NotifyToolStatusChanged();
        }

        return turns.SelectMany(turn => turn.Items);
    }

    /// <summary>The turn as a phone holds it, from what travels, reading what its cards hold from the PC.</summary>
    private TranscriptTurnViewModel Phone(List<ChatMessage> messages, bool isWorking) => Remote(messages, isWorking, opensLikePc: false);

    /// <summary>The same in another desktop's window, which opens what the PC's own transcript does.</summary>
    private TranscriptTurnViewModel Window(List<ChatMessage> messages, bool isWorking, IReadOnlySet<string>? running = null) =>
        Remote(messages, isWorking, opensLikePc: true, running);

    private TranscriptTurnViewModel Remote(List<ChatMessage> messages, bool isWorking, bool opensLikePc, IReadOnlySet<string>? running = null)
    {
        var remote = new TranscriptTurnViewModel("turn-0", Reader(messages, isWorking, opensLikePc, running));
        if (messages.Count > 0)
            remote.Apply(Sent(messages, isWorking, running));
        return remote;
    }

    private WorkSource Reader(List<ChatMessage> messages, bool isWorking, bool opensLikePc = false, IReadOnlySet<string>? running = null)
    {
        var cards = new RemoteWorkCards(_store);
        return new WorkSource(
            (cardId, stepId) => Task.FromResult(Travel(cards.BuildDetails(Guid.Empty, Copies(messages), cardId, stepId, isWorking, running))),
            OpensLikePc: opensLikePc)
        {
            OpenDiff = diff => _openedDiff = ReadAsync(diff),
        };

        async Task<RemoteFileDiff> ReadAsync(FileDiffSource diff) => Travel(await cards.BuildDiffAsync(
            Guid.Empty, Copies(messages), diff.CardId, diff.StepId, diff.Place, isWorking, @"E:\Git\Lumi", default))!.Diff!;
    }

    /// <summary>What a phone reads for the diff it opened last.</summary>
    private Task<RemoteFileDiff>? _openedDiff;

    /// <summary>Everything that offers a diff, once it is open.</summary>
    private static IEnumerable<ICommand> DiffCommands(object item)
    {
        switch (item)
        {
            case IWorkSummary fold:
                fold.IsExpanded = true;
                return fold.InnerItems.Cast<object>().ToList().SelectMany(DiffCommands);
            case IToolGroup group:
                group.IsExpanded = true;
                return group.ToolCalls.Cast<object>().ToList().SelectMany(DiffCommands);
            case ISingleTool { HasDiff: true } step:
                return [step.ShowDiffCommand!];
            case IToolCall { HasDiff: true } step:
                return [step.ShowDiffCommand!];
            case IFileChanges files:
                return files.FileChanges.Cast<IFileChange>().Select(file => file.ShowDiffCommand!);
            default:
                return [];
        }
    }

    private static string Draw(string file, string action, DiffDocument diff) => string.Join('\n',
    [
        $"{file} | {action} | +{diff.AddedLineCount} | -{diff.RemovedLineCount}",
        .. diff.Hunks.Count == 0 ? [diff.EmptyStateText] : diff.Hunks.SelectMany(hunk =>
            hunk.Lines.Select(line => $"{line.Kind} {line.OldLineNumber} {line.NewLineNumber} {line.Text}").Prepend(hunk.Header))
    ]);

    /// <summary>A finished chat of any length as a phone holds it. The PC reads a card from its own exchange.</summary>
    private List<TranscriptTurnViewModel> Exchanges(List<ChatMessage> messages)
    {
        var sent = JsonSerializer.Serialize(Project(messages, isWorking: false), RemoteJsonContext.Default.RemoteTranscript);
        var starts = messages.Index().Where(static message => message.Item.Role == "user").Select(static message => message.Index).Append(messages.Count).ToList();
        return JsonSerializer.Deserialize(sent, RemoteJsonContext.Default.RemoteTranscript)!.Turns.Select((turn, index) =>
        {
            var held = new TranscriptTurnViewModel(turn.Id, Reader(messages[starts[index]..starts[index + 1]], isWorking: false));
            held.Apply(turn);
            return held;
        }).ToList();
    }

    /// <summary>The turn as it travels.</summary>
    private RemoteTranscriptTurn Sent(List<ChatMessage> messages, bool isWorking, IReadOnlySet<string>? running = null)
    {
        var sent = JsonSerializer.Serialize(Project(messages, isWorking, running), RemoteJsonContext.Default.RemoteTranscript);
        return Assert.Single(JsonSerializer.Deserialize(sent, RemoteJsonContext.Default.RemoteTranscript)!.Turns);
    }

    private static RemoteActivityDetails? Travel(RemoteActivityDetails? details) => details is null ? null
        : JsonSerializer.Deserialize(JsonSerializer.Serialize(details, RemoteJsonContext.Default.RemoteActivityDetails), RemoteJsonContext.Default.RemoteActivityDetails);

    /// <summary>The rows behind the only line of a finished turn.</summary>
    private List<RemoteTranscriptItem> Folded(List<ChatMessage> messages)
    {
        var fold = Assert.Single(Sent(messages, isWorking: false).Items.SelectMany(item => item.Cards ?? []));
        return new RemoteWorkCards(_store).BuildDetails(Guid.Empty, messages, fold.Id, stepId: null, isWorking: false, null)!.Rows!;
    }

    /// <summary>The rows as a phone lists them, each card on its own.</summary>
    private static IEnumerable<string> RowIds(IEnumerable<RemoteTranscriptItem> rows) => rows.SelectMany(row => row.Cards?.Select(card => card.Id) ?? [row.Id]);

    /// <summary>What stands open without anyone having opened it.</summary>
    private static List<string> Opened(IEnumerable<object> items) => items.SelectMany(item => item switch
    {
        IReasoning thought => [thought.IsExpanded ? "thought open" : "thought"],
        IToolGroup { IsSingleTool: true, SingleTool: ITerminalStep command } => [command.IsExpanded ? "command open" : "command"],
        IToolGroup group => [group.IsExpanded ? "group open" : "group", .. group.IsExpanded
            ? group.ToolCalls.OfType<ITerminalStep>().Select(command => command.IsExpanded ? "command open" : "command") : []],
        IAgentGroup agents => [agents.IsExpanded ? "agents open" : "agents"],
        IWorkSummary fold => [fold.IsExpanded ? "fold open" : "fold"],
        _ => Array.Empty<string>()
    }).ToList();

    // The PC projects copies of a live chat's messages.
    private static List<ChatMessage> Copies(IEnumerable<ChatMessage> messages) => messages.Select(LumiRemoteServer.CloneMessageForRemote).ToList();

    private RemoteTranscript Project(List<ChatMessage> messages, bool isWorking, IReadOnlySet<string>? running = null) => RemoteProjector.BuildTranscript(
        new Chat(), Copies(messages), new RemoteChatStatus { IsBusy = isWorking }, showReasoning: true, showToolCalls: true,
        revision: 1, compact: true, workingDirectory: @"E:\Git\Lumi", runningBackgroundToolCallIds: running, workCards: new RemoteWorkCards(_store));

    // ── What a template would show of them ──────────────────────────────────

    private static void AssertSame(List<string> desktop, List<string> phone) =>
        Assert.Equal(string.Join('\n', desktop), string.Join('\n', phone));

    /// <param name="opened">Opens or closes everything first. Null leaves a window that is watching as it is.</param>
    private static List<string> Read(IEnumerable<object> items, bool? opened) => items.SelectMany(item => Read(item, opened)).ToList();

    private static IEnumerable<string> Read(object item, bool? opened)
    {
        switch (item)
        {
            case IReasoning thought:
                if (opened is { } openThought)
                    thought.IsExpanded = openThought;
                // The desktop opens a thought while it is written, which hides its line. A phone isn't sent every word.
                yield return $"thought | {(thought.IsActive ? "" : thought.Summary)} | {(opened == true ? thought.Content : "")} | {Active(thought.IsActive)}";
                break;

            case IToolGroup { IsSingleTool: true } lone:
                yield return $"at work | {Row(lone.SingleTool!, opened)} | {Active(lone.IsActive)}";
                break;

            case IToolGroup group:
                if (opened is { } openGroup)
                    group.IsExpanded = openGroup;
                yield return $"group | {group.Label} | {group.Meta} | {group.IconKey} | {Failed(group.HasFailures)} | {Active(group.IsActive)} | {group.ProgressValue:0.#}";
                foreach (var step in group.ActivityPreview.Cast<IActivityPreview>())
                    yield return step.HasSteps
                        ? $"  now | plan | {Plan(step.Steps)}"
                        : $"  now | {step.Label} | {step.Detail} | {step.IconKey} | {step.IsCommand} | {step.RunningSince:O}";
                if (group.AdditionalActivityLabel is { } more)
                    yield return $"  now | {more}";
                foreach (var step in opened == true ? group.ToolCalls.Cast<object>() : [])
                    yield return $"  {Row(step, opened)}";
                break;

            // On a phone the line of an agent on its own is on a card.
            case AgentCardViewModel { Run: { } run }:
                yield return Agent(run);
                break;

            case IAgentRun run:
                yield return Agent(run);
                break;

            case IAgentGroup agents:
                yield return $"agents | {agents.HeaderLabel} | {agents.Meta} | {Failed(agents.HasFailed)} | {Active(agents.IsActive)} | {agents.ProgressValue:0.#}";
                foreach (var run in agents.Subagents.Cast<IAgentRun>())
                    yield return $"  {Agent(run)}";
                break;

            case IChipRow row:
                yield return Chip(row.Chip);
                break;

            case ISingleTool step:
                if (opened is { } openStep)
                    step.IsExpanded = openStep;
                yield return $"step | {step.Label} | {step.Meta} | {step.IconKey} | {Failed(step.HasError)} | {Active(step.IsActive)}";
                if (opened == true)
                    yield return $"  {step.InputParameters} | {step.ResultText} | {step.TerminalCommand} | {step.TerminalOutput} | {step.IsTerminal} | {step.HasDetails} | {Plan(step.Plan?.Steps)}";
                break;

            case IWorkSummary fold:
                yield return $"fold | {fold.Label} | {Failed(fold.HasFailures)}{(opened is null && fold.IsExpanded ? " | open" : "")}";
                if (opened is not null || fold is WorkSummaryItemViewModel)
                    fold.IsExpanded = true;
                foreach (var line in Read(fold.InnerItems.Cast<object>(), opened))
                    yield return $"  {line}";
                break;

            case IFileChanges files:
                yield return $"files | {files.Label} | {files.TotalStatsAdded} | {files.TotalStatsRemoved} | {files.HasTotalRemovals}";
                foreach (var file in files.FileChanges.Cast<IFileChange>())
                    yield return $"  {file.FileName} | {file.IconKey} | {file.StatsAdded} | {(file.HasRemovals ? file.StatsRemoved : "")}";
                break;

            case AssistantMessageItem answer:
                foreach (var line in Answer(answer.Content, answer.DisplaySkills, answer.DisplayFileAttachments, answer.DisplaySourcesSection))
                    yield return line;
                break;

            case AssistantItemViewModel answer:
                foreach (var line in Answer(answer.Text, answer.Skills, answer.Files, answer.Sources))
                    yield return line;
                break;

            case IUserMessage said:
                yield return $"said | {said.Content} | {said.ExternalSender}";
                if (said.DisplayReply is { } reply)
                    yield return $"  reply | {reply.ReplyAuthor} | {reply.ReplyPreview}";
                foreach (var comment in said.DisplayComments?.Cast<ISentComment>() ?? [])
                    yield return $"  comment | {comment.QuotePreview} | {(comment.HasText ? comment.Text : "")}";
                foreach (var part in new[] { said.DisplayAttachments, said.DisplayReferencedChats, said.DisplaySkills, said.DisplayRunOptions })
                    foreach (var chip in part?.Cast<object>() ?? [])
                        yield return $"  {Chip(chip)}";
                break;

            case IErrorMessage error:
                yield return $"error | {error.Content}";
                break;

            case IJobWake wake:
                yield return $"wake | {wake.JobName} | {wake.ReasonText} | {wake.DurationText} | {wake.BodyText} | {Failed(wake.IsFailed)} | {wake.IsScheduled} | {wake.IsScript} | {wake.IsChatEvent} | {wake.IsStatusLine}";
                yield return $"  {wake.Instructions} | {wake.RunText} | {wake.DisplayOutput} | {wake.SourceChatTitle}";
                break;

            default:
                yield return $"unread {item.GetType().Name}";
                break;
        }
    }

    private static IEnumerable<string> Answer(string text, System.Collections.IEnumerable? skills, System.Collections.IEnumerable? files, AnswerSources? sources)
    {
        yield return $"answer | {text}";
        foreach (var chip in (skills?.Cast<object>() ?? []).Concat(files?.Cast<object>() ?? []))
            yield return $"  {Chip(chip)}";
        if (sources is not null)
            yield return $"  sources | {sources.Label} | {sources.Domains}";
        foreach (var source in sources?.Sources ?? [])
            yield return $"  source | {source.Domain} | {source.Title} | {source.Url} | {source.InitialLetter} | {source.AccentBrush}";
    }

    private static string Chip(object chip) => chip switch
    {
        IFileChip file => $"file | {file.FileName} | {file.FileSize} | {file.IsPreviewable}",
        ISkillChip skill => $"skill | {skill.Name} | {skill.Description}",
        IChatChip chat => $"chat | {chat.Title}",
        IRunOptionChip option => $"option | {option.Label} | {option.IconKey}",
        _ => $"unread {chip.GetType().Name}"
    };

    private static string Agent(IAgentRun run) =>
        $"agent | {run.DisplayName} | {run.Title} | {run.Initial} | {run.AccentIndex} | {run.Status} | {run.StatusText} | {(run.Status == StrataAiToolCallStatus.InProgress ? $"{run.StartedAt:O}" : run.DurationMs)}";

    private static string Row(object row, bool? opened)
    {
        switch (row)
        {
            case ITerminalStep command:
                if (opened is { } openCommand)
                    command.IsExpanded = openCommand;
                return $"command | {command.ToolName} | {command.Command} | {(opened == true ? command.Output : "")} | {command.Status} | {command.DurationMs} | {Since(command.Status, command.RunningSince)} | {command.IsRunningInBackground}";
            case IToolCall step:
                if (opened is { } openRow)
                    step.IsExpanded = openRow;
                return $"row | {step.ToolName} | {step.LiveDetail} | {step.IconKey} | {step.IsCompact} | {step.Status} | {step.DurationMs} | {Since(step.Status, step.RunningSince)} | {(opened == true ? $"{step.InputParameters} | {step.ResultText}" : "")}";
            case IPlan plan:
                return $"plan | {Plan(plan.Steps)}";
            default:
                return $"unread {row.GetType().Name}";
        }
    }

    private static string Plan(System.Collections.IEnumerable? steps) => string.Join(", ", (steps?.Cast<IPlanStep>() ?? [])
        .Select(step => $"{step.Title} {(step.IsDone ? "done" : step.IsCurrent ? "current" : step.IsFailed ? "failed" : step.IsBlocked ? "blocked" : "open")}"));

    // Only a step at work counts up from its start.
    private static string Since(StrataAiToolCallStatus status, DateTimeOffset? start) =>
        status == StrataAiToolCallStatus.InProgress ? $"{start:O}" : "";

    private static string Active(bool active) => active ? "active" : "";
    private static string Failed(bool failed) => failed ? "failures" : "";

    // ── A chat ──────────────────────────────────────────────────────────────

    private int _clock;

    private ChatMessage At1(ChatMessage message, double seconds = 1)
    {
        message.Timestamp = At.AddSeconds(_clock);
        _clock += (int)Math.Ceiling(seconds);
        return message;
    }

    private ChatMessage User(string text) => At1(new() { Role = "user", Content = text });
    private ChatMessage Said(string text, bool isProgress = false) => At1(new() { Role = "assistant", Content = text, IsProgress = isProgress });
    private ChatMessage Thought(string text) => At1(new() { Role = "reasoning", Content = text }, 2);

    private ChatMessage Step(string id, string tool, string json, string status = "Completed", string? output = null, double seconds = 1)
    {
        var step = At1(new()
        {
            Role = "tool", ToolCallId = id, ToolName = tool, Content = json, ToolStatus = status, ToolOutput = output,
            ToolDurationMs = status == "InProgress" ? null : seconds * 1000
        }, seconds);
        step.ToolStartedAt = step.Timestamp;
        return step;
    }

    private List<ChatMessage> FinishedWork() =>
    [
        User("Find why the build fails and fix it."),
        Thought("**Reading the output**\n\nI need the build output first, then `Lumi.csproj`."),
        Step("t1", "powershell", """{"command":"dotnet build src\\Lumi","description":"Build the desktop app"}""", output: "Build FAILED.\nerror CS0246", seconds: 41),
        Step("t2", "view", """{"path":"E:\\Git\\Lumi\\src\\Lumi\\Lumi.csproj"}""", output: "1. <Project>"),
        Step("t3", "grep", """{"pattern":"WorkCards","paths":"src"}""", output: "src/Lumi/App.axaml.cs", seconds: 2),
        Step("t4", "edit", """{"path":"E:\\Git\\Lumi\\src\\Lumi\\App.axaml.cs","old_str":"one\ntwo","new_str":"one\ntwo\nthree"}""", seconds: 3),
        Step("t5", "create", """{"path":"E:\\Git\\Lumi\\docs\\notes.md","file_text":"# Notes\n\nA line\nAnother"}""", seconds: 3),
        Thought("The reference is missing. I'll check the docs before touching the project."),
        Step("t6", "lumi_fetch", """{"url":"https://docs.avaloniaui.net/xaml"}""", "Failed", "The site did not answer in time.", 9),
        Said("The docs don't answer, so I'll go by the code.", isProgress: true),
        Step("t7", "update_todo", """{"todos":"- [x] Read the build output\n- [x] Fix the reference\n- [ ] Run the tests"}"""),
        Step("t8", "web_search", """{"query":"avalonia StyleInclude avares other assembly"}""", output: "Three results", seconds: 12),
        Step("t9", "powershell", """{"command":"dotnet test tests\\Lumi.Tests","description":"Run the transcript tests"}""", output: "Passed! - Failed: 0", seconds: 38),
        Said("Fixed: the project reference was missing.")
    ];
}