// Starts on a page that loads nothing and fetches the rest, so no video plays and nothing enters the watch history.
async function load(address, problem) {
    const answer = await fetch(address).catch(() => null);
    if (!answer) throw new Error("YouTube didn't answer. It may first want an answer about cookies, at youtube.com in Lumi's browser.");
    if (!answer.ok) throw new Error(problem);
    return answer.text();
}

const parse = (page, type = "text/html") => new DOMParser().parseFromString(page, type);

export async function videos(ctx, { channel }) {
    const problem = `YouTube has no channel ${channel}. Use its handle, such as @mkbhd.`;
    const page = channel.includes("youtube.com/") ? channel.replace(/^.*?youtube\.com/, "") : "/@" + encodeURIComponent(channel.trim().replace(/^@/, ""));
    const address = parse(await load(page, problem)).querySelector("link[type='application/rss+xml']")?.href;
    if (!address) throw new Error(problem);
    const feed = parse(await load(address, "YouTube doesn't offer that channel's videos right now."), "text/xml");
    return {
        items: Array.from(feed.querySelectorAll("entry"), video => {
            const text = name => video.getElementsByTagName(name)[0]?.textContent.trim();
            return {
                key: text("yt:videoId"),
                url: video.querySelector("link").getAttribute("href"),
                fields: { title: text("title"), channel: text("name"), published: text("published"), description: ctx.text(text("media:description")).slice(0, 300) }
            };
        }),
        complete: false
    };
}

export async function search(ctx, { query }) {
    const page = parse(await load("/results?search_query=" + encodeURIComponent(query), "YouTube couldn't search."));
    const data = Array.from(page.scripts, script => script.textContent).find(text => text.startsWith("var ytInitialData = "));
    if (!data) throw new Error("YouTube shows its results in a new way.");
    const items = [];
    JSON.parse(data.slice(data.indexOf("{"), data.lastIndexOf("}") + 1), (name, video) => {
        if (name !== "videoRenderer" || items.some(item => item.key === video.videoId)) return video;
        const owner = video.ownerText?.runs?.[0];
        items.push({
            key: video.videoId,
            url: "/watch?v=" + video.videoId,
            fields: {
                title: video.title?.runs?.map(run => run.text).join(""), channel: owner?.text,
                handle: owner?.navigationEndpoint?.browseEndpoint?.canonicalBaseUrl?.slice(1),
                published: video.publishedTimeText?.simpleText, length: video.lengthText?.simpleText, views: video.viewCountText?.simpleText
            }
        });
        return video;
    });
    return { items, complete: false };
}

export async function read(ctx, { video }) {
    const page = await load("/watch?v=" + encodeURIComponent(video), "YouTube couldn't open that video.");
    const details = /"shortDescription":("(?:[^"\\]|\\.)*")/.exec(page);
    if (!details) throw new Error("There is no such video, or YouTube doesn't show it here.");
    const facts = parse(page), fact = name => facts.querySelector(name)?.getAttribute("content");
    return {
        title: fact("[itemprop=name]"), channel: fact("[itemprop=author] [itemprop=name]"), published: fact("[itemprop=datePublished]"),
        description: JSON.parse(details[1])
    };
}
