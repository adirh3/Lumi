#if WINDOWS
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.Services.Sources;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using Xunit;
using ChatMessage = Lumi.Models.ChatMessage;
using static Lumi.Tests.SourceTests;

namespace Lumi.Tests;

/// <summary>Sources as a chat's agent and the job editor use them, against a scripted website.</summary>
[Collection("Headless UI")]
public sealed class SourceToolTests
{
    private sealed class Agent : IDisposable
    {
        internal Agent(params SourceConnection[] accounts)
        {
            Chat = new() { Title = "Support" };
            Store = new(new AppData
            {
                Chats = [Chat], Sources = [Tickets], SourceConnections = [.. accounts],
                Settings = new() { AutoSaveChats = false, EnableMemoryAutoSave = false }
            });
            Browser = new(call => Site(call));
            Jobs = new(Store, new ChatEventHub(), (_, _, _) => throw new InvalidOperationException("Nothing here may wake a chat."))
                { Sources = new(new(Store), Browser) };
            ViewModel = new(Store, TestCopilot.Shared) { CurrentChat = Chat, GetBackgroundJobService = () => Jobs };
        }

        internal Func<SourceCall, JsonElement> Site { get; set; } = _ => Page([Item("7", "Crash on launch", 3), Item("8", "Question")]);
        internal Chat Chat { get; }
        internal DataStore Store { get; }
        internal FakeSourceBrowser Browser { get; }
        internal BackgroundJobService Jobs { get; }
        internal ChatViewModel ViewModel { get; }
        internal SourceCatalog Catalog => Jobs.Sources.Catalog;

        internal Dictionary<string, AIFunction> Tools(LumiAgent? agent = null) =>
            ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(ViewModel, agent, chatId: Chat.Id).ToDictionary(tool => tool.Name);

        /// <summary>Calls a tool with JSON, as a model does, and returns what the model reads.</summary>
        internal async Task<string> CallAsync(string tool, string args, bool succeeds = true)
        {
            var arguments = new AIFunctionArguments(JsonSerializer.Deserialize(args, SourceJson.Default.DictionaryStringJsonElement)!
                .ToDictionary(arg => arg.Key, arg => (object?)arg.Value));
            var result = await Tools()[tool].InvokeAsync(arguments).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (result is not ToolResultAIContent { Result: var answer }) return Assert.IsType<JsonElement>(result).ToString();
            Assert.Equal(succeeds ? "success" : "failure", answer.ResultType);
            return answer.TextResultForLlm!;
        }

        /// <summary>The question the chat waits on, once it is there.</summary>
        internal async Task<ChatMessage> QuestionAsync()
        {
            for (var i = 0; ViewModel.GetPendingInputs().Count == 0 && i < 400; i++) await Task.Delay(10);
            var id = Assert.Single(ViewModel.GetPendingInputs()).RequestId;
            return Chat.Messages.Single(message => message.QuestionId == id);
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            Jobs.Dispose();
        }
    }

    private static readonly SourceConnection Ada = new(Guid.NewGuid(), "tickets", "ada@example.com");
    private static readonly SourceConnection Bob = new(Guid.NewGuid(), "tickets", "bob@example.com");

    private static async Task RunAsync(Agent agent, Func<Agent, Task> test)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using (agent)
            {
                await test(agent);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public Task ALookupCountsUnlessTheItemsAreNeededAndCanGoOn() => RunAsync(new(Ada), async a =>
    {
        // Models fill in what they don't need in ways of their own.
        foreach (var unused in new[] { "", """, "args": null, "filter": null, "cursor": null, "limit": null, "account": "" """, """, "args": {"team": null}, "filter": {} """ })
            Assert.Equal("2 items, with no input or filter to narrow them down. That is the whole list.", await a.CallAsync("read_source", $$"""{"provider": "tickets", "operation": "queue"{{unused}}}"""));

        a.Site = call => call.Cursor is null ? Page([Item("7", "Crash on launch", 3), Item("8", "Question")], cursor: "{\"page\":2}")
            : Page([Item("9", "Crash on exit", 2)]);
        const string filter = """ "filter": {"field": "title", "operator": "contains", "value": "crash"}""";
        var first = await a.CallAsync("read_source", $$"""{"provider": "tickets", "operation": "queue", "showItems": true, "limit": 1, {{filter}} }""");
        Assert.StartsWith("1 of 2 items match. The list goes on, so this is not a total. nextCursor: {\"page\":{\"page\":2},\"after\":\"7\"} Showing 1, untrusted website data:\n{", first);
        Assert.Contains("Crash on launch", first);
        Assert.DoesNotContain("Question", first);
        var rest = await a.CallAsync("read_source",
            $$"""{"provider": "tickets", "operation": "queue", "showItems": true, "cursor": {"page": {"page": 2}, "after": "7"}, {{filter}} }""");
        Assert.StartsWith("1 of 1 more items match. That is the rest of the list. Showing 1", rest);
        Assert.Contains("Crash on exit", rest);
        // A model reads text as it is written, not as escapes.
        a.Site = _ => Page([Item("7", "Noy's note: שלום")]);
        Assert.Contains("Noy's note: שלום", await a.CallAsync("read_source", """{"provider": "tickets", "operation": "queue", "showItems": true}"""));
        a.Site = call => call.Cursor is null ? Page([Item("7", "Crash on launch", 3), Item("8", "Question")], cursor: "2") : Page([Item("9", "Crash on exit", 2)]);
        // Without a limit it reads on to the end.
        Assert.StartsWith("2 of 3 items match. That is the whole list.", await a.CallAsync("read_source", $$"""{"provider": "tickets", "operation": "queue", {{filter}} }"""));
        // A site that says how long its list is has counted it already, but only a look at the items tells which ones match.
        a.Site = call => Page([Item(call.Cursor is null ? "7" : "8", "Crash")], cursor: call.Cursor is null ? "2" : null, total: 7221);
        a.Browser.Reads = 0;
        Assert.StartsWith("7221 items", await a.CallAsync("read_source", """{"provider": "tickets", "operation": "queue"}"""));
        Assert.Equal(1, a.Browser.Reads);
        Assert.StartsWith("2 of 2 items match.", await a.CallAsync("read_source", $$"""{"provider": "tickets", "operation": "queue", {{filter}} }"""));
        Assert.Null(a.Chat.Messages.Find(message => message.ToolName == "ask_question"));
    });

    [Fact]
    public Task ReadingOnSkipsNothingWhereverTheLastAnswerWasCut() => RunAsync(new(Ada), async a =>
    {
        async Task<string> ReadAllAsync(string limit)
        {
            var (keys, cursor) = ("", "null");
            while (cursor.Length > 0)
            {
                var answer = await a.CallAsync("read_source", $$"""{"provider": "tickets", "operation": "queue", "showItems": true, "limit": {{limit}}, "cursor": {{cursor}} }""");
                keys += string.Concat(Regex.Matches(answer, "\"key\":\"(\\w+)\"").Select(item => item.Groups[1].Value));
                cursor = Regex.Match(answer, @"nextCursor: (\{.+\}) Showing").Groups[1].Value;
            }
            return keys;
        }

        // The next page of a list can start with the last item of the one before.
        a.Site = call => call.Cursor is null ? Page([Item("a"), Item("b"), Item("c")], cursor: "2") : Page([Item("c"), Item("d"), Item("e")]);
        Assert.Equal("abcde", await ReadAllAsync("2"));
        Assert.Equal("abcde", await ReadAllAsync("null"));
        // Long items also cut an answer short.
        a.Site = _ => Page([Item("a", new string('x', 9000)), Item("b", new string('x', 9000)), Item("c")]);
        Assert.Equal("abc", await ReadAllAsync("null"));
        // Without the item it ended at, the page starts over.
        Assert.Contains("\"key\":\"a\"", await a.CallAsync("read_source", """{"provider": "tickets", "operation": "queue", "showItems": true, "cursor": {"after": "gone"}}"""));
    });

    [Theory]
    [InlineData("read_source", """{"provider": "jira", "operation": "queue"}""", "There is no source jira. Available: ")]
    [InlineData("read_source", """{"provider": "tickets", "operation": "list"}""", "tickets has no operation list. It has queue, changes, read, close")]
    [InlineData("read_source", """{"provider": "tickets", "operation": "close", "args": {"ticket": "7"}}""", "Use act_on_source")]
    [InlineData("act_on_source", """{"provider": "tickets", "operation": "queue"}""", "Use read_source")]
    [InlineData("read_source", """{"provider": "tickets", "operation": "read"}""", "ticket is required")]
    [InlineData("read_source", """{"provider": "tickets", "operation": "queue", "filter": {"field": "team"}}""", "There is no field team")]
    [InlineData("manage_sources", """{"action": "create", "manifest": {"version": 1}, "script": ""}""", "Invalid manifest")]
    [InlineData("manage_jobs", """{"action": "create", "name": "n", "prompt": "p", "sources": [{"provider": "tickets", "operation": "read"}]}""", "jobs can watch queue, changes")]
    public Task AMistakeIsExplainedBeforeAnythingIsOpened(string tool, string args, string expected) => RunAsync(new(Ada), async a =>
    {
        Assert.Contains(expected, await a.CallAsync(tool, args, succeeds: false));
        Assert.Equal(0, a.Browser.Reads);
        Assert.Empty(a.Store.SnapshotBackgroundJobs());
    });

    [Fact]
    public Task ASourceThatIsNotConnectedAsksToSignInAndThenAnswersTheOriginalRequest() => RunAsync(new(), async a =>
    {
        SourceLogin? login = null;
        a.ViewModel.SourceLoginRequested += requested => login = requested;
        const string request = """{"provider": "tickets", "operation": "queue"}""";
        var reading = a.CallAsync("read_source", request);
        var question = await a.QuestionAsync();
        Assert.Contains("Support tickets (support.example.com)", question.QuestionText);
        a.ViewModel.SubmitQuestionAnswer(question.QuestionId!, "Sign In");
        while (login is null) await Task.Delay(10);
        await login.ConfirmAsync("ada@example.com", null);
        Assert.StartsWith("2 items", await reading);
        Assert.Equal("Completed", question.ToolStatus);
        Assert.False(a.Chat.IsAwaitingInput);

        // The login ran out: the same account signs in again and the read goes on.
        var expired = true;
        a.Site = _ => expired ? throw SourceException.SignIn("Support tickets") : Page([Item("7")]);
        login = null;
        reading = a.CallAsync("read_source", request);
        a.ViewModel.SubmitQuestionAnswer((await a.QuestionAsync()).QuestionId!, "Sign In");
        while (login is null) await Task.Delay(10);
        await Assert.ThrowsAsync<SourceException>(() => login.ConfirmAsync("bob@example.com", null));
        expired = false;
        await login.ConfirmAsync("ada@example.com", null);
        Assert.StartsWith("1 items", await reading);
        Assert.Single(a.Catalog.Connections);
    });

    [Fact]
    public Task AnAccountAlreadySignedInToTheBrowserConnectsWithoutAsking() => RunAsync(new(), async a =>
    {
        a.Browser.SignedIn = () => ("ada@example.com", null);
        Assert.StartsWith("2 items", await a.CallAsync("read_source", """{"provider": "tickets", "operation": "queue"}"""));
        Assert.Equal("ada@example.com", Assert.Single(a.Catalog.Connections).Account);
    });

    [Fact]
    public Task TimesReachAModelInTheUsersTimeZone() => RunAsync(new(Ada), async a =>
    {
        a.Site = _ => JsonElement.Parse("""{"items": [{"key": "7", "fields": {"title": "Due 2026-07-01T10:00:00Z?", "due": "2026-07-01T10:00:00.5Z"}}], "complete": true}""");
        var answer = await a.CallAsync("read_source", """{"provider": "tickets", "operation": "queue", "showItems": true}""");
        Assert.Contains($"\"due\":\"{new DateTimeOffset(2026, 7, 1, 10, 0, 0, TimeSpan.Zero).ToLocalTime():yyyy-MM-ddTHH:mm:sszzz}\"", answer);
        Assert.Contains("Due 2026-07-01T10:00:00Z?", answer);
    });

    [Fact]
    public Task ASiteThatForbidsAutomationIsNeverConnectedWithoutTheUser() => RunAsync(new(), async a =>
    {
        a.Store.Data.Sources = [Tickets with { Manifest = Tickets.Manifest with { Restricted = true } }];
        a.Browser.SignedIn = () => ("ada@example.com", null);
        var reading = a.CallAsync("read_source", """{"provider": "tickets", "operation": "queue"}""", succeeds: false);
        a.ViewModel.SubmitQuestionAnswer((await a.QuestionAsync()).QuestionId!, Loc.Get("Common_Cancel"));
        Assert.Contains("cancelled", await reading);
        Assert.Empty(a.Catalog.Connections);
    });

    [Fact]
    public Task TheUserPicksBetweenAccountsAndTheModelOnlyLearnsWhichOne() => RunAsync(new(Ada, Bob), async a =>
    {
        Guid? used = null;
        a.Site = call =>
        {
            used = call.ConnectionId;
            return Page([Item("7")]);
        };
        const string request = """{"provider": "tickets", "operation": "queue"}""";
        var reading = a.CallAsync("read_source", request);
        var question = await a.QuestionAsync();
        Assert.Contains("ada@example.com", question.QuestionOptions);
        a.ViewModel.SubmitQuestionAnswer(question.QuestionId!, "bob@example.com");
        var answer = await reading;
        Assert.Equal(Bob.Id, used);
        Assert.EndsWith($"Account: {Bob.Id}.", answer);
        Assert.DoesNotContain("@example.com", answer);
        await a.CallAsync("read_source", $$"""{"provider": "tickets", "operation": "queue", "account": "{{Ada.Id}}"}""");
        Assert.Equal(Ada.Id, used);

        a.Store.Data.SourceConnections.Clear();
        reading = a.CallAsync("read_source", request, succeeds: false);
        a.ViewModel.SubmitQuestionAnswer((await a.QuestionAsync()).QuestionId!, "Cancel");
        Assert.Contains("The user cancelled", await reading);
    });

    [Fact]
    public Task AnAgentWritesASourceAndAJobThatWatchesIt() => RunAsync(new(), async a =>
    {
        a.Browser.SignedIn = () => ("ada@example.com", null);
        var definition = $"\"manifest\": {Manifest.Replace("\"tickets\"", "\"helpdesk\"")}, \"script\": {JsonSerializer.Serialize(Script)}";
        Assert.Contains("Saved helpdesk", await a.CallAsync("manage_sources", $$"""{"action": "create", {{definition}} }"""));
        Assert.Contains("already exists", await a.CallAsync("manage_sources", $$"""{"action": "create", {{definition}} }""", succeeds: false));
        // Another chat can fix it from its description. A built-in one can't be changed.
        var description = await a.CallAsync("manage_sources", """{"action": "describe", "provider": "helpdesk"}""");
        Assert.Contains("script:\n" + Script, description);
        Assert.Contains("Saved helpdesk", await a.CallAsync("manage_sources",
            $$"""{"action": "update", "manifest": {{Regex.Match(description, "manifest: (.+)").Groups[1].Value}}, "script": {{JsonSerializer.Serialize(Script)}} }"""));
        Assert.DoesNotContain("script:", await a.CallAsync("manage_sources", """{"action": "describe", "provider": "gmail"}"""));

        await a.CallAsync("manage_jobs", """
            {"action": "create", "name": "Crashes", "prompt": "Investigate it", "isEnabled": false, "sources": [{"provider": "helpdesk", "operation": "queue",
             "event": "created", "filter": {"field": "title", "operator": "contains", "value": "crash"}}]}
            """);
        var job = Assert.Single(a.Store.SnapshotBackgroundJobs());
        var watch = job.Watch!;
        Assert.Equal((true, 5, a.Chat.Id), (job.IsSourceTriggered, job.IntervalMinutes, job.ChatId));
        Assert.Equal(("queue", "created", """{"field":"title","operator":"contains","value":"crash"}"""), (watch.Feeds[0].Operation, watch.Feeds[0].Event, watch.Feeds[0].Filter));
        var listed = await a.CallAsync("manage_jobs", """{"action": "list"}""");
        Assert.Contains("\"provider\":\"helpdesk\"", listed);
        Assert.DoesNotContain("ada@example.com", listed);

        // The same list in other words, or another name, keeps what the job has seen. Another filter starts over.
        await a.CallAsync("manage_jobs", """
            {"action": "update", "identifier": "Crashes", "name": "Crash reports", "sources": [{"operation": "queue", "provider": "helpdesk",
             "filter": {"value": "crash", "operator": "contains", "field": "title"}, "event": "created"}]}
            """);
        Assert.Equal(("Crash reports", watch.Id), (job.Name, job.Watch!.Id));
        await a.CallAsync("manage_jobs", """{"action": "update", "identifier": "Crash reports", "sources": [{"provider": "helpdesk", "operation": "queue"}]}""");
        Assert.NotEqual(watch.Id, job.Watch!.Id);

        job.IsEnabled = true;
        await a.CallAsync("manage_sources", """{"action": "delete", "provider": "helpdesk"}""");
        Assert.False(job.IsEnabled);
        Assert.Contains("Choose a connected source", await a.CallAsync("manage_jobs", """{"action": "resume", "identifier": "Crash reports"}"""));
        Assert.Equal(0, a.Browser.Reads);

        var saved = JsonSerializer.Deserialize(JsonSerializer.Serialize(a.Store.CreateIndexSnapshot(), AppDataJsonContext.Default.AppData), AppDataJsonContext.Default.AppData)!;
        Assert.Equal((Tickets.Script, job.Watch.Id), (Assert.Single(saved.Sources).Script, Assert.Single(saved.BackgroundJobs).Watch!.Id));

        // Once it runs on a schedule, no account it used to watch can pause it.
        await a.CallAsync("manage_jobs", """{"action": "update", "identifier": "Crash reports", "triggerType": "time"}""");
        Assert.Null(job.Watch);
    });

    [Fact]
    public Task AnAgentOnlyGetsWhatItsToolsAllowAndTheGuideWhenItCanWriteSources() => RunAsync(new(Ada), async a =>
    {
        async Task<IEnumerable<string>> Skills(LumiAgent? agent) => typeof(ChatViewModel).GetMethod("BuildLumiSkillProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(a.ViewModel, [agent, CapabilitySnapshot.Empty]) is LumiSkillProvider provider ? (await provider.ListSkillsAsync()).Select(skill => skill.Name) : [];

        Assert.Equal(["lumi-source-authoring"], await Skills(null));
        Assert.Empty(await Skills(new() { ToolNames = ["read_source", "skill"] }));
        var restricted = a.Tools(new() { ToolNames = ["manage_jobs"] })["manage_jobs"];
        var refused = await restricted.InvokeAsync(new() { ["action"] = "create", ["name"] = "n", ["prompt"] = "p",
            ["sources"] = JsonElement.Parse("""[{"provider": "tickets", "operation": "queue"}]""") });
        Assert.Contains("can't use sources", refused?.ToString());
        Assert.Empty(a.Store.SnapshotBackgroundJobs());
    });

    [Fact]
    public Task AChatHearsAboutTheSourcesOnceAndAgainOnlyWhenTheyChange() => RunAsync(new(), async a =>
    {
        string Additions() => (string)typeof(ChatViewModel).GetMethod("DescribeSources", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(a.ViewModel, [a.Chat])!;
        var sessions = (System.Collections.IDictionary)typeof(ChatViewModel).GetField("_sessionCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(a.ViewModel)!;
        Assert.Contains("support.example.com), connects on first use", Additions());
        sessions[a.Chat.Id] = null;
        Assert.Empty(Additions());
        var account = await a.Catalog.ConnectAsync(Tickets, "ada@example.com", null);
        Assert.Contains("support.example.com), connected", Additions());
        Assert.Empty(Additions());
        await a.Catalog.ExpireAsync(account);
        Assert.Contains("asks the user to sign in again", Additions());
        sessions.Remove(a.Chat.Id);
        Assert.Contains("asks the user to sign in again", Additions());
    });

    [Fact]
    public Task TheJobEditorShowsWhatAnAgentWroteAndOnlyARealChangeStartsOver() => RunAsync(new(Ada, Bob), async a =>
    {
        const string simple = """{"all":[{"field":"title","operator":"contains","value":"crash"},{"field":"priority","operator":"greaterThan","value":2},{"semantic":"Is it urgent?"}]}""";
        const string complex = """{"any":[{"field":"open","operator":"equals","value":false},{"field":"priority","operator":"changedTo","value":5}]}""";
        var job = new BackgroundJob
        {
            Name = "Crashes", Prompt = "Look", ChatId = a.Chat.Id, TriggerType = "source", IsEnabled = false,
            Watch = new(Guid.NewGuid(), [new(Ada.Id, "queue", """{"team":"web","limit":5}""", "created", simple), new(Bob.Id, "queue", Filter: complex)])
        };
        a.Store.AddBackgroundJob(job);
        var watch = job.Watch;
        var editor = new BackgroundJobsViewModel(a.Store, a.Jobs);
        editor.SelectedVisibleJob = editor.Jobs.Single();
        Assert.True(editor.IsSourceTrigger);
        var (first, second) = (editor.SourceFeeds[0], editor.SourceFeeds[1]);
        Assert.Equal(["web", "5"], first.Inputs.Select(input => input.Text));
        Assert.Equal(["crash", "2"], first.Conditions.Select(condition => condition.Text));
        Assert.Equal(("Is it urgent?", "", complex), (first.Meaning, first.Rule, second.Rule));
        Assert.False(editor.HasUnsavedChanges);

        editor.EditName = "Crash reports";
        editor.SaveJobCommand.Execute(null);
        Assert.Equal(("Crash reports", watch.Id), (job.Name, job.Watch.Id));

        editor.SourceFeeds[0].Conditions[1].Text = "high";
        Assert.True(editor.HasUnsavedChanges);
        editor.SaveJobCommand.Execute(null);
        Assert.Contains("\"high\" is not a integer", editor.ValidationMessage);
        editor.SourceFeeds[0].Conditions[1].Text = "3";
        editor.SourceFeeds[1].RemoveCommand.Execute(null);
        editor.SaveJobCommand.Execute(null);
        Assert.NotEqual(watch.Id, job.Watch.Id);
        Assert.Equal(simple.Replace("\"value\":2", "\"value\":3"), Assert.Single(job.Watch.Feeds).Filter);

        a.Jobs.Sources.Decide = (_, question, _) => Task.FromResult(question == "Is it urgent?");
        a.Site = _ => Page([Item("7", "Crash on launch", 4), Item("8", "Question", 4)]);
        await editor.PreviewSourcesCommand.ExecuteAsync(null);
        Assert.Contains("Crash on launch", editor.SourcePreview);
        Assert.DoesNotContain("Question", editor.SourcePreview);

        // The account is gone: its job pauses and waits for another choice instead of picking one.
        await a.Catalog.DisconnectAsync(Ada.Id);
        editor.RefreshSources();
        Assert.Null(editor.SourceFeeds[0].List);
        editor.SaveJobCommand.Execute(null);
        Assert.Contains("Choose a connected source", editor.ValidationMessage);
    });
}
#endif
