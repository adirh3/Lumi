using System.Text.Json;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Sources;
using Xunit;

namespace Lumi.Tests;

public sealed class SourceTests
{
    internal const string Manifest = """
        {"version": 1, "id": "tickets", "name": "Support tickets", "origin": "https://support.example.com", "path": "/tickets",
         "accountPath": "/tickets/u/",
         "operations": {
           "queue": {"type": "query", "description": "Open tickets, newest first",
             "input": {"team": {"type": "string"}, "limit": {"type": "integer"}},
             "output": {"type": "collection", "fields": {"title": {"type": "string"}, "priority": {"type": "integer"}, "open": {"type": "boolean"}, "due": {"type": "datetime"}}},
             "watch": ["created", "updated"]},
           "changes": {"type": "query", "description": "Tickets changed since the last check",
             "output": {"type": "collection", "fields": {"title": {"type": "string"}}},
             "watch": ["updated"]},
           "read": {"type": "query", "description": "One ticket", "path": "{ticket}?full={full}", "input": {"ticket": {"type": "string", "required": true}, "full": {"type": "boolean"}},
             "output": {"type": "object", "fields": {"body": {"type": "string"}}}},
           "close": {"type": "action", "description": "Close a ticket", "input": {"ticket": {"type": "string", "required": true}},
             "output": {"type": "boolean"}}}}
        """;
    internal const string Script = """
        export const account = () => document.querySelector(".account").innerText;
        export async function queue(ctx, input) {}
        export const changes = async ctx => {};
        async function read(ctx, { ticket }) {}
        async function close(ctx, { ticket }) {}
        export { read, close };
        """;

    internal static readonly Source Tickets = Source.Parse(Manifest, Script);
    internal static readonly Source Gmail = BuiltIn("gmail");
    private static readonly SourceOperation Queue = Tickets.Operation("queue");

    internal static Source BuiltIn(string id) => Source.BuiltIn.Single(source => source.Id == id);

    internal static JsonElement Item(string key, string title = "A", int priority = 1, string? revision = null) => JsonElement.Parse(
        $$"""{"key": "{{key}}", {{(revision is null ? "" : $"\"revision\": \"{revision}\", ")}}"fields": {"title": "{{title}}", "priority": {{priority}}, "open": true} }""");

    internal static JsonElement Page(IEnumerable<JsonElement> items, bool complete = true, string? cursor = null, string? checkpoint = null, int? total = null) => JsonElement.Parse(
        $$"""{"items": [{{string.Join(",", items.Select(item => item.GetRawText()))}}], "complete": {{(complete ? "true" : "false")}}, "nextCursor": {{cursor ?? "null"}}, "nextCheckpoint": {{checkpoint ?? "null"}}, "total": {{total?.ToString() ?? "null"}} }""");

    private static void Fails(string expected, Action run) => Assert.Contains(expected, Assert.Throws<SourceException>(run).Message);

    [Theory]
    [InlineData("\"version\": 1", "\"version\": 2", "version must be 1")]
    [InlineData("\"id\": \"tickets\"", "\"id\": \"My tickets\"", "id must be")]
    [InlineData("https://support.example.com\"", "https://support.example.com/tickets\"", "origin must be only the site")]
    [InlineData("\"path\": \"/tickets\"", "\"path\": \"//evil.example\"", "path must start")]
    [InlineData("\"path\": \"{ticket}?full={full}\"", "\"path\": \"//evil.example/{ticket}\"", "read: path must be a page of the same site")]
    [InlineData("\"path\": \"{ticket}?full={full}\"", "\"path\": \"{number}\"", "read: path can only fill in its own inputs")]
    [InlineData("\"close\": {\"type\"", "\"reopen\": {\"type\"", "reopen: the script must export a function of the same name")]
    [InlineData("\"type\": \"datetime\"", "\"type\": \"date\"", "queue: inputs and fields are")]
    [InlineData("\"watch\": [\"updated\"]", "\"watch\": [\"deleted\"]", "changes: watch needs")]
    [InlineData("\"type\": \"action\"", "\"type\": \"write\"", "close: type must be query or action")]
    [InlineData("\"output\": {\"type\": \"boolean\"}", "\"output\": {\"type\": \"collection\", \"fields\": {\"title\": {\"type\": \"string\"}}}", "close: an action returns")]
    [InlineData("\"description\": \"One ticket\"", "\"descriptoin\": \"One ticket\"", "each operation is {type, description,")]
    public void AWrongManifestSaysWhatToFix(string before, string after, string expected)
    {
        Assert.Contains(before, Manifest);
        Fails(expected, () => Source.Parse(Manifest.Replace(before, after), Script));
    }

    [Fact]
    public void InputsBindInOneFormHoweverTheyAreWritten()
    {
        static Dictionary<string, JsonElement> Args(string json) => JsonSerializer.Deserialize(json, SourceJson.Default.DictionaryStringJsonElement)!;
        Assert.Null(Queue.Bind(null));
        Assert.Null(Queue.Bind(Args("""{"team": null}""")));
        Assert.Equal("""{"team":"web","limit":5}""", Queue.Bind(Args("""{"limit": 5, "team": "web"}""")));
        Assert.Equal("""{"team":"web, app"}""", Queue.Bind(Args("""{"team": ["web", "app"]}""")));
        Fails("limit must be a integer", () => Queue.Bind(Args("""{"limit": "5"}""")));
        Fails("There is no input owner. Inputs: team, limit", () => Queue.Bind(Args("""{"owner": "me"}""")));
        Fails("ticket is required", () => Tickets.Operation("read").Bind(null));
    }

    [Fact]
    public void ACallStartsOnItsOwnPageOfTheAccountItIsFor()
    {
        Assert.Equal("/tickets/u/1/", Tickets.AccountPathOf("/tickets/u/1/queue"));
        Assert.Null(Tickets.AccountPathOf("/tickets/queue"));
        var ada = new SourceConnection(Guid.NewGuid(), "tickets", "ada@example.com", "/tickets/u/1/");
        string Page(SourceConnection account, string operation, string? args = null) => Tickets.PageOf(account, new(account.Id, operation, args)).PathAndQuery;
        Assert.Equal("/tickets/u/1/", Page(ada, "queue"));
        Assert.Equal("/tickets/u/1/a%2Fb%3Fc?full=true", Page(ada, "read", """{"ticket":"a/b?c","full":true}"""));
        Assert.Equal("/tickets/u/1/7?full=", Page(ada, "read", """{"ticket":"7"}"""));
        Assert.Equal("/tickets", Page(ada with { Path = null }, "queue"));
    }

    [Fact]
    public void ResultsAreHeldToTheManifestWithoutDemandingWhatASiteDoesNotHave()
    {
        var page = Queue.ReadPage(JsonElement.Parse("""
            {"items": [{"key": 7, "url": "https://support.example.com/7", "fields": {"title": "Crash", "due": null, "secret": "x"}}], "complete": true}
            """));
        var item = Assert.Single(page.Items);
        Assert.Equal(("7", "https://support.example.com/7", "title"), (item.Key, item.Url, Assert.Single(item.Fields).Key));
        Assert.True(page.Complete);
        // A list that offers more isn't complete, whatever it says.
        Assert.Equal((false, "2"), (Queue.ReadPage(Page([Item("a")], complete: true, cursor: "2")).Complete, Queue.ReadPage(Page([Item("a")], cursor: "2")).Cursor));

        Fails("Two items have the key a", () => Queue.ReadPage(Page([Item("a"), Item("a")])));
        Fails("priority of item a must be a integer", () => Queue.ReadPage(JsonElement.Parse("""{"items": [{"key": "a", "fields": {"priority": "high"}}]}""")));
        Fails("Every item needs a key", () => Queue.ReadPage(JsonElement.Parse("""{"items": [{"fields": {}}]}""")));
        Fails("Return {items", () => Queue.ReadPage(JsonElement.Parse("[]")));
        Fails("Expected a boolean", () => Tickets.Operation("close").ReadValue(JsonElement.Parse("\"done\"")));
        Assert.Equal("""{"body":"It's שלום"}""", Tickets.Operation("read").ReadValue(JsonElement.Parse("""{"body": "It's שלום", "secret": "x"}""")).GetRawText());
    }

    [Fact]
    public async Task FiltersCombineAndOnlyAskAboutMeaningWhenTheFieldsLeaveItOpen()
    {
        var asked = 0;
        async Task<bool> Matches(string filter, JsonElement item) => await SourceFilter.Parse(filter, Queue, watch: true)!
            .MatchesAsync(Queue, Queue.ReadPage(Page([item])).Items[0], _ => true, (fields, _, _) =>
            {
                asked++;
                return Task.FromResult(fields["title"].GetString()!.Contains("crash"));
            }, default);

        var crash = Item("1", "Lumi crash", priority: 3);
        Assert.True(await Matches("""{"field": "title", "operator": "contains", "value": "LUMI"}""", crash));
        Assert.True(await Matches("""{"any": [{"field": "priority", "operator": "greaterThan", "value": 5}, {"field": "title", "operator": "startsWith", "value": "lumi"}]}""", crash));
        Assert.True(await Matches("""{"not": {"field": "open", "operator": "equals", "value": false}}""", crash));
        Assert.True(await Matches("""{"field": "due", "operator": "notEquals", "value": "2026-01-01"}""", crash));
        Assert.False(await Matches("""{"field": "due", "operator": "lessThan", "value": "2026-01-01"}""", crash));
        Assert.Equal(0, asked);
        const string combined = """{"all": [{"semantic": "Is this a crash?"}, {"field": "priority", "operator": "greaterThan", "value": 2}]}""";
        Assert.False(await Matches(combined, Item("2", "crash", priority: 1)));
        Assert.Equal(0, asked);
        Assert.True(await Matches(combined, crash));
        Assert.False(await Matches(combined, Item("3", "Question", priority: 3)));
        Assert.Equal(2, asked);
    }

    [Theory]
    [InlineData("""{"field": "owner", "operator": "equals", "value": "me"}""", "There is no field owner. Fields: title")]
    [InlineData("""{"field": "open", "operator": "contains", "value": true}""", "open supports equals, notEquals")]
    [InlineData("""{"field": "priority", "operator": "equals", "value": "high"}""", "Compare priority with a integer")]
    [InlineData("""{"field": "priority", "operator": "changedTo", "value": 1}""", "priority supports")]
    [InlineData("""{"all": []}""", "Each filter is one of")]
    [InlineData("""{"semantic": "Is it?", "field": "title", "operator": "equals", "value": "x"}""", "Each filter is one of")]
    [InlineData("""{"feild": "title"}""", "Invalid filter")]
    public void AWrongFilterSaysWhatToFix(string filter, string expected) => Fails(expected, () => SourceFilter.Parse(filter, Queue));

    [Fact]
    public async Task ChangingASourceKeepsItsAccountsUntilTheSiteIsADifferentOne()
    {
        var store = new DataStore(new AppData());
        var catalog = new SourceCatalog(store);
        await catalog.SaveAsync(Tickets, replace: false);
        Fails("already exists", () => catalog.SaveAsync(Tickets, replace: false).GetAwaiter().GetResult());
        Fails("gmail is built in", () => catalog.SaveAsync(Gmail, replace: true).GetAwaiter().GetResult());
        var account = await catalog.ConnectAsync(Tickets, "ada@example.com", null);
        var job = new BackgroundJob { TriggerType = "source", IsEnabled = true, Watch = new(Guid.NewGuid(), [new(account.Id, "queue")]) };
        store.AddBackgroundJob(job);

        await catalog.SaveAsync(Source.Parse(Manifest, Script + "// fixed"), replace: true);
        Assert.Equal(account, Assert.Single(catalog.Connections));
        Assert.Equal(("Support tickets", true, true), (catalog.Names(job.Watch), catalog.Covers(job.Watch), job.IsEnabled));

        var version = catalog.Version;
        await catalog.SaveAsync(Source.Parse(Manifest.Replace("support.example.com", "help.example.com"), Script), replace: true);
        Assert.Empty(catalog.Connections);
        Assert.False(catalog.Covers(job.Watch) || job.IsEnabled);
        Assert.NotEqual(version, catalog.Version);
        await catalog.DeleteAsync("tickets");
        Assert.Equal(Source.BuiltIn, catalog.Sources);

        // Nobody signs in to a public site, so its lists can be watched as soon as it is saved.
        await catalog.SaveAsync(Source.Parse(Manifest, Script.Replace("account", "nobody")), replace: false);
        Assert.Equal("support.example.com", Assert.Single(catalog.Connections).Account);

        // Its sign-in page can still be open when the source is deleted.
        await catalog.DeleteAsync("tickets");
        var late = await catalog.ConnectAsync(Tickets, "ada@example.com", null);
        Assert.Empty(catalog.Connections);
        Assert.Empty(catalog.Names(new(Guid.NewGuid(), [new(late.Id, "queue")])));
    }

    [Fact]
    public void WhatABuiltInSourceCanDoHasANameForTheUser() => Assert.All(Source.BuiltIn.SelectMany(source => source.Manifest.Operations.Keys).Distinct(),
        operation => Assert.NotEqual("Sources_Can_" + operation, Loc.Get("Sources_Can_" + operation)));

    [Fact]
    public async Task AModelLearnsWhatASourceCanDoButNeverWhoseAccountItIs()
    {
        var catalog = new SourceCatalog(new DataStore(new AppData()));
        await catalog.SaveAsync(Tickets, replace: false);
        // One line when the list is long, until the user connects it.
        const string brief = "- tickets: Support tickets (support.example.com), connects on first use: queue(team?, limit?) [jobs can watch], changes() [jobs can watch], read(ticket, full?), close(ticket) [action]\n";
        Assert.Contains(brief, SourceTools.Describe(catalog, null, budget: 2000));
        Assert.DoesNotContain(brief, SourceTools.Describe(catalog, null));
        var first = await catalog.ConnectAsync(Tickets, "ada@example.com", null);
        Assert.Contains("queue(team?, limit?) → title, priority, open, due [jobs can watch: created, updated]: Open tickets", SourceTools.Describe(catalog, null));
        await catalog.ExpireAsync(first);
        var second = await catalog.ConnectAsync(Tickets, "bob@example.com", null);
        var text = SourceTools.Describe(catalog, null);
        Assert.Contains($"accounts {first.Id} (needs sign-in), {second.Id}", text);
        Assert.DoesNotContain("@example.com", text);
        Assert.Contains("close(ticket) [action]", text);
        Assert.DoesNotContain("close(", SourceTools.Describe(catalog, new LumiAgent { ToolNames = ["read_source"] }));
        Assert.StartsWith("- tickets", text);
        Assert.EndsWith($"{Source.BuiltIn.Length} more with manage_sources list.\n", SourceTools.Describe(catalog, null, budget: text.IndexOf("\n- ", StringComparison.Ordinal) + 1));
    }
}
