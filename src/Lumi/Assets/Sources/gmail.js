export const account = () => document.querySelector(":is(header, #gb) a[href*='accounts.google.com'][aria-label*='@']")?.getAttribute("aria-label");

const view = '[role="main"]:not([aria-busy="true"])';
const emptyList = ".HBrgMb .LeCudf, td.TC, .aRu";

const need = (found, problem) => {
    if (!found) throw new Error(problem);
    return found;
};
const every = (ctx, parent, selector) => Array.from(parent.querySelectorAll(selector)).filter(ctx.visible);
const only = (ctx, parent, selector) => {
    const found = every(ctx, parent, selector);
    return found.length === 1 ? found[0] : null;
};
const value = (ctx, parent, selector, attribute) => {
    const found = only(ctx, parent, selector);
    return ((attribute ? found?.getAttribute(attribute) : found?.innerText) || "").trim();
};

// A conversation is listed by its latest message, whose id also opens it. An unfinished reply doesn't count as one.
export async function search(ctx, { query = "" }) {
    const inbox = await ctx.waitFor(view), page = ctx.cursor || 1;
    // The time on Gmail's side, since a PC's clock can be off. Gmail answers most addresses from an offline copy, but not this one.
    const now = Date.parse((await fetch("/generate_204", { cache: "no-store" })).headers.get("date")) / 1000;
    // Searching for the inbox gives one list whatever its layout. A search looks at each message, not at conversations, so
    // it can leave out what the user wrote: that isn't news, unless a job asks for it.
    let wanted = query.trim() || "in:inbox";
    if (ctx.checkpoint) wanted = `(${wanted}) after:${ctx.checkpoint}` + (/\b(from|in):/.test(wanted) ? "" : " -from:me");
    location.hash = "#search/" + encodeURIComponent(wanted).replace(/%20/g, "+") + (page > 1 ? "/p" + page : "");
    // Gmail opens a search in a new pane and then fills it.
    const { rows, more, total } = need(await ctx.wait(() => {
        const pane = only(ctx, document, view);
        if (!pane || pane === inbox) return;
        const rows = every(ctx, pane, "tr.zA");
        const [from, to, total] = every(ctx, pane, ".Dj span.ts").map(el => Number(el.textContent.replace(/\D/g, "")));
        if (rows.length ? rows.length === to - from + 1 : only(ctx, pane, emptyList)) return { rows, total, more: rows.length > 0 && to !== total };
    }), "Gmail didn't show the list.");
    return {
        items: rows.map(row => {
            const ids = need(only(ctx, row, "[data-legacy-last-message-id]"), "Gmail shows a conversation without its id.").dataset;
            const key = ids.legacyLastNonDraftMessageId || ids.legacyLastMessageId;
            return {
                key,
                url: "#all/" + key,
                fields: {
                    subject: value(ctx, row, ".bog"), preview: value(ctx, row, ".y2"), date: value(ctx, row, ".xW [title]", "title"),
                    participants: every(ctx, row, ".yW [email]").map(el => `${el.getAttribute("name")} <${el.getAttribute("email")}>`).join(", "),
                    unread: row.matches(".zE"), attachment: !!row.querySelector(".yf img")
                }
            };
        }),
        complete: !more,
        // Gmail only says "many" for most searches.
        total: total || null,
        nextCursor: more ? page + 1 : null,
        // New mail takes a moment to turn up in searches, so the next check looks back a little further.
        nextCheckpoint: now - 15
    };
}

// Gmail counts these in the title of its page, as in "Inbox (1,234) - ada@example.com - Gmail".
export async function unread(ctx) {
    const title = need(await ctx.wait(() => document.title.includes("@") && document.title), "Gmail didn't open its inbox.");
    return Number(title.match(/\(([\d.,\s]+)\)/)?.[1].replace(/\D/g, "") ?? 0);
}

// A conversation shows its earlier messages folded and its latest one open.
async function open(ctx, conversation) {
    await ctx.waitFor(view);
    location.hash = "#all/" + encodeURIComponent(conversation);
    return need(await ctx.wait(() => {
        const latest = every(ctx, document, view + " [data-legacy-message-id]").at(-1);
        return latest?.querySelector(".a3s") && latest;
    }), "Gmail didn't open that conversation.");
}

export async function read(ctx, { conversation }) {
    const message = await open(ctx, conversation);
    // Gmail hides a text that mostly quotes the one before. A message can also have none.
    const body = await ctx.wait(() => message.querySelector(".a3s").innerText.trim(), 1500);
    return { sender: value(ctx, message, ".gD[email]", "email"), date: value(ctx, message, ".g3[title]", "title"), body: body || "" };
}

// Labels are in the user's language, so buttons go by the names in Gmail's own code.
function button(ctx, parent, selector, name) {
    const found = only(ctx, parent, selector);
    need(found && !found.matches(":disabled,[aria-disabled=true]"), `Gmail's ${name} button isn't available.`);
    return found;
}

function fill(el, text) {
    need(el && !el.value, "Gmail's form isn't empty.");
    el.focus({ preventScroll: true });
    if (el.isContentEditable) {
        // The user's signature stays, below the text.
        const written = document.createElement("div");
        written.innerText = text;
        el.prepend(written);
    } else {
        Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el), "value").set.call(el, text);
    }
    el.dispatchEvent(new InputEvent("input", { bubbles: true, data: text, inputType: "insertText" }));
    el.dispatchEvent(new Event("change", { bubbles: true }));
}

const messageBody = '[role="textbox"][contenteditable="true"].Am';
const holds = (ctx, el, text) => ctx.text(el.innerText).startsWith(ctx.text(text));

async function compose(ctx, { to, subject, body }) {
    await ctx.waitFor(view);
    button(ctx, document, '[role="button"].T-I-KE.L3', "Compose").click();
    const form = need(await ctx.wait(() => only(ctx, document, '[role="dialog"]')), "Gmail didn't open a new message.");
    const recipient = await ctx.wait(() => only(ctx, form, "input[peoplekit-id], input[name=to], textarea[name=to]"));
    fill(recipient, to);
    recipient.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", keyCode: 13, bubbles: true }));
    fill(only(ctx, form, "input[name=subjectbox]"), subject);
    fill(only(ctx, form, messageBody), body);
    need(await ctx.wait(() => value(ctx, form, "[data-hovercard-id]", "data-hovercard-id").toLowerCase() === to.toLowerCase()
        && only(ctx, form, "input[name=subjectbox]").value === subject && holds(ctx, only(ctx, form, messageBody), body), 3000),
        "Gmail didn't keep the message as written.");
    return form;
}

export async function draft(ctx, input) {
    return !!await compose(ctx, input);
}

export async function draft_reply(ctx, { conversation, body }) {
    await open(ctx, conversation);
    button(ctx, document, ".bkH", "Reply").click();
    const reply = await ctx.wait(() => only(ctx, document, messageBody));
    fill(reply, body);
    return holds(ctx, reply, body);
}

// Gmail confirms what it did in a passing notice that offers to undo it.
const confirmed = async ctx => !!await ctx.wait(() => only(ctx, document, "[role=alert] #link_undo"), 8000);

export async function send(ctx, input) {
    button(ctx, await compose(ctx, input), ".aoO", "Send").click();
    return confirmed(ctx);
}

export async function archive(ctx, { conversation }) {
    await open(ctx, conversation);
    const archive = button(ctx, document, "[role=button][act='7']", "Archive");
    // Unlike the others, this one only hears the mouse go down and up.
    for (const type of ["mousedown", "mouseup"]) archive.dispatchEvent(new MouseEvent(type, { bubbles: true }));
    return confirmed(ctx);
}
