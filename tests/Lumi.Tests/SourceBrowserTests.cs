#if WINDOWS
using System.Text;
using System.Text.Json;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.Services.Sources;
using Lumi.ViewModels;
using Lumi.Views;
using Microsoft.Copilot;
using Microsoft.Web.WebView2.Core;
using Xunit;

namespace Lumi.Tests;

/// <summary>Sources in the real browser, against pages served on this computer.</summary>
[Collection(nameof(NativeWindowTestSession))]
public sealed class SourceBrowserTests(NativeWindowTestSession session)
{
    /// <summary>
    /// A mailbox that behaves like Gmail's page, as observed on the real one: each view opens in a new pane that fills
    /// later, only a message's id opens its conversation, names are listed once, a search looks at single messages, and an
    /// answer that mostly quotes is folded. An address counts once Enter confirms it, and Archive only hears the mouse. Its
    /// buttons are in German, because their words depend on the user.
    /// </summary>
    internal const string Mailbox = """
        <!doctype html><title>Mail</title>
        <header><a href="https://accounts.google.com/" aria-label="Google Account: Ada (ada@example.com)">Account</a></header>
        <div role="button" class="T-I-KE L3" onclick="document.querySelector('[role=dialog]').hidden = false">Schreiben</div>
        <div role="button" act="7" title="Archivieren" onmousedown="this.isDown = true" onmouseup="if (this.isDown) confirmed('Konversation archiviert.')">Archivieren</div>
        <section role="dialog" hidden>
          <input name="to" onkeydown="if (event.key === 'Enter') recipient(this)"><input name="subjectbox">
          <div class="Am" role="textbox" contenteditable="true"><br><div class="gmail_signature">Ada Lovelace</div></div>
          <div role="button" class="aoO" aria-label="Senden (Strg+Enter)" onclick="confirmed('Nachricht gesendet.')">Senden</div>
        </section>
        <div role="alert"></div>
        <div id="view"></div>
        <script>
          const me = "ada@example.com", view = document.getElementById("view"), mail = [];
          // The mail server has a clock of its own, in minutes since the test began.
          let clock = 0;
          window.fetch = async () => new Response(null, { headers: { date: new Date((1.8e9 + clock * 60) * 1000).toUTCString() } });
          // A message with a known subject joins that conversation, which moves to the top.
          function receive(id, from, subject, minute, body = "") {
            const known = mail.findIndex(talk => talk.subject === subject);
            const talk = known < 0 ? { subject, messages: [] } : mail.splice(known, 1)[0];
            talk.messages.push({ id, from, body, at: 1.8e9 + minute * 60 });
            mail.unshift(talk);
          }
          for (let i = 59; i >= 0; i--) receive("m" + i, "news@example.com", "Digest " + i, -60 - i);
          mail[3] = { subject: "Crash report", draft: "d3", messages: [{ id: "m3", from: "casey@example.com", body: "It fails with error code SKY-407.", at: mail[3].messages[0].at }] };
          /*new mail*/

          // Words joined by OR are alternatives. Everything else has to match, in the same message.
          const conditions = query => query.replace(/[()"]/g, " ").split(/\s+/).filter(Boolean).reduce((all, word, i, words) => {
            if (word !== "OR") (words[i - 1] === "OR" ? all.at(-1) : all[all.push([]) - 1]).push(word);
            return all;
          }, []);
          const meets = (condition, talk, message) => condition === "in:inbox" || condition === "-from:me" ? message.from !== me
            : condition.startsWith("after:") ? message.at >= Number(condition.slice(6)) : condition === "is:unread" ? !!talk.draft
            : `${talk.subject} ${message.from} ${message.body}`.toLowerCase().includes(condition.replace(/^\w+:/, "").toLowerCase());
          const search = query => mail.filter(talk => talk.messages.some(message => conditions(query).every(any => any.some(one => meets(one, talk, message)))));

          const person = email => `<span email="${email}" name="${email === me ? "me" : email.split("@")[0]}">${email}</span>`;
          const row = ({ subject, draft, messages }) => `<tr class="zA ${draft ? "zE" : ""}"><td class="yW">${[...new Set(messages.map(m => m.from))].map(person).join(", ")}</td>
            <td><span class="bog"><span data-legacy-thread-id="t-${messages[0].id}" data-legacy-last-message-id="${draft || messages.at(-1).id}" data-legacy-last-non-draft-message-id="${messages.at(-1).id}">${subject}</span></span>
            <span class="y2">Preview of ${subject}</span></td><td class="yf">${draft ? '<img alt="Attachment">' : ""}</td><td class="xW"><span title="Tue, Dec 22, 2026, 9:00 AM">9:00</span></td></tr>`;
          function list(query, page) {
            const found = search(query), from = page * 50 - 49, to = Math.min(found.length, page * 50);
            return found.length < from ? '<table></table><div class="HBrgMb"><div class="LeCudf">No messages matched your search.</div></div>'
              : `<div class="G-atb"><span class="Dj"><span class="ts">${from}</span>–<span class="ts">${to}</span> of <span class="ts">${to < found.length ? "many" : to}</span></span></div>
                 <table>${found.slice(from - 1, to).map(row).join("")}</table>`;
          }
          const conversation = ({ messages }) => messages.slice(0, -1).map(m => `<div>${person(m.from)}</div>`).join("") + messages.slice(-1).map(m =>
            `<div data-legacy-message-id="${m.id}"><span class="gD" email="${m.from}">${m.from}</span><span class="g3" title="Tue, Dec 22, 2026, 9:00 AM"></span>
             <div class="a3s" ${messages.length > 1 ? "style='display:none'" : ""}>${m.body}</div></div><span role="link" class="bkH" onclick="reply()">Antworten</span>`);
          function show() {
            document.title = `Inbox (${mail.filter(talk => talk.draft).length}) - ${me} - Mail`;
            const [, kind, value = "in:inbox", page = 1] = location.hash.match(/^#(search|all)\/(.+?)(?:\/p(\d+))?$/) || [];
            const talk = mail.find(talk => talk.messages.some(message => message.id === value));
            if (kind === "all" && !talk) return;
            view.innerHTML = '<div role="main"></div>';
            const pane = view.firstChild;
            setTimeout(() => pane.innerHTML = talk ? conversation(talk) : list(decodeURIComponent(value.replace(/\+/g, " ")), Number(page)), 120);
          }
          function recipient(input) {
            input.insertAdjacentHTML("afterend", `<div role="option" data-hovercard-id="${input.value}">${input.value}</div>`);
            input.value = "";
          }
          function reply() { view.firstChild.insertAdjacentHTML("beforeend", '<div class="Am" role="textbox" contenteditable="true"><br></div>'); }
          function confirmed(notice) { setTimeout(() => document.querySelector("[role=alert]").innerHTML = `${notice} <span id="link_undo">Rückgängig</span>`, 80); }
          addEventListener("hashchange", show);
          show();
        </script>
        """;

    internal static void RequireWebView()
    {
        Skip.IfNot(Environment.UserInteractive);
        try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException) { Skip.If(true, "WebView2 not installed."); }
        Assert.True(DataStore.UsesIsolatedProfile);
    }

    internal const string RedirectTo = "redirect to ";

    /// <summary>Serves whatever a page currently is, by path.</summary>
    internal static RemoteHttpListener Serve(Func<string, string> page)
    {
        var server = new RemoteHttpListener(async (context, ct) =>
        {
            var html = page(context.Request.Path);
            if (html.StartsWith(RedirectTo, StringComparison.Ordinal))
            {
                await context.WriteRedirectAsync(html[RedirectTo.Length..], ct);
                return;
            }
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(html));
            await context.WriteStreamAsync(stream, stream.Length, "text/html", new Dictionary<string, string> { ["Cache-Control"] = "no-store" }, ct);
        });
        server.Start(0, loopbackOnly: true);
        return server;
    }

    internal static Source At(Source source, RemoteHttpListener server, string? id = null) =>
        source with { Manifest = source.Manifest with { Id = id ?? source.Id, Origin = $"http://127.0.0.1:{server.Port}" } };

    private Task RunAsync(Func<CancellationToken, Task> test) => RunAsync(session, test, TimeSpan.FromSeconds(90));

    internal static async Task RunAsync(NativeWindowTestSession session, Func<CancellationToken, Task> test, TimeSpan limit)
    {
        RequireWebView();
        using var timeout = new CancellationTokenSource(limit);
        await session.RunAsync(() => test(timeout.Token), timeout.Token);
    }

    private static readonly SourceConnection Ada = new(Guid.NewGuid(), "tickets", "Ada");

    private const string Ticket = """
        <article data-id="7">Crash</article><button onclick="this.disabled = true">Close</button>
        """;

    private static Source TicketSite(RemoteHttpListener server, string queue, string close = "") => At(Source.Parse(SourceTests.Manifest,
        "export const account = () => document.querySelector('.account').innerText;\n" +
        $"export async function queue(ctx, input) {{ {queue} }}\nexport async function close(ctx, input) {{ {close} }}\nconst changes = 0; const read = 0;"), server);

    [SkippableFact]
    public Task QueriesAndActionsRunOnASiteThatForbidsEval() => RunAsync(async ct =>
    {
        using var server = Serve(_ => $"""
            <!doctype html><meta http-equiv="Content-Security-Policy" content="default-src 'none'"><b class="account">Ada</b>{Ticket}
            """);
        using var runner = new BrowserTriggerRunner();
        var source = TicketSite(server, """
            const list = [...document.querySelectorAll("article")].map(el => ({ key: el.dataset.id, url: "#" + el.dataset.id, fields: { title: el.innerText, open: document.visibilityState === "visible" } }));
            return { items: list, complete: true };
            """, """
            if (input.ticket !== "7") throw new Error("No such ticket.");
            document.querySelector("button").disabled = true;
            return document.querySelector("button").disabled;
            """);
        Assert.Equal(("Ada", null), await new SourceBrowser(runner).IdentifyAsync(source, ct));
        var result = await new SourceBrowser(runner).QueryAsync(source, Ada, new(Ada.Id, "queue"), ct);
        var item = Assert.Single(source.Operation("queue").ReadPage(result).Items);
        Assert.Equal(("7", $"{source.Origin}/tickets#7", "Crash", true), (item.Key, item.Url, item.Fields["title"].GetString(), item.Fields["open"].GetBoolean()));

        await WithBrowserAsync(async browser =>
        {
            Assert.Equal("true", await SourceBrowser.ActAsync(browser, source, Ada, new(Ada.Id, "close", """{"ticket":"7"}"""), ct));
            // It ran in a tab of its own, where the user can see it.
            Assert.Equal(2, browser.Tabs.Count);
            Assert.EndsWith("/tickets", browser.CurrentUrl);
            var unclear = await Assert.ThrowsAsync<SourceException>(() => SourceBrowser.ActAsync(browser, source, Ada, new(Ada.Id, "close", """{"ticket":"8"}"""), ct));
            Assert.StartsWith("close failed: No such ticket. close may still have happened", unclear.Message);
        }, ct);
    });

    [SkippableFact]
    public Task AnActionStaysInItsOwnTabAndCanBeStoppedUntilItRuns() => RunAsync(async ct =>
    {
        Action opening = () => { };
        using var server = Serve(_ =>
        {
            opening();
            return $"<!doctype html><title>Open</title><b class='account'>Ada</b>{Ticket}";
        });
        var source = TicketSite(server, "", "document.title = 'Closed'; return true;");
        var close = new SourceCall(Ada.Id, "close", """{"ticket":"7"}""");
        await WithBrowserAsync(async browser =>
        {
            // The user goes back to another tab while the action's page loads.
            var other = browser.ActiveTabId;
            opening = () => browser.ManageTabsAsync("switch", other).Wait(ct);
            Assert.Equal("true", await SourceBrowser.ActAsync(browser, source, Ada, close, ct));
            Assert.Equal(other, browser.ActiveTabId);
            Assert.Equal("Closed", browser.Tabs.Single(tab => tab.Id != other).Title);

            using var stop = new CancellationTokenSource();
            opening = stop.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SourceBrowser.ActAsync(browser, source, Ada, close, stop.Token));
            Assert.Equal("Open", browser.Tabs.Single(tab => tab.IsActive).Title);
        }, ct);
    });

    internal static async Task WithBrowserAsync(Func<BrowserService, Task> use, CancellationToken ct, BrowserService? shared = null)
    {
        var window = new Window { Width = 800, Height = 600, ShowActivated = false };
        window.Show();
        var browser = shared ?? new BrowserService();
        try
        {
            browser.SetBounds(0, 0, 760, 560);
            browser.SetControllerVisible(true);
            await browser.InitializeAsync(window.TryGetPlatformHandle()!.Handle).WaitAsync(ct);
            await use(browser);
        }
        finally
        {
            if (shared is null) await browser.DisposeAsync();
            window.Close();
        }
    }

    [SkippableFact]
    public Task AReadOnlyEverAnswersForItsOwnAccountAndSaysWhatWentWrong() => RunAsync(async ct =>
    {
        var page = $"<b class='account'>Ada</b>{Ticket}";
        using var server = Serve(path => path == "/elsewhere" ? "Elsewhere" : page);
        using var runner = new BrowserTriggerRunner();
        async Task<SourceException> Fails(string script) => await Assert.ThrowsAsync<SourceException>(() =>
            new SourceBrowser(runner).QueryAsync(TicketSite(server, script), Ada, new(Ada.Id, "queue"), ct));
        const string empty = "return { items: [], complete: true };";

        Assert.Equal("queue failed: The list moved.", (await Fails("throw new Error('The list moved.');")).Message);
        Assert.Contains("Timed out waiting for .gone", (await Fails("await ctx.waitFor('.gone', 200);")).Message);
        Assert.Contains("It must stay in the page it starts on", (await Fails("location.href = '/elsewhere'; await ctx.wait(() => false);")).Message);
        Assert.Contains("SyntaxError", (await Fails("return {;")).Message);
        Assert.False((await Fails("return {;")).NeedsSignIn);

        // Someone else, or a login that ran out, during the read or before it.
        Assert.True((await Fails("document.querySelector('.account').innerText = 'Bob';" + empty)).NeedsSignIn);
        page = "<b class='account'>Bob</b>";
        Assert.True((await Fails(empty)).NeedsSignIn);
        page = "<form><input type='password'></form>";
        Assert.True((await Fails(empty)).NeedsSignIn);

        // A site renews a login by way of its login page. Only someone who has to sign in stays there.
        var renews = true;
        using var login = Serve(_ =>
        {
            if (!renews) return "<h1>Sign in</h1>";
            page = "<b class='account'>Ada</b>";
            return $"<script>setTimeout(() => location.href = 'http://127.0.0.1:{server.Port}/tickets', 100)</script>";
        });
        page = RedirectTo + $"http://localhost:{login.Port}/";
        await new SourceBrowser(runner).QueryAsync(TicketSite(server, empty), Ada, new(Ada.Id, "queue"), ct);
        renews = false;
        page = RedirectTo + $"http://localhost:{login.Port}/";
        Assert.True((await Fails(empty)).NeedsSignIn);
    });

    [SkippableFact]
    public Task GmailListsSearchesPagesAndReads() => RunAsync(async ct =>
    {
        var page = Mailbox;
        using var server = Serve(_ => page);
        using var runner = new BrowserTriggerRunner();
        var gmail = At(SourceTests.Gmail, server);
        var account = await new SourceBrowser(runner).IdentifyAsync(gmail, ct);
        Assert.Equal("ada@example.com", account.Account);
        var ada = new SourceConnection(Guid.NewGuid(), "gmail", account.Account);
        async Task<SourcePage> Search(string? query, string? cursor = null, long? since = null) => gmail.Operation("search").ReadPage(await new SourceBrowser(runner)
            .QueryAsync(gmail, ada, new(ada.Id, "search", query is null ? null : JsonSerializer.Serialize(new { query }), cursor, since?.ToString()), ct));

        var inbox = await Search(null);
        Assert.Equal((50, false, "2"), (inbox.Items.Length, inbox.Complete, inbox.Cursor));
        var crash = inbox.Items[3];
        Assert.Equal(("m3", $"{gmail.Origin}/mail/#all/m3"), (crash.Key, crash.Url));
        Assert.Equal(("Crash report", "casey <casey@example.com>"), (crash.Fields["subject"].GetString(), crash.Fields["participants"].GetString()));
        Assert.All(inbox.Items, item => Assert.Equal((item == crash, item == crash), (item.Fields["unread"].GetBoolean(), item.Fields["attachment"].GetBoolean())));
        var rest = await Search(null, "2");
        Assert.Equal((10, true, "m50"), (rest.Items.Length, rest.Complete, rest.Items[0].Key));
        Assert.Equal("m3", Assert.Single((await Search("subject:crash report")).Items).Key);
        Assert.Equal("m3", Assert.Single((await Search("is:unread")).Items).Key);
        Assert.Equal(1, gmail.Operation("unread").ReadValue(await new SourceBrowser(runner).QueryAsync(gmail, ada, new(ada.Id, "unread"), ct)).GetInt32());
        var second = await Search("digest", "2");
        Assert.Equal((9, true), (second.Items.Length, second.Complete));
        Assert.Equal((0, true), ((await Search("from:nobody")).Items.Length, (await Search("from:nobody")).Complete));

        async Task<(string?, string?)> Read(string conversation)
        {
            var message = gmail.Operation("read").ReadValue(await new SourceBrowser(runner)
                .QueryAsync(gmail, ada, new(ada.Id, "read", $$"""{"conversation":"{{conversation}}"}"""), ct));
            return (message.GetProperty("sender").GetString(), message.GetProperty("body").GetString());
        }
        Assert.Equal(("casey@example.com", "It fails with error code SKY-407."), await Read("m3"));

        // A job asks for what came since its last check. What the user answered in the same conversation isn't news.
        const long start = 1_800_000_000;
        page = Mailbox.Replace("/*new mail*/", """clock = 5; receive("n1", "noy@example.com", "Dinner", 1, "Tonight?"); receive("n2", me, "Dinner", 3, "Yes!");""");
        var news = await Search("from:noy@example.com OR from:casey@example.com", since: start);
        Assert.Equal("n2", Assert.Single(news.Items).Key);
        Assert.Equal((start + 5 * 60 - 15).ToString(), news.Checkpoint);
        Assert.Equal(("ada@example.com", "Yes!"), await Read("n2"));
        Assert.Empty((await Search("from:noy@example.com", since: start + 2 * 60)).Items);
        Assert.Empty((await Search(null, since: start + 2 * 60)).Items);
        Assert.Empty((await Search("dinner", since: start + 2 * 60)).Items);
        page = Mailbox.Replace("/*new mail*/", """receive("n3", "noy@example.com", "Call me", 1);""");
        Assert.Equal(("noy@example.com", ""), await Read("n3"));
    });

    [SkippableFact]
    public Task GmailActionsLeaveDraftsForReviewAndOnlyClaimWhatGmailConfirms() => RunAsync(async ct =>
    {
        var page = Mailbox;
        using var server = Serve(_ => page);
        var chat = new Chat();
        var ada = new SourceConnection(Guid.NewGuid(), "mail", "ada@example.com");
        var store = new DataStore(new AppData { Chats = [chat], Sources = [At(SourceTests.Gmail, server, "mail")], SourceConnections = [ada] });
        using var jobs = new BackgroundJobService(store, new ChatEventHub(), (_, _, _) => throw new InvalidOperationException());
        using var vm = new ChatViewModel(store, TestCopilot.Shared) { CurrentChat = chat, GetBackgroundJobService = () => jobs };
        await WithBrowserAsync(async browser =>
        {
            var act = ChatViewModelAgentRoutingTests.InvokeBuildCustomTools(vm, chatId: chat.Id).Single(tool => tool.Name == "act_on_source");
            async Task<string> Act(string operation, object args)
            {
                var result = await act.InvokeAsync(new() { ["provider"] = "mail", ["operation"] = operation, ["args"] = JsonSerializer.SerializeToElement(args) }, ct);
                return Assert.IsType<ToolResultAIContent>(result).Result.TextResultForLlm!;
            }
            static void Worked(string answer) => Assert.Contains(" worked. ", answer);
            Task<string> Page(string script) => browser.EvaluateAsync("return " + script);
            const string body = "First line\n<b>Plain text</b> & \"quotes\"";
            var mail = new { to = "casey@example.com", subject = "About the crash", body };

            Worked(await Act("draft", mail));
            Assert.Equal(("casey@example.com", "About the crash", ""), (await Page("document.querySelector('[role=dialog] [data-hovercard-id]').innerText"),
                await Page("document.querySelector('[name=subjectbox]').value"), await Page("document.querySelector('[role=alert]').innerText")));
            // The signature stays, below the text.
            var written = await Page("document.querySelector('.Am').innerText");
            Assert.StartsWith(body, written);
            Assert.EndsWith("Ada Lovelace", written);
            Worked(await Act("send", mail));
            Assert.StartsWith("Nachricht gesendet.", await Page("document.querySelector('[role=alert]').innerText"));
            Worked(await Act("draft_reply", new { conversation = "m3", body = "Thanks" }));
            Assert.Equal("Thanks", (await Page("document.querySelector('[role=main] .Am').innerText")).Trim());
            Worked(await Act("archive", new { conversation = "m3" }));

            page = Mailbox.Replace("confirmed('Nachricht gesendet.')", "document.querySelector('[role=alert]').innerText = 'Wird gesendet…'");
            Assert.Contains("couldn't confirm that it worked", await Act("send", mail));
        }, ct, vm.GetOrCreateBrowserService(chat.Id));
    });

    [SkippableFact]
    public Task SigningInOnTheSitesOwnPageConnectsTheAccountAJobThenWatches() => RunAsync(async ct =>
    {
        string? page = null;
        const string signIn = """
            <!doctype html><title>Sign in</title><input type="password">
            <script>setInterval(async () => { if (await (await fetch("/signed-in")).text() === "yes") location.href = "/mail/"; }, 100);</script>
            """;
        using var server = Serve(path => path == "/signed-in" ? page is null ? "no" : "yes" : page is null ? signIn : path == "/mail/" ? RedirectTo + "/mail/u/1/" : page);
        var mail = At(SourceTests.Gmail, server, "mail");
        var chat = new Chat();
        var store = new DataStore(new AppData { Chats = [chat], Sources = [mail] });
        var delivered = new List<string>();
        using var jobs = new BackgroundJobService(store, new ChatEventHub(), (_, context, _) =>
        {
            delivered.Add(context);
            return Task.CompletedTask;
        });
        Assert.Null(await jobs.Sources.TryConnectAsync(mail, ct));

        var login = new SourceLogin(jobs.Sources.Catalog, mail);
        var view = new SourceSignInView(login, store);
        var window = new Window { Content = view, Width = 780, Height = 600, ShowActivated = false };
        window.Show();
        try
        {
            var confirm = view.FindControl<Button>("SignInContinue")!;
            var error = view.FindControl<TextBlock>("SignInError")!;
            async Task Until(Func<bool> done) { while (!done()) await Task.Delay(25, ct); }
            // Continuing before signing in says so and leaves the page open.
            await Until(() => confirm.IsEnabled);
            new ButtonAutomationPeer(confirm).Invoke();
            await Until(() => error.IsVisible);
            Assert.False(login.Completion.IsCompleted);
            page = Mailbox;
            await Until(() => !error.IsVisible);
            new ButtonAutomationPeer(confirm).Invoke();
            var account = Assert.IsType<SourceConnection>(await login.Completion.WaitAsync(ct));
            Assert.Equal(("ada@example.com", "/mail/u/1/"), (account.Account, account.Path));
            window.Content = null;

            var job = new BackgroundJob
            {
                ChatId = chat.Id, TriggerType = "source", IntervalMinutes = 5,
                Watch = new(Guid.NewGuid(), [new(account.Id, "search", Event: "created", Filter: """{"field":"subject","operator":"contains","value":"crash"}""")])
            };
            store.AddBackgroundJob(job);
            async Task<string> Check()
            {
                var runs = job.RunCount;
                job.NextRunAt = DateTimeOffset.UtcNow.AddSeconds(-1);
                await jobs.RunDueJobsNowAsync(ct);
                await Until(() => job.RunCount > runs && !job.IsRunning);
                return job.LastRunStatus;
            }
            Assert.Equal(BackgroundJobRunStatuses.Skipped, await Check());
            page = Mailbox.Replace("/*new mail*/", """
                clock = 5; receive("n1", "bo@example.com", "Crash on exit", 3); receive("n2", "bo@example.com", "Lunch", 4);
                """);
            Assert.Equal(BackgroundJobRunStatuses.Completed, await Check());
            Assert.Contains("Crash on exit", Assert.Single(delivered));
            Assert.DoesNotContain("Lunch", delivered[0]);
            Assert.Equal(BackgroundJobRunStatuses.Skipped, await Check());
        }
        finally { window.Close(); }
    });
}
#endif
