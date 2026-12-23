// Runs one operation of a source in its page. `call` is the request and `load` returns the source's own functions.
// Nothing of the source runs until the page is on the right site, and no operation until it is on the right account.
if (location.origin !== call.origin) return { signIn: true };

const text = value => (value || "").replace(/\s+/g, " ").trim();
const visible = el => !!el && el.checkVisibility({ visibilityProperty: true }) && !el.closest("[hidden],[inert],[aria-hidden=true]");
const all = selector => Array.from(document.querySelectorAll(selector)).filter(visible);
const wait = async (find, timeout = 12000) => {
    for (const end = Date.now() + timeout; ;) {
        const found = await find();
        if (found || Date.now() >= end) return found || null;
        await new Promise(resolve => setTimeout(resolve, 100));
    }
};
const waitFor = async (selector, timeout) => {
    const found = await wait(() => all(selector)[0], timeout);
    if (!found) throw new Error("Timed out waiting for " + selector);
    return found;
};

const context = Object.freeze({ cursor: call.cursor ?? null, checkpoint: call.checkpoint ?? null, text, visible, wait, waitFor });
const source = load();
const asksToSignIn = () => all("input[type=password],input[autocomplete=one-time-code]").length > 0;
// Whoever is signed in. A label often wraps an address, as in "Google Account: Ada (ada@example.com)".
const signedIn = async () => {
    let label;
    try {
        label = text(String(await source.account(context) ?? ""));
    } catch {
        return null; // What it looks for isn't there yet.
    }
    const addresses = label.match(/[^\s<>()\[\],;:"]+@[^\s<>()\[\],;:"]+\.[^\s<>()\[\],;:"]+/g);
    return addresses?.length === 1 ? addresses[0].toLowerCase() : label || null;
};

const account = source.account ? await wait(async () => await signedIn() || asksToSignIn()) : location.hostname;
if (typeof account !== "string" || call.expected && account !== call.expected) return { signIn: true };
if (!source.run) return { account, path: location.pathname };

try {
    const result = await source.run(context, call.input);
    for (const item of result?.items ?? []) if (item.url) item.url = new URL(item.url, location.href).href;
    // A page that switched accounts meanwhile must not pass its data off as this one's. An action has already happened.
    return call.action || !source.account || [null, account].includes(await signedIn()) ? { result } : { signIn: true };
} catch (error) {
    return !call.action && asksToSignIn() ? { signIn: true } : { error: String(error?.message || error) };
}
