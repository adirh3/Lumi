// WhatsApp draws only the chats in view, so this reads what its page holds in memory. That opens no chat and marks nothing as read.
const part = name => {
    try {
        return window.require(name);
    } catch {
        return null; // Not loaded yet.
    }
};

export const account = () => "+" + part("WAWebUserPrefsMeUser").getMaybeMePnUser().user;

const kinds = {
    chat: "text", interactive: "text", image: "photo", video: "video", ptt: "voice message", audio: "audio", document: "document",
    sticker: "sticker", location: "location", vcard: "contact", multi_vcard: "contact", poll_creation: "poll"
};
// Whoever the user didn't save goes by their own name or number, as WhatsApp shows them.
const nameOf = (person, message) => person.name || person.pushname || message.notifyName || person.displayNameLID || "+" + person.phoneNumber?.user;
const dateOf = seconds => new Date(seconds * 1000).toISOString();

async function open(ctx, name = "") {
    // What came in while it was closed arrives as it connects. Its list then brings the recent messages of the latest chats.
    let count, since;
    const ready = await ctx.wait(() => {
        if (!part("WAWebSocketModel")?.Socket.hasSynced || !document.querySelector("#pane-side [role=row]")) return;
        const now = part("WAWebCollections").Msg.getModelsArray().length;
        if (now !== count) [count, since] = [now, Date.now()];
        return Date.now() - since > 700;
    }, 24000);
    if (!ready) throw new Error("WhatsApp didn't finish loading.");

    const wanted = name.trim().toLowerCase();
    return part("WAWebCollections").Chat.getModelsArray()
        // The user hides locked chats on purpose. Archived ones are out of the way, so they only turn up by name.
        .filter(chat => chat.t && !chat.isLocked && (wanted || !chat.archive))
        .map(chat => ({
            chat, name: chat.formattedTitle, group: chat.id.isGroup(), muted: !!chat.muteExpiration,
            phone: chat.id.isGroup() ? null : "+" + (chat.contact?.phoneNumber ?? chat.id).user
        }))
        .filter(({ chat, name, phone }) => `${name} ${phone} ${chat.id}`.toLowerCase().includes(wanted))
        .sort((a, b) => b.chat.t - a.chat.t);
}

export async function messages(ctx, { chat: wanted, unread }) {
    const items = (await open(ctx, wanted)).flatMap(({ chat, name, ...about }) => chat.msgs.getModelsArray()
        .filter(message => kinds[message.type] && !message.id.fromMe && message.t >= (ctx.checkpoint ?? 0))
        .filter(message => !unread || chat.isUnreadMsg(message))
        .map(message => {
            const author = about.group ? part("WAWebCollections").Contact.get(message.author) : null;
            return {
                key: String(message.id),
                fields: {
                    chat: name, sender: author ? nameOf(author, message) : name,
                    // The body of a photo is its thumbnail.
                    text: (message.mimetype ? message.caption : message.body) || "", kind: kinds[message.type], date: dateOf(message.t),
                    unread: chat.isUnreadMsg(message), ...about
                }
            };
        }));
    return {
        items: items.sort((a, b) => b.fields.date.localeCompare(a.fields.date)),
        complete: false,
        // One that couldn't be decrypted at first turns up a little later.
        nextCheckpoint: Math.floor(Date.now() / 1000) - 600
    };
}

export async function chats(ctx, { name, unread }) {
    return {
        items: (await open(ctx, name)).filter(({ chat }) => !unread || chat.unreadCount).map(({ chat, ...about }) => ({
            key: String(chat.id),
            // A chat marked as unread by hand counts as -1.
            fields: { ...about, unread: Math.abs(chat.unreadCount ?? 0), date: dateOf(chat.t) }
        })),
        complete: true
    };
}

// WhatsApp fills in the message from its address.
export async function draft(ctx, { phone, text }) {
    return !!await ctx.wait(() => {
        // A notice that repeats the number says that it isn't on WhatsApp.
        const notice = document.querySelector("[data-testid=popup-contents]")?.innerText.replace(/\D/g, "");
        if (notice?.includes(phone.replace(/\D/g, ""))) throw new Error("That number isn't on WhatsApp.");
        return ctx.text(document.querySelector("footer [contenteditable=true]")?.innerText) === ctx.text(text);
    }, 24000);
}
