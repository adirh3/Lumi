using System.Collections.ObjectModel;
using System.Text.Json;
using Lumi.ChatUI;
using Lumi.Localization;
using Lumi.Mobile.ViewModels;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using StrataTheme.Controls;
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
        Add(Thought("Someone should check the other tests."));
        var agent = Add(Step("g", "task", """{"description":"Look for races","prompt":"List them.","agent_type":"explore"}""", "InProgress"));
        var inner = Step("h", "view", """{"path":"tests/Other.cs"}""", "InProgress");
        inner.ParentToolCallId = "g";
        Add(inner);
        Finish(inner);
        Finish(agent, "None.");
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
        }

        IEnumerable<RemoteWorkCard> Cards() => Project(messages, isWorking: true).Turns[0].Items.SelectMany(item => item.Cards ?? []);

        static ChatMessage Writing(ChatMessage message)
        {
            message.IsStreaming = true;
            return message;
        }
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

    [Fact]
    public void AnAgentsRunIsACardThatOpensOntoItsTaskAndItsAnswer()
    {
        var run = Step("agent", "task", """{"description":"Look for races","prompt":"Read the hub and list races.","agent_type":"explore"}""");
        run.ToolOutput = "Two races found.";
        var inner = Step("inner", "view", """{"path":"hub.cs"}""");
        inner.ParentToolCallId = "agent";
        List<ChatMessage> messages = [User("Review it."), run, inner, Said("There are two.")];
        using var phone = Phone(messages, isWorking: false);

        var card = Assert.Single(phone.Items.OfType<StepCardViewModel>());
        Assert.Equal((TranscriptIcons.Agent, false), (card.IconKey, card.IsActive));
        Assert.Contains("Look for races", card.Label);
        card.IsExpanded = true;
        Assert.Contains("Read the hub and list races.", card.InputParameters);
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
        var transcript = Project(messages, isWorking: false);
        // Folded away, a card says only what its line shows.
        var card = Assert.Single(transcript.Turns[0].Items.SelectMany(item => item.Cards ?? []));
        Assert.Null(card.Steps);
        Assert.Equal(0, card.DetailVersion);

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
    }

    [Fact]
    public void ACardsVersionMovesWithItsStepsAndTheLongestRunIsBounded()
    {
        List<ChatMessage> messages = [User("Go"), Step("a", "view", "{}"), Step("b", "powershell", """{"command":"dotnet test"}""", "InProgress")];
        long Version() => Assert.Single(Project(messages, isWorking: true).Turns[0].Items.SelectMany(item => item.Cards ?? [])).DetailVersion;
        var first = Version();
        Assert.NotEqual(0, first);
        Assert.Equal(first, Version());
        messages[2].ToolOutput = "Passed 12";
        var second = Version();
        Assert.NotEqual(first, second);
        messages[2].ToolStatus = "Completed";
        Assert.NotEqual(second, Version());

        List<ChatMessage> run = [User("Go")];
        for (var index = 0; index < RemoteProtocol.WorkCardCountLimit + 20; index++)
            run.AddRange([Thought($"Thought {index}"), Step($"s{index}", "view", """{"path":"a.cs"}""")]);
        run.Add(Said("Done"));
        var cards = Assert.Single(Project(run, isWorking: false).Turns[0].Items, item => item.Cards is not null).Cards!;
        Assert.Equal(RemoteProtocol.WorkCardCountLimit, cards.Count);
        Assert.Contains("more actions omitted", cards[0].Label);
    }

    // ── Both apps' items ────────────────────────────────────────────────────

    private TranscriptBuilder Builder() => new(_store, _ => { }, (_, _) => { }, _ => { }, (_, _) => Task.CompletedTask, () => null);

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
    private TranscriptTurnViewModel Phone(List<ChatMessage> messages, bool isWorking)
    {
        var sent = JsonSerializer.Serialize(Project(messages, isWorking), RemoteJsonContext.Default.RemoteTranscript);
        var turn = Assert.Single(JsonSerializer.Deserialize(sent, RemoteJsonContext.Default.RemoteTranscript)!.Turns);
        var cards = new RemoteWorkCards(_store);
        var phone = new TranscriptTurnViewModel(turn.Id, (cardId, stepId) =>
            Task.FromResult(cards.BuildDetails(Guid.Empty, Copies(messages), cardId, stepId, isWorking, null)));
        phone.Apply(turn);
        return phone;
    }

    // The PC projects copies of a live chat's messages.
    private static List<ChatMessage> Copies(IEnumerable<ChatMessage> messages) => messages.Select(LumiRemoteServer.CloneMessageForRemote).ToList();

    private RemoteTranscript Project(List<ChatMessage> messages, bool isWorking) => RemoteProjector.BuildTranscript(
        new Chat(), Copies(messages), new RemoteChatStatus { IsBusy = isWorking }, showReasoning: true, showToolCalls: true,
        revision: 1, compact: true, workingDirectory: @"E:\Git\Lumi", workCards: new RemoteWorkCards(_store));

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

            // An agent has a card of its own on the desktop, and is a step's chip on a phone.
            case SubagentToolCallItem agent:
                yield return $"agent | {agent.Title} | {Active(agent.IsActive)}";
                break;

            case ISingleTool { IconKey: TranscriptIcons.Agent } agent:
                yield return $"agent | {agent.Label} | {Active(agent.IsActive)}";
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
                yield return $"answer | {answer.Content}";
                break;

            case AssistantItemViewModel answer:
                yield return $"answer | {answer.Text}";
                break;

            case UserMessageItem or UserTurnItemViewModel:
                break;

            default:
                yield return $"unread {item.GetType().Name}";
                break;
        }
    }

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