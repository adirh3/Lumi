export const account = () => document.querySelector(":is(header, #gb) a[href*='accounts.google.com'][aria-label*='@']")?.getAttribute("aria-label");

const dayOf = date => date.toLocaleDateString("sv");
const compact = day => day.replaceAll("-", "");
const later = (day, days) => {
    const date = new Date(day + "T12:00");
    date.setDate(date.getDate() + days);
    return dayOf(date);
};

// Google Calendar shows another page when its address changes, without loading it.
async function go(ctx, page, params) {
    await ctx.waitFor("[role=main]");
    history.pushState({}, "", `${location.pathname.replace(/\/(r(\/.*)?)?$/, "/r/")}${page}?${new URLSearchParams(params)}`);
    dispatchEvent(new PopStateEvent("popstate", { state: {} }));
}

// A search finds this many events at most, those nearest to today.
const most = 200;

async function find(ctx, first, last, query = "") {
    const [start, end] = [first, last].map(compact);
    await go(ctx, "search", { q: query, start, end });
    const list = await ctx.wait(() => {
        const shown = document.querySelector("[role=main][data-query][data-inprogress=false]");
        const asked = JSON.parse(shown?.dataset.query ?? "[]");
        return asked[1] === query && asked[5] === start && asked[6] === end && shown;
    });
    if (!list) throw new Error("Google Calendar didn't show the events.");

    const events = new Map();
    for (const day of list.querySelectorAll("[data-datekey]")) {
        const key = Number(day.dataset.datekey);
        const date = [(key >> 9) + 1970, key >> 5 & 15, key & 31].map(part => String(part).padStart(2, "0")).join("-");
        for (const row of day.querySelectorAll("[data-eventchip]")) {
            // An event of several days shows up on each of them.
            const id = row.dataset.eventid;
            if (events.has(id)) continue;
            const [time, what, where] = Array.from(row.querySelectorAll("[role=gridcell]"), cell => cell.innerText);
            const [title, ...place] = what.trim().split("\n");
            events.set(id, {
                key: id,
                url: "event?eid=" + id,
                fields: {
                    title: ctx.text(title), date, time: ctx.text(time), location: ctx.text(place.join(" ")) || null,
                    calendar: ctx.text(where.slice(where.indexOf(":") + 1))
                }
            });
        }
    }
    return Array.from(events.values());
}

export async function events(ctx, { query = "", first_day = dayOf(new Date()), last_day }) {
    // Google Calendar ignores a day it can't read, such as one with a time.
    const [first, last] = [first_day, last_day ?? later(first_day.slice(0, 10), query ? 365 : 31)].map(day => day.slice(0, 10));
    if (!/^\d{4}-\d\d-\d\d$/.test(first) || !/^\d{4}-\d\d-\d\d$/.test(last)) throw new Error("Write days as 2026-12-31.");
    const items = await find(ctx, first, last, query.trim());
    return { items, complete: items.length < most };
}

export async function upcoming(ctx) {
    const today = dayOf(new Date()), end = later(today, 365);
    const next = new Map();
    for (let from = today; ;) {
        const found = await find(ctx, from, end);
        for (const event of found) {
            const [id, calendar = ""] = atob(event.key.replaceAll("-", "+").replaceAll("_", "/")).split(" ");
            // Calendars with a # are Google's own, such as holidays.
            if (calendar.includes("#")) continue;
            // Every time of a repeating event has the event's id with the time added. The event's own id opens it as well.
            const key = btoa(`${id.replace(/_\d{8}(T\d{6}Z)?$/, "")} ${calendar}`).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
            if (!next.has(key)) next.set(key, { ...event, key });
        }
        const last = found.at(-1)?.fields.date;
        if (found.length < most || last === from) return { items: Array.from(next.values()), complete: true };
        from = last;
    }
}

export async function read(ctx) {
    const details = await ctx.wait(() => document.querySelector("#xDetDlgWhen")?.closest("[role=dialog]"), 8000);
    if (!details) throw new Error("Google Calendar shows no details for that event.");
    // Icons and tips are text too.
    details.querySelectorAll("[aria-hidden=true], button").forEach(extra => extra.remove());
    return details.innerText.replace(/\s*\n\s*/g, "\n").trim();
}

export async function draft_event(ctx, { title, start, end, location = "", details = "", guests = "" }) {
    const stamp = time => new Date(time).toISOString().replace(/[-:]|\.\d+/g, "");
    const dates = start.includes("T")
        ? [stamp(start), stamp(end || new Date(start).getTime() + 3_600_000)]
        : [start, later(end || start, 1)].map(compact);
    await go(ctx, "eventedit", { text: title, dates: dates.join("/"), location, details, add: guests });
    return !!await ctx.wait(() => Array.from(document.querySelectorAll("input")).some(input => input.value === title));
}
