// Outlook notes who is signed in for its own diagnostics.
export const account = () => JSON.parse(localStorage.getItem("olk-BootDiagnostics")).upn;

// Mail within Outlook itself can come with an internal address instead of an email address.
const person = who => who?.Address?.includes("@") ? `${who.Name} <${who.Address}>` : who?.Name;

const folders = { inbox: "inbox", sent: "sentitems", archive: "archive", junk: "junkemail", all: "msgfolderroot" };

// Outlook only draws the messages in view, so this asks its search service, with the login of a request the page makes itself.
export async function search(ctx, { query = "", folder = "inbox" }) {
    const within = folders[folder.toLowerCase()];
    if (!within) throw new Error("folder is one of " + Object.keys(folders).join(", ") + ".");
    const send = window.fetch;
    let login;
    window.fetch = function (address, options) {
        const headers = new Headers(options?.headers ?? address.headers);
        if (headers.has("authorization")) login ??= headers;
        return send.apply(this, arguments);
    };
    if (!await ctx.wait(() => login)) throw new Error("Outlook didn't load.");

    let wanted = `(${query.trim() || "*"})`;
    if (ctx.checkpoint) wanted += ` AND received>=${ctx.checkpoint}`;
    if (ctx.cursor) wanted += ` AND received<=${ctx.cursor}`;
    const answer = await send("/searchservice/api/v2/query", {
        method: "POST",
        headers: { "content-type": "application/json", authorization: login.get("authorization"), "x-anchormailbox": login.get("x-anchormailbox") },
        body: JSON.stringify({
            Scenario: { Name: "owa.react" }, Cvid: crypto.randomUUID(), TimeZone: "UTC",
            EntityRequests: [{
                EntityType: "Message", ContentSources: ["Exchange"], Filter: { Or: [{ Term: { DistinguishedFolderName: within } }] },
                Query: { QueryString: wanted }, Sort: [{ Field: "Time", SortDirection: "Desc" }], From: 0, Size: 50, EnableTopResults: false
            }]
        })
    });
    if (!answer.ok) throw new Error(`Outlook couldn't search (${answer.status}).`);
    const list = (await answer.json()).EntitySets?.[0]?.ResultSets?.[0];
    const messages = (list?.Results ?? []).map(result => result.Source);
    // What the user wrote isn't news to a job that watches every folder.
    const isNews = message => !ctx.checkpoint || within !== folders.all || message.From?.EmailAddress.Address?.toLowerCase() !== account().toLowerCase();
    return {
        items: messages.filter(isNews).map(message => ({
            key: message.ItemId.Id,
            url: "deeplink/read/" + encodeURIComponent(message.ItemId.Id),
            fields: {
                subject: message.Subject, sender: person(message.From?.EmailAddress), to: message.DisplayTo, preview: ctx.text(message.Preview),
                date: message.DateTimeReceived.slice(0, 19) + "Z", unread: !message.IsRead, attachment: message.HasAttachments
            }
        })),
        complete: !list?.MoreResultsAvailable,
        total: list?.Total,
        // Outlook only counts on within one session, so the next page starts from the time this one ends.
        nextCursor: list?.MoreResultsAvailable ? messages.at(-1).DateTimeReceived : null,
        // By Outlook's clock. New mail takes a moment to turn up in searches, so the next check looks back a little further.
        nextCheckpoint: new Date(Date.parse(answer.headers.get("date")) - 300_000).toISOString()
    };
}

export async function read(ctx) {
    const body = await ctx.waitFor("[id^=UniqueMessageBody]");
    return await ctx.wait(() => body.innerText.trim(), 3000) || "";
}

const editor = (ctx, text) => ctx.wait(() => Array.from(document.querySelectorAll("[role=textbox][contenteditable=true]"))
    .find(box => ctx.visible(box) && ctx.text(box.innerText).includes(ctx.text(text))));

// Outlook fills in a new message from its address.
export async function draft(ctx, { body }) {
    return !!await editor(ctx, body);
}

export async function draft_reply(ctx, { body }) {
    (await ctx.waitFor("[role=menuitem]:has([data-icon-name^=ArrowReply])")).click();
    const reply = await ctx.waitFor("[role=textbox][contenteditable=true]");
    reply.focus();
    document.execCommand("insertText", false, body);
    return !!await editor(ctx, body);
}
