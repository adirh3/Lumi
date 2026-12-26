#if WINDOWS
using System.Text.Json;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.Services.Sources;
using Xunit;
using static Lumi.Tests.SourceBrowserTests;

namespace Lumi.Tests;

/// <summary>The sources that come with Lumi, in the real browser against pages that behave as the real sites were observed to.</summary>
[Collection(nameof(NativeWindowTestSession))]
public sealed class BuiltInSourceBrowserTests(NativeWindowTestSession session)
{
    private sealed class Site(Source source, RemoteHttpListener server, BrowserTriggerRunner runner, CancellationToken ct)
    {
        private readonly Source _source = At(source, server);
        private readonly SourceBrowser _browser = new(runner);
        private SourceConnection? _me;

        internal async Task<SourceConnection> ConnectAsync()
        {
            var (account, path) = await _browser.IdentifyAsync(_source, ct);
            return _me = new(Guid.NewGuid(), _source.Id, account, path);
        }

        internal async Task<JsonElement> RunAsync(string operation, object? args = null, string? cursor = null, string? checkpoint = null)
        {
            var bound = _source.Operation(operation).Bind(JsonSerializer.SerializeToElement(args ?? new { }).EnumerateObject().ToDictionary(arg => arg.Name, arg => arg.Value));
            var me = _me ?? await ConnectAsync();
            return _source.Operation(operation).ReadValue(await _browser.QueryAsync(_source, me, new(me.Id, operation, bound, cursor, checkpoint), ct));
        }

        internal async Task<SourcePage> ListAsync(string operation, object? args = null, string? cursor = null, string? checkpoint = null)
        {
            var bound = _source.Operation(operation).Bind(JsonSerializer.SerializeToElement(args ?? new { }).EnumerateObject().ToDictionary(arg => arg.Name, arg => arg.Value));
            var me = _me ?? await ConnectAsync();
            return _source.Operation(operation).ReadPage(await _browser.QueryAsync(_source, me, new(me.Id, operation, bound, cursor, checkpoint), ct));
        }
    }

    private Task RunAsync(string source, Func<string, string> page, Func<Site, Task> test) => SourceBrowserTests.RunAsync(session, async ct =>
    {
        using var server = Serve(page);
        using var runner = new BrowserTriggerRunner();
        await test(new(SourceTests.BuiltIn(source), server, runner, ct));
    }, TimeSpan.FromSeconds(90));

    private static string[] Texts(SourcePage page, string field) => [.. page.Items.Select(item => item.Fields.GetValueOrDefault(field).ToString())];

    /// <summary>
    /// Google Calendar changes page with its address and shows at most 200 events of a search, each day it takes. Times of
    /// a repeating event share the start of their id.
    /// </summary>
    internal const string Calendar = """
        <!doctype html><meta charset="utf-8"><title>Calendar</title>
        <header><a href="https://accounts.google.com/" aria-label="Google Account: Ada (ada@example.com)">Account</a></header>
        <main id="page"></main>
        <script>
          const page = document.getElementById("page"), pad = n => String(n).padStart(2, "0");
          const day = n => { const d = new Date(); d.setHours(12, 0, 0, 0); d.setDate(d.getDate() + n); return d; };
          const compact = d => `${d.getFullYear()}${pad(d.getMonth() + 1)}${pad(d.getDate())}`;
          const eid = (id, calendar = "ada@example.com") => btoa(`${id} ${calendar}`).replace(/=+$/, "");
          const events = [{ id: eid("trip"), days: [2, 3, 4], title: "Trip", time: "All day" }, { id: eid("20270101_x", "en.il#holiday@v"), days: [5], title: "Holiday", time: "All day" },
            { id: eid("dentist"), days: [300], title: "Dentist", time: "10:00 – 11:00", place: "Main street 1" }];
          for (let i = 0; i < 366; i++) events.push({ id: eid(`standup_${compact(day(i))}T080000Z`), days: [i], title: "Standup", time: "8:00 – 8:15" });
          function search(q, start, end) {
            page.innerHTML = `<div role="main" data-inprogress="true"></div>`;
            const list = page.firstChild;
            list.dataset.query = JSON.stringify(["", q, "", "", "", start, end]);
            setTimeout(() => {
              const found = events.filter(e => e.title.toLowerCase().includes(q.toLowerCase()) && e.days.some(n => compact(day(n)) >= start && compact(day(n)) <= end))
                .sort((a, b) => a.days[0] - b.days[0]).slice(0, 200);
              const shown = [...new Set(found.flatMap(e => e.days))].sort((a, b) => a - b);
              list.innerHTML = shown.map(n => { const d = day(n); return `<div role="rowgroup" data-datekey="${(d.getFullYear() - 1970 << 9) + (d.getMonth() + 1 << 5) + d.getDate()}">` + found.filter(e => e.days.includes(n)).map(e =>
                `<div data-eventchip data-eventid="${e.id}"><div role="gridcell">${e.time}</div><div role="gridcell"><div role="button">${e.title}</div>${e.place ? `<div>${e.place}</div>` : ""}</div><div role="gridcell">Calendar: Ada, Accepted</div></div>`).join("") + "</div>"; }).join("");
              list.dataset.inprogress = "false";
            }, 150);
          }
          function show() {
            const [, name, query] = (location.pathname + location.search).match(/\/r\/(\w+)(\?.*)?$/) || [], params = new URLSearchParams(query);
            if (name === "search") return search(params.get("q") || "", params.get("start") || "", params.get("end") || "");
            page.innerHTML = `<div role="main"></div>`;
            if (name === "eventedit") setTimeout(() => page.firstChild.innerHTML = `<input value="${params.get("text")}"><p>${params.get("dates")} ${params.get("add")}</p>`, 100);
            const event = events.find(e => e.id === params.get("eid"));
            if (name === "event" && event) setTimeout(() => page.insertAdjacentHTML("beforeend", `<div role="dialog"><button>Close</button><i aria-hidden="true">place</i>
              <div id="xDetDlgWhen"><span role="heading">${event.title}</span><div>${event.time}</div></div><div>Guests: Casey</div></div>`), 100);
          }
          addEventListener("popstate", show);
          show();
        </script>
        """;

    [SkippableFact]
    public Task GoogleCalendarListsEveryTimeInARangeAndEachPlanOnceForJobs() => RunAsync("google-calendar",
        path => path == "/calendar/" ? RedirectTo + "/calendar/u/1/r" : Calendar, async calendar =>
    {
        var me = await calendar.ConnectAsync();
        Assert.Equal(("ada@example.com", "/calendar/u/1/"), (me.Account, me.Path));
        var today = DateTime.Today;
        var week = await calendar.ListAsync("events", new { first_day = $"{today.AddDays(1):yyyy-MM-dd}", last_day = $"{today.AddDays(3):yyyy-MM-dd}T00:00:00" });
        Assert.Equal(["Standup", "Trip", "Standup", "Standup"], Texts(week, "title"));
        Assert.Equal(today.AddDays(2), week.Items[1].Fields["date"].GetDateTime());
        Assert.True(week.Complete);
        Assert.False((await calendar.ListAsync("events", new { last_day = $"{today.AddDays(330):yyyy-MM-dd}" })).Complete);
        Assert.Contains("Write days as", (await Assert.ThrowsAsync<SourceException>(() => calendar.ListAsync("events", new { first_day = "tomorrow" }))).Message);
        Assert.Empty((await calendar.ListAsync("events", new { query = "nothing" })).Items);
        // Someone who looks for an event rarely knows its month.
        Assert.Equal("Dentist", Assert.Single(Texts(await calendar.ListAsync("events", new { query = "dentist" }), "title")));

        // The dentist comes long after the first 200 events. Holidays aren't plans.
        var plans = await calendar.ListAsync("upcoming");
        Assert.Equal(["Standup", "Trip", "Dentist"], Texts(plans, "title"));
        Assert.True(plans.Complete);
        Assert.Equal(("Main street 1", "Ada, Accepted"), (plans.Items[2].Fields["location"].GetString(), plans.Items[2].Fields["calendar"].GetString()));
        Assert.Equal("Dentist\n10:00 – 11:00\nGuests: Casey", (await calendar.RunAsync("read", new { @event = plans.Items[2].Key })).GetString());
        // The id of a repeating event doesn't change as its times pass.
        Assert.NotEqual(week.Items[0].Key, plans.Items[0].Key);
    });

    /// <summary>
    /// Outlook's page asks its own servers with a login that its search service takes too. That service answers with 25
    /// messages at a time, and only the first ones.
    /// </summary>
    internal const string Outlook = """
        <!doctype html><title>Outlook</title><div id="page"></div>
        <script>
          localStorage.setItem("olk-BootDiagnostics", JSON.stringify({ upn: "Ada@example.com" }));
          const at = minutes => new Date(1.8e12 + minutes * 60_000).toISOString(), mail = [];
          for (let i = 0; i < 40; i++) mail.push({ id: "AQ/" + i, from: i === 3 ? "casey" : "news", subject: i === 3 ? "Crash report" : "Digest " + i, at: at(-i), read: i > 1 });
          /*new mail*/
          window.fetch = async (address, options) => {
            if (!address.startsWith("/searchservice/")) return new Response("{}");
            const { Query, Filter, From } = JSON.parse(options.body).EntityRequests[0];
            if (options.headers.authorization !== "login" || options.headers["x-anchormailbox"] !== "ada" || From || !Query.QueryString) return new Response("", { status: 400 });
            const limit = sign => Query.QueryString.match(new RegExp(`received${sign}=(\\S+)`))?.[1], word = Query.QueryString.match(/\((.*?)\)/)[1].toLowerCase();
            const found = Filter.Or[0].Term.DistinguishedFolderName !== "inbox" ? [] : mail.filter(m => (word === "*" || word === "isread:no" && !m.read || (m.subject + m.from).toLowerCase().includes(word))
              && (!limit(">") || m.at >= limit(">")) && (!limit("<") || m.at <= limit("<")));
            const Results = found.slice(0, 25).map(m => ({ Source: { ItemId: { Id: m.id }, Subject: m.subject, From: { EmailAddress: { Name: m.from, Address: m.from + "@example.com" } }, DisplayTo: "Ada",
              Preview: "Preview of " + m.subject, DateTimeReceived: m.at, IsRead: m.read, HasAttachments: false } }));
            return new Response(JSON.stringify({ EntitySets: [{ ResultSets: [{ Results, Total: found.length, MoreResultsAvailable: found.length > 25 }] }] }), { headers: { date: new Date(at(10)).toUTCString() } });
          };
          setInterval(() => fetch("/owa/service.svc", { headers: { authorization: "login", "x-anchormailbox": "ada" } }), 100);
          const shown = mail.find(m => m.id === decodeURIComponent(location.pathname.split("/read/")[1] || ""));
          if (shown) setTimeout(() => document.getElementById("page").innerHTML = `<div id="UniqueMessageBody_1">Body of ${shown.subject}</div>
            <button role="menuitem" onclick="this.insertAdjacentHTML('afterend', '<div role=textbox contenteditable=true style=height:20px></div>')"><i data-icon-name="ArrowReplyRegular"></i>Reply</button>`, 100);
          if (location.pathname.endsWith("/compose")) setTimeout(() => document.getElementById("page").innerHTML =
            `<div role="textbox" contenteditable="true">${new URLSearchParams(location.search).get("body").replace("\n", "<br>")}</div>`, 100);
        </script>
        """;

    [SkippableFact]
    public Task OutlookPagesByTimeFindsNewMailAndWritesDrafts()
    {
        var page = Outlook;
        return RunAsync("outlook", _ => page, async outlook =>
        {
            Assert.Equal("ada@example.com", (await outlook.ConnectAsync()).Account);
            var inbox = await outlook.ListAsync("search");
            Assert.Equal((25, false, 40), (inbox.Items.Length, inbox.Complete, inbox.Total));
            Assert.Equal(("AQ/3", "Crash report", "casey <casey@example.com>"), (inbox.Items[3].Key, inbox.Items[3].Fields["subject"].GetString(), inbox.Items[3].Fields["sender"].GetString()));
            Assert.EndsWith("/mail/0/deeplink/read/AQ%2F3", inbox.Items[3].Url);
            Assert.Equal(["true", "true", "false"], Texts(inbox, "unread").Take(3).Select(text => text.ToLowerInvariant()));
            // The next page starts with the last message of this one, which its reader knows by its key.
            var rest = await outlook.ListAsync("search", cursor: inbox.Cursor);
            Assert.Equal((16, true, "AQ/24"), (rest.Items.Length, rest.Complete, rest.Items[0].Key));
            Assert.Equal("AQ/3", Assert.Single((await outlook.ListAsync("search", new { query = "crash" })).Items).Key);
            Assert.Empty((await outlook.ListAsync("search", new { folder = "Sent" })).Items);
            Assert.Contains("folder is one of inbox", (await Assert.ThrowsAsync<SourceException>(() => outlook.ListAsync("search", new { folder = "spam" }))).Message);

            page = Outlook.Replace("/*new mail*/", """mail.unshift({ id: "AQ/new", from: "noy", subject: "Dinner", at: at(8), read: false });""");
            Assert.Equal("AQ/new", Assert.Single((await outlook.ListAsync("search", checkpoint: inbox.Checkpoint)).Items).Key);

            Assert.Equal("Body of Crash report", (await outlook.RunAsync("read", new { message = "AQ/3" })).GetString());
            Assert.True((await outlook.RunAsync("draft", new { to = "noy@example.com", subject = "Hi", body = "One & two\nthree" })).GetBoolean());
            Assert.True((await outlook.RunAsync("draft_reply", new { message = "AQ/3", body = "Thanks\nAda" })).GetBoolean());
        });
    }

    /// <summary>
    /// WhatsApp loads the parts of its page by name, and shows its list before the recent messages of its chats are in
    /// memory. A person goes by an id that hides their number, which their contact knows.
    /// </summary>
    internal const string WhatsApp = """
        <!doctype html><meta charset="utf-8"><title>WhatsApp</title><div id="pane-side"></div><div id="popup"></div><footer></footer>
        <script>
          const id = (user, server) => ({ user, isGroup: () => server === "g.us", toString: () => `${user}@${server}` }), list = items => ({ getModelsArray: () => items });
          const person = (user, number, about) => ({ id: id(user, "lid"), phoneNumber: id(number, "c.us"), ...about });
          const noy = person("11", "972501111111", { name: "Noy" }), dan = person("22", "972502222222", { pushname: "Dan" }), stranger = person("33", "972503333333", { displayNameLID: "+972∙∙∙∙33" });
          const base = 1_800_000_000, mine = { fromMe: true, toString: () => "mine" };
          const chat = (about, t, unreadCount, messages) => ({ t, unreadCount, muteExpiration: 0, ...about, msgs: list([]),
            isUnreadMsg(message) { return this.later.filter(m => !m.id.fromMe).indexOf(message) < unreadCount; },
            later: messages.map((m, i) => ({ id: { fromMe: false, toString: () => about.formattedTitle + m.body }, type: "chat", t: t - i * 60, ...m })) });
          const chats = [
            chat({ id: id("99", "g.us"), formattedTitle: "Family", muteExpiration: -1 }, base - 600, 2, [{ author: dan.id, body: "Dinner at 8?" },
              { author: stranger.id, type: "image", mimetype: "image/jpeg", body: "a thumbnail", caption: "The cake" }, { author: dan.id, type: "call_log" }]),
            chat({ id: noy.id, contact: noy, formattedTitle: "Noy" }, base, 0, [{ id: mine, body: "On my way" }, { body: "When are you home?" }]),
            chat({ id: id("88", "g.us"), formattedTitle: "Old team", archive: true }, base - 900, 1, [{ author: dan.id, body: "Reunion?" }]),
            chat({ id: dan.id, contact: dan, formattedTitle: "Locked", isLocked: true }, base, 1, [{ body: "Secret" }]) /*new chat*/];
          const parts = { WAWebUserPrefsMeUser: { getMaybeMePnUser: () => id("972500000000", "c.us") }, WAWebSocketModel: { Socket: { hasSynced: false } },
            WAWebCollections: { Msg: list([]), Chat: list(chats), Contact: { get: wanted => [noy, dan, stranger].find(p => p.id === wanted) } } };
          setTimeout(() => window.require = name => { if (!parts[name]) throw new Error("Unknown module"); return parts[name]; }, 80);
          setTimeout(() => { parts.WAWebSocketModel.Socket.hasSynced = true; document.getElementById("pane-side").innerHTML = "<div role=row>Family</div>"; }, 200);
          setTimeout(() => { for (const c of chats) c.msgs = list(c.later); parts.WAWebCollections.Msg = list(chats.flatMap(c => c.later)); }, 500);
          const link = new URLSearchParams(location.search), number = (link.get("phone") || "").replace(/\D/g, "");
          if (number) setTimeout(() => number === "972501111111" ? document.querySelector("footer").innerHTML = `<div contenteditable="true">${link.get("text")}</div>`
            : document.getElementById("popup").innerHTML = `<div data-testid="popup-contents">The number +${number} isn't on WhatsApp.</div>`, 300);
        </script>
        """;

    [SkippableFact]
    public Task WhatsAppListsWhatOthersWroteWithoutHiddenChatsAndPreparesAMessage()
    {
        var page = WhatsApp;
        return RunAsync("whatsapp", _ => page, async whatsapp =>
        {
            Assert.Equal("+972500000000", (await whatsapp.ConnectAsync()).Account);
            var messages = await whatsapp.ListAsync("messages");
            Assert.Equal(["When are you home?", "Dinner at 8?", "The cake"], Texts(messages, "text"));
            Assert.Equal(["Noy", "Dan", "+972∙∙∙∙33"], Texts(messages, "sender"));
            Assert.Equal(["text", "text", "photo"], Texts(messages, "kind"));
            Assert.Equal(("+972501111111", false), (messages.Items[0].Fields["phone"].GetString(), messages.Items[0].Fields["muted"].GetBoolean()));
            Assert.Equal("When are you home?", Assert.Single(Texts(await whatsapp.ListAsync("messages", new { chat = "+97250111" }), "text")));
            Assert.Equal(["Dinner at 8?", "The cake"], Texts(await whatsapp.ListAsync("messages", new { unread = true }), "text"));
            Assert.Equal("Reunion?", Assert.Single(Texts(await whatsapp.ListAsync("messages", new { chat = "old team" }), "text")));

            var chats = await whatsapp.ListAsync("chats");
            Assert.Equal(["Noy", "Family"], Texts(chats, "name"));
            Assert.Equal(["0", "2"], Texts(chats, "unread"));
            Assert.True(chats.Complete);
            Assert.Equal("Family", Assert.Single(Texts(await whatsapp.ListAsync("chats", new { unread = true }), "name")));
            Assert.Equal("When are you home?", Assert.Single(Texts(await whatsapp.ListAsync("messages", new { chat = chats.Items[0].Key }), "text")));

            page = WhatsApp.Replace("/*new chat*/", """, chat({ id: dan.id, contact: dan, formattedTitle: "Dan" }, base + 300, 1, [{ body: "Hi" }])""");
            Assert.Equal("Hi", Assert.Single(Texts(await whatsapp.ListAsync("messages", checkpoint: "1800000000"), "text")));

            Assert.True((await whatsapp.RunAsync("draft", new { phone = "+972501111111", text = "Soon & hungry" })).GetBoolean());
            Assert.Contains("isn't on WhatsApp", (await Assert.ThrowsAsync<SourceException>(() => whatsapp.RunAsync("draft", new { phone = "+123", text = "Hi" }))).Message);
        });
    }

    internal static string YouTube(string path) => path switch
    {
        "/@casey" => """<link rel="alternate" type="application/rss+xml" href="/feeds/videos.xml?channel_id=UC1">""",
        "/feeds/videos.xml" => """
            <?xml version="1.0"?><feed xmlns:yt="http://www.youtube.com/xml/schemas/2015" xmlns:media="http://search.yahoo.com/mrss/" xmlns="http://www.w3.org/2005/Atom">
            <title>Casey</title><entry><yt:videoId>v2</yt:videoId><title>A &amp; B</title><link rel="alternate" href="https://www.youtube.com/watch?v=v2"/><author><name>Casey</name></author>
            <published>2026-12-21T22:27:23+00:00</published><media:group><media:description>How lighthouses work</media:description></media:group></entry></feed>
            """,
        "/results" => """
            <script>var ytInitialData = {"contents": [{"videoRenderer": {"videoId": "v1", "title": {"runs": [{"text": "First "}, {"text": "video"}]}, "lengthText": {"simpleText": "3:33"},
              "ownerText": {"runs": [{"text": "Casey", "navigationEndpoint": {"browseEndpoint": {"canonicalBaseUrl": "/@casey"}}}]}}}, {"adRenderer": {"title": "Ad"}}]};</script>
            """,
        "/watch" => """
            <script>var ytInitialPlayerResponse = {"videoDetails": {"shortDescription":"Line \"one\"\nLine two"}}; run();</script>
            <div><meta itemprop="name" content="First video"><span itemprop="author"><link itemprop="name" content="Casey"></span><meta itemprop="datePublished" content="2026-12-20T10:00:00Z"></div>
            """,
        _ => "User-agent: *"
    };

    [SkippableFact]
    public Task YouTubeFollowsAChannelSearchesAndReadsWithoutAnAccount() => RunAsync("youtube", YouTube, async youtube =>
    {
        Assert.Equal("127.0.0.1", (await youtube.ConnectAsync()).Account);
        var video = Assert.Single((await youtube.ListAsync("videos", new { channel = "@casey" })).Items);
        Assert.Equal(("v2", "https://www.youtube.com/watch?v=v2", "A & B", "How lighthouses work"), (video.Key, video.Url, video.Fields["title"].GetString(), video.Fields["description"].GetString()));
        var found = Assert.Single((await youtube.ListAsync("search", new { query = "first" })).Items);
        Assert.Equal(("v1", "First video", "@casey", "3:33"), (found.Key, found.Fields["title"].GetString(), found.Fields["handle"].GetString(), found.Fields["length"].GetString()));
        var details = await youtube.RunAsync("read", new { video = "v1" });
        Assert.Equal(("First video", "Casey", "Line \"one\"\nLine two"), (details.GetProperty("title").GetString(), details.GetProperty("channel").GetString(), details.GetProperty("description").GetString()));
    });
}
#endif
