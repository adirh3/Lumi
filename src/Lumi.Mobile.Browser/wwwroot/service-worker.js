importScripts('./service-worker-assets.js');

const cachePrefix = 'lumi-pwa-';
const cacheName = cachePrefix + self.lumiAssetVersion;
const appUrl = new URL(self.registration.scope);
const shellUrl = new URL('index.html', appUrl).href;
const assetUrls = new Set(self.lumiAssets.map(asset => new URL(asset.url, appUrl).href));
const workerPrefix = new URL('render-worker/', appUrl).href;
const userAgent = self.navigator?.userAgent ?? '';
const isAndroid = /Android/.test(userAgent) || self.navigator?.userAgentData?.platform === 'Android';
const hasWorker = assetUrls.has(new URL('render-worker-entry.json', appUrl).href) && /Chrome\//.test(userAgent);
const useWorkerByDefault = hasWorker && isAndroid;
// A foldable in desktop mode can report Linux even in client hints. Only the page
// knows its pointer type, so don't download the other runtime on first install.
const needsPointerHint = hasWorker && !isAndroid && /X11; Linux/.test(userAgent);
const lazyAssets = new Map(self.lumiAssets.filter(asset => asset.url.startsWith('render-worker/')
    || asset.url.startsWith('documents/')
    || asset.url.startsWith('fonts/scripts/')
    || ((useWorkerByDefault || needsPointerHint) && asset.url.startsWith('_framework/')))
    .map(asset => [new URL(asset.url, appUrl).href, asset.hash]));

// Not `match`: about once in a hundred starts, Chromium aborts a script that `match` hands to one of the runtime's
// sixteen workers, and .NET waits for that worker forever, behind the splash. `matchAll` was never seen to.
const findRuntimeAsset = async (cache, url) => (await cache.matchAll(url))[0];

const isImmutable = url => url.startsWith('render-worker/')
    || (url.startsWith('_framework/') && /\.[a-z0-9]{10}\./.test(url));

async function cacheAssets(cache, assets, reuse, priority = 'auto') {
    // Safari can reject a multi-asset addAll even when every individual add succeeds.
    for (let index = 0; index < assets.length; index += 4) {
        await Promise.all(assets.slice(index, index + 4).map(async asset => {
            const request = new Request(new URL(asset.url, appUrl), {
                integrity: asset.hash, credentials: 'same-origin', mode: 'same-origin', redirect: 'error', priority,
                // The loader may already have fetched these exact bytes while the worker was installing.
                cache: reuse && isImmutable(asset.url) ? 'force-cache' : 'reload'
            });
            try {
                await cache.add(request);
            } catch (error) {
                console.warn(`[Lumi PWA] Could not cache ${new URL(request.url).pathname}.`, error);
                if (request.cache !== 'force-cache' || error.name !== 'TypeError')
                    throw error;
                // A stale or damaged HTTP entry must not strand the install. Keep the same integrity check.
                await cache.add(new Request(request, { cache: 'reload' }));
            }
        }));
    }
}

self.addEventListener('install', event => {
    // Integrity also rejects a tunnel sign-in page returned in place of an app asset.
    // On an update, precache the exact runtime this browser boots (render-worker on Android
    // Chromium, fallback _framework elsewhere) so restarting after Update now opens from
    // local cache instead of downloading over the tunnel during the splash screen.
    // Other fonts and the second renderer are filled in after startup.
    const updating = self.registration.active != null;
    const precacheWorker = updating && useWorkerByDefault;
    const assets = self.lumiAssets.filter(asset => {
        if (asset.url.startsWith('fonts/scripts/') || asset.url.startsWith('documents/'))
            return false;
        if (asset.url.startsWith('render-worker/'))
            return precacheWorker || (useWorkerByDefault && asset.url.endsWith('/renderWorkerRuntime.js'));
        if (asset.url.startsWith('_framework/'))
            return !useWorkerByDefault && (updating || !needsPointerHint);
        return updating || !lazyAssets.has(new URL(asset.url, appUrl).href);
    });
    event.waitUntil(caches.open(cacheName).then(cache => cacheAssets(cache, assets, !updating)));
    // Do not skipWaiting: a desktop update must not replace a running app's WASM or draft.
});

self.addEventListener('activate', event => {
    event.waitUntil((async () => {
        const appClients = (await self.clients.matchAll({ type: 'window', includeUncontrolled: true }))
            .filter(client => client.url.startsWith(appUrl.href));
        if (appClients.length <= 1) {
            for (const name of await caches.keys()) {
                if (name.startsWith(cachePrefix) && name !== cacheName)
                    await caches.delete(name);
            }
        }
        await self.clients.claim();
    })());
});

let preparing;

async function missingAssets(cache) {
    const present = new Set((await cache.keys()).map(request => request.url));
    // The document engines are optional, integrity-checked on first use, not part of a
    // working offline shell. Don't download them with a new install or a cache repair.
    return self.lumiAssets.filter(asset => !asset.url.startsWith('documents/') && !present.has(new URL(asset.url, appUrl).href));
}

async function prepareOffline(renderer, language) {
    const cache = await caches.open(cacheName);
    const missing = await missingAssets(cache);
    if (!missing.length)
        return;
    // A late first install may have missed the active runtime. Repair it before
    // filling in the rest of this version, without competing with live chat traffic.
    const active = [], other = [];
    for (const asset of missing)
        (neededFor(asset.url, renderer, language) ? active : other).push(asset);
    await cacheAssets(cache, active, true);
    await cacheAssets(cache, other, true, 'low');
    if ((await missingAssets(cache)).length)
        throw new Error('The browser did not retain the complete app cache.');
}

function neededFor(url, renderer, language) {
    if (url.startsWith('fonts/scripts/')) {
        const script = { ar: 'Arabic.ttf', ja: 'JP-Regular.otf', ko: 'KR-Regular.otf', 'zh-Hans': 'SC-Regular.otf' }[language];
        return !!script && url === `fonts/scripts/NotoSans${script}`;
    }
    if (url.startsWith('_framework/'))
        return renderer === 'ordinary';
    if (!url.startsWith('render-worker/'))
        return true;
    return renderer === 'worker' && /\/(_framework\/|_content\/|renderWorker(?:Runtime|Platform)\.js$)/.test(url);
}

self.addEventListener('message', event => {
    if (event.data?.type === 'lumi-installed' && event.source?.url?.startsWith(appUrl.href)) {
        const renderer = useWorkerByDefault || needsPointerHint && event.data.touch ? 'worker' : 'ordinary';
        event.waitUntil((async () => {
            const missing = await missingAssets(await caches.open(cacheName));
            const ready = !missing.some(asset => neededFor(asset.url, renderer, event.data.language));
            event.ports[0]?.postMessage({ renderer, ready });
        })());
        return;
    }
    if (event.data?.type === 'lumi-cache-app' && event.source?.url?.startsWith(appUrl.href)) {
        const { renderer, language } = event.data;
        if (renderer !== 'ordinary' && renderer !== 'worker')
            return;
        const run = (preparing ?? Promise.resolve()).then(() => prepareOffline(renderer, language));
        preparing = run.catch(error => console.warn('[Lumi PWA] Offline preparation failed.', error));
        event.waitUntil(run.then(
            () => event.ports[0]?.postMessage(true),
            () => event.ports[0]?.postMessage(false)));
        return;
    }
    if (!['lumi-activate-recovery', 'lumi-activate-update'].includes(event.data?.type)
        || !event.source?.url)
        return;
    const source = new URL(event.source.url);
    if (source.origin !== appUrl.origin || !source.pathname.startsWith(appUrl.pathname))
        return;

    event.waitUntil((async () => {
        if (event.data.type === 'lumi-activate-update') {
            const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
            if (windows.some(client => client.id !== event.source.id && client.frameType !== 'nested'
                && client.url.startsWith(appUrl.href))) {
                event.source.postMessage({ type: 'lumi-update-deferred' });
                return;
            }
        }
        await self.skipWaiting();
    })());
});

self.addEventListener('fetch', event => {
    const request = event.request;
    const url = new URL(request.url);
    if (request.method !== 'GET' || url.origin !== appUrl.origin)
        return;

    // Android sign-in must navigate through the private gateway even with a web app installed.
    if (url.pathname === new URL('android-sign-in.html', appUrl).pathname
        || url.pathname === new URL('cache-recovery.html', appUrl).pathname
        || url.pathname === new URL('cache-recovery.js', appUrl).pathname)
        return;

    const isAppNavigation = request.mode === 'navigate'
        && (url.pathname === appUrl.pathname || url.href.split('?')[0] === shellUrl);
    const isWorkerNavigation = request.mode === 'navigate' && url.href.startsWith(workerPrefix)
        && url.pathname.endsWith('/index.html');
    // Let the browser handle gateway redirects without rebuilding the cache for sign-in.
    if (isAppNavigation
        && (url.searchParams.has('lumi-refresh') || url.searchParams.has('lumi-signin')))
        return;

    url.search = '';
    if (url.href.startsWith(workerPrefix) || lazyAssets.has(url.href)) {
        event.respondWith((async () => {
            const cache = await caches.open(cacheName);
            const cached = await findRuntimeAsset(cache, url.href);
            if (cached)
                return cached;

            const integrity = lazyAssets.get(url.href);
            if (!integrity) {
                // An older document can still ask for its own immutable worker assets after activation.
                for (const name of await caches.keys()) {
                    if (name.startsWith(cachePrefix) && name !== cacheName) {
                        const previous = await findRuntimeAsset(await caches.open(name), url.href);
                        if (previous)
                            return previous;
                    }
                }
                return fetch(request);
            }

            try {
                const response = await fetch(new Request(url.href, {
                    integrity, mode: 'same-origin', redirect: 'error'
                }));
                if (!response.ok)
                    throw new Error(`Could not load a PWA runtime asset (HTTP ${response.status}).`);
                // Cache only what this browser actually uses, without delaying its first render.
                event.waitUntil(cache.put(url.href, response.clone()).catch(error =>
                    console.warn('[Lumi PWA] Could not cache a PWA runtime asset.', error)));
                return response;
            } catch (error) {
                if (!isWorkerNavigation)
                    throw error;
                console.warn('[Lumi PWA] The worker entry could not be loaded; opening the fallback.', error);
                const fallback = new URL(appUrl);
                fallback.search = new URL(request.url).search;
                fallback.searchParams.set('renderer', 'copy-free');
                return Response.redirect(fallback.href);
            }
        })());
        return;
    }

    if (!isAppNavigation && !assetUrls.has(url.href)) {
        if (url.pathname.startsWith(new URL('_framework/', appUrl).pathname)) {
            event.respondWith((async () => {
                for (const name of await caches.keys()) {
                    if (!name.startsWith(cachePrefix))
                        continue;
                    const cached = await (await caches.open(name)).match(url.href);
                    if (cached)
                        return cached;
                }
                return fetch(request);
            })());
        }
        return;
    }

    event.respondWith((async () => {
        try {
            const cached = await (await caches.open(cacheName)).match(isAppNavigation ? shellUrl : url.href);
            if (cached)
                return cached;
        } catch (error) {
            console.warn('[Lumi PWA] Could not read the verified app cache; using the network.', error);
        }
        return fetch(request);
    })());
});

// ── Notifications ────────────────────────────────────────────────────────────────────────
// The PC pushes each notification through the browser's push service, encrypted for this browser.
// The page leaves the words they use, in the app's language, in their own cache.

const notificationCacheName = 'lumi-notifications';
const notificationTextUrl = new URL('notification-text.json', appUrl).href;

// A suggestion picked in a reply's notification waits here for the app, which sends it in its chat once
// it is in front. Only this app's own scripts can write here, so no link can make the app send anything.
const pendingSendUrl = new URL('pending-send.json', appUrl).href;
const englishNotificationText = {
    lang: 'en',
    testTitle: 'Notifications work',
    testText: 'This is how {0} will reach you while you\'re away.',
    inputText: 'Needs your input: {0}',
    approvalText: 'Needs your approval on {0}: {1}',
    replyFallback: 'Finished replying.'
};

const fill = (template, ...values) =>
    String(template).replace(/\{(\d+)\}/g, (match, index) => String(values[Number(index)] ?? match));

async function notificationText() {
    try {
        const saved = await (await caches.open(notificationCacheName)).match(notificationTextUrl);
        if (saved)
            return { ...englishNotificationText, ...await saved.json() };
    } catch (error) {
        console.warn('[Lumi PWA] The notification wording is unavailable; using English.', error);
    }
    return englishNotificationText;
}

async function showPush(data) {
    let message = {};
    try {
        message = data?.json() ?? {};
    } catch (error) {
        console.warn('[Lumi PWA] A notification could not be read.', error);
    }

    const text = await notificationText();
    const host = message.host ?? '';
    const isTest = message.kind === 'test';
    const words = isTest ? fill(text.testText, host)
        : message.kind === 'input' ? fill(text.inputText, message.text ?? '')
        : message.kind === 'approval' ? fill(text.approvalText, host, message.text ?? '')
        : message.kind === 'reply' ? message.text || text.replyFallback
        : message.text ?? '';
    const chatId = typeof message.chatId === 'string' ? message.chatId : null;
    const tag = chatId ?? (isTest ? 'lumi-test' : 'lumi');
    const at = typeof message.at === 'number' ? message.at : Date.now();

    // Push services keep no order, so a reply can arrive after a question that came later. What
    // the chat shows about something newer stays: it is shown again unchanged, because every push
    // must show a notification.
    const newer = (await self.registration.getNotifications({ tag }))
        .find(shown => typeof shown.data?.at === 'number' && shown.data.at > at);
    if (newer) {
        await self.registration.showNotification(newer.title, {
            body: newer.body, tag, renotify: false, timestamp: newer.data.at, lang: newer.lang,
            icon: newer.icon, badge: newer.badge, data: newer.data,
            ...(newer.actions?.length > 0 ? { actions: newer.actions } : {})
        });
        return message.kind;
    }

    // A chat shows one notification: a newer one replaces it and rings again.
    const options = {
        body: !isTest && message.agent ? `${message.agent}: ${words}` : words,
        tag,
        renotify: true,
        timestamp: at,
        lang: text.lang,
        icon: new URL('icons/lumi-192.png', appUrl).href,
        badge: new URL('icons/lumi-badge-96.png', appUrl).href,
        data: { chatId, title: typeof message.title === 'string' ? message.title : '', at }
    };
    // A reply offers what the user will most likely send next, as many as the browser shows as buttons.
    const offered = message.kind === 'reply' && chatId && Array.isArray(message.suggestions)
        ? message.suggestions
            .filter(suggestion => typeof suggestion === 'string' && suggestion.length > 0)
            .slice(0, Math.max(0, Number(self.Notification?.maxActions) || 0))
        : [];
    if (offered.length > 0) {
        options.actions = offered.map((suggestion, index) => ({ action: `suggest:${index}`, title: suggestion }));
        options.data.suggestions = offered;
    }
    await self.registration.showNotification(isTest ? text.testTitle : message.title || 'Lumi', options);
    return message.kind;
}

// The open app hears that a push arrived, so its test can tell a browser that delivers from one that
// accepted a subscription and never does.
async function reportPush(kind) {
    const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    for (const client of windows) {
        if (!client.url.startsWith(appUrl.href))
            continue;
        try {
            client.postMessage({ type: 'lumi-push-received', kind });
        } catch (error) {
            console.warn('[Lumi PWA] The app could not be told a notification arrived.', error);
        }
    }
}

self.addEventListener('push', event => {
    event.waitUntil(showPush(event.data).then(reportPush));
});

async function leaveSuggestionForApp(chatId, text) {
    try {
        const now = Date.now();
        // The expiry in the key lets the next pick discard abandoned replies without reading their text.
        const pick = `${now + 5 * 60_000}.${self.crypto.randomUUID()}`;
        const cache = await caches.open(notificationCacheName);
        for (const old of await cache.keys(pendingSendUrl, { ignoreSearch: true })) {
            const expiry = Number.parseInt(new URL(old.url).searchParams.get('pick'), 10);
            if (!(expiry > now))
                await cache.delete(old);
        }
        await cache.put(`${pendingSendUrl}?pick=${pick}`, new Response(
            JSON.stringify({ chatId, text }),
            { headers: { 'Content-Type': 'application/json' } }));
        return pick;
    } catch (error) {
        console.warn('[Lumi PWA] The picked suggestion could not be handed to the app.', error);
    }
}

self.addEventListener('notificationclick', event => {
    event.notification.close();
    const { chatId, title, suggestions } = event.notification.data ?? {};
    const picked = /^suggest:(\d+)$/.exec(event.action ?? '');
    const suggestion = chatId && picked ? suggestions?.[Number(picked[1])] : undefined;
    event.waitUntil((async () => {
        const pick = typeof suggestion === 'string' ? await leaveSuggestionForApp(chatId, suggestion) : undefined;

        const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
        const app = windows.find(client => client.url.startsWith(appUrl.href));
        if (app) {
            try {
                await app.focus();
            } catch (error) {
                console.warn('[Lumi PWA] The app could not be brought forward.', error);
            }
            if (chatId)
                app.postMessage({ type: 'lumi-open-chat', chatId, title, ...(pick ? { pick } : {}) });
            return;
        }

        const url = new URL('./', appUrl);
        if (chatId)
            url.searchParams.set('lumi-chat', chatId);
        if (pick)
            url.searchParams.set('lumi-pick', pick);
        await self.clients.openWindow(url.href);
    })());
});
