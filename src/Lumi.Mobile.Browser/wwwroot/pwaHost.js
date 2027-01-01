const darkPreference = window.matchMedia('(prefers-color-scheme: dark)');
const appUrl = new URL('/app/', window.location.origin);
let theme = globalThis.lumiLocalization?.theme ?? 'System';
let appActive = !document.hidden;
let appCanGoBack = false;
let updateBackWatcher;
let registrationPromise;
let appRegistration;
let updateCheck;
let runtimeController = navigator.serviceWorker?.controller;
let canApplyUpdate;
let onUpdateStateChanged;
let updateState = 'current';
let applyQueued = false;
let checkAgain = false;
let restartRequested = false;
let activatingWorker;
let activationTimeout;
let reloadPending = false;
let reloading = false;
let renderer;
let preparedWorker;
const observedWorkers = new WeakSet();

export function supportsRenderWorker() {
    // Without asynchronous mailbox waits the pinned runtime can load every worker
    // without ever starting .NET. WebGL 2 and shared memory alone aren't enough.
    return window.crossOriginIsolated && typeof SharedArrayBuffer === 'function'
        && typeof globalThis.Atomics?.waitAsync === 'function'
        && typeof Worker === 'function' && typeof OffscreenCanvas === 'function'
        && typeof HTMLCanvasElement.prototype.transferControlToOffscreen === 'function'
        && typeof WebGL2RenderingContext === 'function';
}

export async function canStartFromCache() {
    const worker = navigator.serviceWorker?.controller;
    if (!worker || location.pathname !== appUrl.pathname || location.search)
        return false;
    const info = await requestCache(worker, { type: 'lumi-installed' }, 1000);
    return worker === navigator.serviceWorker.controller && info?.ready === true
        && (info.renderer === 'ordinary' || info.renderer === 'worker' && supportsRenderWorker());
}

export function prepareAppCache(useWorker) {
    renderer = useWorker ? 'worker' : 'ordinary';
    repairAppCache();
}

function repairAppCache() {
    const worker = navigator.serviceWorker?.controller;
    if (!renderer || !worker || preparedWorker === worker || reloadPending || navigator.onLine === false)
        return;
    preparedWorker = worker;
    void requestCache(worker, { type: 'lumi-cache-app', renderer }, 6 * 60_000).then(saved => {
        if (saved !== true && preparedWorker === worker) {
            console.warn('[Lumi PWA] Offline preparation was incomplete. Will retry on resume or reconnect.');
            preparedWorker = undefined;
        }
    });
}

function requestCache(worker, message, timeoutMs) {
    return new Promise(resolve => {
        const { port1, port2 } = new MessageChannel();
        const finish = saved => {
            clearTimeout(timeout);
            port1.close();
            resolve(saved);
        };
        const timeout = setTimeout(() => finish(false), timeoutMs);
        port1.onmessage = event => finish(event.data);
        try {
            worker.postMessage({ ...message, language: globalThis.lumiLocalization?.language }, [port2]);
        } catch (error) {
            console.warn('[Lumi PWA] Could not contact the app cache.', error);
            finish(false);
        }
    });
}

function publishUpdateState(state) {
    if (state === updateState)
        return;
    updateState = state;
    onUpdateStateChanged?.(state);
}

function reportUpdateFailure(error) {
    console.warn('[Lumi PWA] The update could not finish; the current app and pairing are kept.', error);
    if (!reloadPending && !activatingWorker && !appRegistration?.waiting)
        publishUpdateState('failed');
}

export function configureAppUpdates(isSafeToApply, onStateChanged) {
    canApplyUpdate = isSafeToApply;
    onUpdateStateChanged = onStateChanged;
    onStateChanged(updateState);
}

export function setAppCanGoBack(value) {
    appCanGoBack = value;
    updateBackWatcher?.();
}

export function isAndroidDevice() {
    const agent = navigator.userAgent ?? '';
    return /Android/.test(agent)
        || navigator.userAgentData?.platform === 'Android'
        || (/Linux/.test(agent) && navigator.maxTouchPoints > 0
            && window.matchMedia?.('(pointer: coarse)').matches === true);
}

export function configureAppBack(goBack) {
    if (!isAndroidDevice() || typeof window.CloseWatcher !== 'function')
        return;

    let watcher;
    let closing = false;
    updateBackWatcher = () => {
        if (!appCanGoBack) {
            watcher?.destroy();
            watcher = undefined;
        } else if (!watcher && !closing) {
            // A watcher receives Android Back before it traverses browser history. At home the
            // watcher is absent, so Back still leaves the app without an artificial history entry.
            watcher = new window.CloseWatcher();
            watcher.addEventListener('close', async () => {
                watcher = undefined;
                closing = true;
                try {
                    await goBack();
                } catch (error) {
                    console.warn('[Lumi PWA] Could not go back inside Lumi.', error);
                } finally {
                    closing = false;
                    updateBackWatcher();
                }
            });
        }
    };
    updateBackWatcher();
}

export function requestAppUpdate() {
    if (reloading || !reloadPending && !appRegistration?.waiting)
        return;
    restartRequested = true;
    tryApplyAppUpdate();
}

export function tryApplyAppUpdate() {
    if (!restartRequested || reloading || !reloadPending && (!appRegistration?.waiting || activatingWorker))
        return;
    if (applyQueued) {
        checkAgain = true;
        return;
    }

    // Property notifications can arrive halfway through restoring a draft or starting a send.
    applyQueued = true;
    queueMicrotask(() => {
        checkAgain = false;
        void applyIfSafe().finally(() => {
            applyQueued = false;
            if (checkAgain)
                tryApplyAppUpdate();
        });
    });
}

async function applyIfSafe() {
    if (!appActive || document.hidden || reloading)
        return;

    const reload = reloadPending;
    const worker = appRegistration?.waiting;
    const controller = runtimeController;
    try {
        // The managed UI worker can also be waiting on the DOM. A synchronous JS export here
        // can deadlock the page precisely when it is checking for an update.
        if (await canApplyUpdate?.() !== true)
            return;
    } catch (error) {
        console.warn('[Lumi PWA] Could not verify that reloading is safe. The current app is kept.', error);
        return;
    }

    if (checkAgain || !restartRequested || !appActive || document.hidden || reloading ||
        reloadPending !== reload || runtimeController !== controller ||
        (!reload && appRegistration?.waiting !== worker))
        return;

    if (reload) {
        reloading = true;
        publishUpdateState('applying');
        const destination = new URL(window.location.href);
        if (destination.pathname.startsWith('/app/render-worker/')) {
            // This revision's worker directory may no longer be on the desktop.
            destination.pathname = appUrl.pathname;
            window.location.replace(destination.href);
        } else {
            window.location.reload();
        }
        return;
    }

    if (!worker || activatingWorker)
        return;

    activatingWorker = worker;
    publishUpdateState('applying');
    activationTimeout = setTimeout(() => {
        activatingWorker = undefined;
        restartRequested = false;
        console.warn('[Lumi PWA] The verified update did not activate in time.');
        publishUpdateState('failed');
    }, 60000);
    try {
        worker.postMessage({ type: 'lumi-activate-update' });
    } catch (error) {
        clearTimeout(activationTimeout);
        activatingWorker = undefined;
        restartRequested = false;
        console.warn('[Lumi PWA] The verified update could not be activated.', error);
        publishUpdateState('failed');
    }
}

function observeWorker(worker) {
    if (!worker || observedWorkers.has(worker))
        return;

    observedWorkers.add(worker);
    const changed = () => {
        if (worker.state === 'installed' && appRegistration.waiting) {
            publishUpdateState('ready');
        } else if (worker.state === 'installing' && runtimeController) {
            publishUpdateState('downloading');
        } else if (worker.state === 'redundant') {
            reportUpdateFailure(new Error('The verified app assets could not be installed.'));
        }
    };
    worker.addEventListener('statechange', changed);
    changed();
}

export async function checkAppUpdate() {
    if (navigator.onLine === false) {
        // A local launch isn't a failed update. The first registration may also still be pending.
        window.addEventListener('online', onAppOnline);
        return;
    }
    repairAppCache();
    if (updateCheck)
        return updateCheck;

    updateCheck = (async () => {
        const registration = await registerAppCache();
        if (!registration)
            return;
        try {
            await registration.update();
            observeWorker(registration.installing);
            if (registration.waiting && !activatingWorker) {
                publishUpdateState('ready');
            } else if (registration.active && !registration.installing && !reloadPending && !activatingWorker) {
                publishUpdateState('current');
            }
        } catch (error) {
            reportUpdateFailure(error);
        }
    })();
    try {
        await updateCheck;
    } finally {
        updateCheck = undefined;
    }
}

let elevatedChrome = false;

function applyTheme() {
    const dark = theme === 'Dark' || theme === 'System' && darkPreference.matches;
    const lightColor = elevatedChrome ? '#fafafb' : '#f5f5f7';
    const darkColor = elevatedChrome ? '#242428' : '#18181b';
    const color = dark ? darkColor : lightColor;
    const metas = document.querySelectorAll ? [...document.querySelectorAll('meta[name="theme-color"]')] : [];
    const fallbackMeta = metas.length === 0 ? document.querySelector('meta[name="theme-color"]') : null;
    if (fallbackMeta)
        metas.push(fallbackMeta);
    for (const meta of metas) {
        const next = theme !== 'System'
            ? color
            : meta.media?.includes('light') ? lightColor
            : meta.media?.includes('dark') ? darkColor
            : color;
        if (meta.content !== next) {
            meta.content = next;
            // Re-inserting nudges Chromium/Edge Android status-bar observers that ignore in-place updates.
            if (meta.parentNode?.insertBefore)
                meta.parentNode.insertBefore(meta, meta.nextSibling ?? null);
        }
    }
    document.documentElement.style.colorScheme = dark ? 'dark' : 'light';
    document.documentElement.style.backgroundColor = color;
    document.documentElement.dataset.lumiTheme = dark ? 'dark' : 'light';
}

export function setTheme(preference, elevated) {
    theme = preference === 'Light' || preference === 'Dark' ? preference : 'System';
    if (typeof elevated === 'boolean')
        elevatedChrome = elevated;
    applyTheme();
}

darkPreference.addEventListener('change', applyTheme);
applyTheme();

const guidPattern = /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i;
const isNotificationPick = pick => typeof pick === 'string' && /^\d{13}\./.test(pick) && guidPattern.test(pick.slice(14));

function keepRendererChoice(url, copyFree) {
    const current = new URL(window.location.href).searchParams;
    const workerFrames = current.get('workerframes');
    if (workerFrames === '1' || workerFrames === '0' || workerFrames === 'clock')
        url.searchParams.set('workerframes', workerFrames);
    if (copyFree || current.get('renderer') === 'copy-free')
        url.searchParams.set('renderer', 'copy-free');
}

function navigateToApp(marker, copyFree = false, invitation) {
    const url = new URL(appUrl);
    if (marker)
        url.searchParams.set(marker, '1');
    if (invitation)
        url.hash = `lumi-pair=${invitation}`;
    const current = new URL(window.location.href).searchParams;
    const chat = current.get('lumi-chat');
    if (current.get('lumi-home') === '1')
        url.searchParams.set('lumi-home', '1');
    else if (marker === 'lumi-signin' && guidPattern.test(chat ?? '')) {
        url.searchParams.set('lumi-chat', chat);
        const pick = current.get('lumi-pick');
        if (isNotificationPick(pick))
            url.searchParams.set('lumi-pick', pick);
    }
    keepRendererChoice(url, copyFree);
    if (!marker || marker === 'lumi-home' || url.searchParams.has('lumi-pick'))
        window.location.replace(url.href);
    else
        window.location.assign(url.href);
}

export function openRecoveryChatList(copyFree = false) {
    navigateToApp('lumi-home', copyFree);
}

export function retryAfterCrash(copyFree = false, invitation) {
    // A stopped runtime needs a fresh document, not a cache repair or a repeated notification.
    navigateToApp(undefined, copyFree, invitation);
}

export function reloadWebApp() {
    navigateToApp('lumi-refresh');
}

export function signInToGateway() {
    const origin = new URL(window.location.origin);
    if (origin.protocol !== 'https:' || !origin.hostname.endsWith('.devtunnels.ms'))
        return false;

    navigateToApp('lumi-signin');
    return true;
}

export function configureAppLifecycle(onActiveChanged) {
    // The shared shell starts active and already initiates its first handshake.
    let active = true;
    let pageVisible = true;
    const publish = () => {
        const next = pageVisible && !document.hidden;
        if (next === active)
            return;
        active = next;
        appActive = active;
        onActiveChanged(active);
        if (active) {
            tryApplyAppUpdate();
            void checkAppUpdate();
        }
    };
    document.addEventListener('visibilitychange', publish);
    window.addEventListener('pageshow', () => {
        pageVisible = true;
        publish();
    });
    window.addEventListener('pagehide', () => {
        pageVisible = false;
        publish();
    });
    window.launchQueue?.setConsumer(() => {
        publish();
        if (active)
            void checkAppUpdate();
    });
    publish();

    const url = new URL(window.location.href);
    if (url.searchParams.has('lumi-refresh') || url.searchParams.has('lumi-signin') || url.searchParams.has('lumi-home')) {
        if (url.searchParams.get('lumi-home') === '1') {
            url.searchParams.delete('lumi-chat');
            url.searchParams.delete('lumi-pick');
        }
        url.searchParams.delete('lumi-home');
        url.searchParams.delete('lumi-refresh');
        url.searchParams.delete('lumi-signin');
        window.history.replaceState(window.history.state, '', url.href);
    }
}

export async function registerAppCache() {
    if (!('serviceWorker' in navigator) || !window.isSecureContext)
        return;

    if (registrationPromise) {
        if (!appRegistration || appRegistration.active || appRegistration.waiting || appRegistration.installing)
            return registrationPromise;
        // A failed first install can leave a registration whose update() always rejects.
        registrationPromise = undefined;
        appRegistration = undefined;
    }

    registrationPromise = (async () => {
        try {
            const registration = await navigator.serviceWorker.register(new URL('service-worker.js', appUrl).href, {
                scope: appUrl.pathname,
                updateViaCache: 'none'
            });
            appRegistration = registration;
            registration.addEventListener('updatefound', () => observeWorker(registration.installing));
            navigator.serviceWorker.addEventListener('controllerchange', onAppControllerChanged);
            navigator.serviceWorker.addEventListener('message', onUpdateDeferred);
            window.addEventListener('online', onAppOnline);
            observeWorker(registration.installing);
            if (registration.waiting)
                publishUpdateState('ready');
            return registration;
        } catch (error) {
            registrationPromise = undefined;
            if (runtimeController)
                reportUpdateFailure(error);
            else {
                console.warn('[Lumi PWA] App caching is unavailable; launches will need the network.', error);
                publishUpdateState('failed');
            }
        }
    })();
    const registration = await registrationPromise;
    if (!registration)
        registrationPromise = undefined;
    return registration;
}

function onAppControllerChanged() {
    const controller = navigator.serviceWorker.controller;
    if (!controller || controller === runtimeController)
        return;
    if (!runtimeController && !activatingWorker) {
        runtimeController = controller;
        publishUpdateState('current');
        repairAppCache();
        return;
    }

    runtimeController = controller;
    clearTimeout(activationTimeout);
    activatingWorker = undefined;
    reloadPending = true;
    if (!restartRequested)
        publishUpdateState('ready');
    tryApplyAppUpdate();
}

function onUpdateDeferred(event) {
    if (!activatingWorker || event.source !== activatingWorker || event.data?.type !== 'lumi-update-deferred')
        return;
    clearTimeout(activationTimeout);
    activatingWorker = undefined;
    restartRequested = false;
    publishUpdateState('ready');
}

function onAppOnline() {
    void checkAppUpdate();
}

// ── Notifications (Web Push) ─────────────────────────────────────────────────────────────
// The PC pushes notifications through this browser's own push service; the service worker shows
// them. The page asks for permission, subscribes with the PC's key and leaves the words
// notifications use, in the app's language, where the service worker finds them.

const notificationCache = 'lumi-notifications';
const workerReadyTimeout = 120000;

export function getNotificationSupport() {
    if (!window.isSecureContext)
        return 'insecure';
    const appleMobile = /iPad|iPhone|iPod/.test(navigator.userAgent ?? '')
        || navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1;
    if (appleMobile && !isInstalledApp())
        return 'home-screen';
    return 'serviceWorker' in navigator && 'PushManager' in window && 'Notification' in window
        ? 'supported'
        : 'unsupported';
}

export function getNotificationPermission() {
    return 'Notification' in window ? window.Notification.permission : 'denied';
}

let appInstalled = false;
let installPrompt;
let onInstallationChanged;

/** Opened from the Home Screen (or as an installed app) rather than in a browser tab. */
export function isInstalledApp() {
    return ['standalone', 'minimal-ui', 'fullscreen', 'window-controls-overlay']
            .some(mode => window.matchMedia(`(display-mode: ${mode})`).matches)
        || navigator.standalone === true
        || (document.referrer ?? '').startsWith('android-app://');
}

/** The phone or browser asks for less motion. */
export function isMotionReduced() {
    return window.matchMedia('(prefers-reduced-motion: reduce)').matches;
}

export function getWebAppInstallMode() {
    if (appInstalled || isInstalledApp() || !window.isSecureContext)
        return 'unavailable';
    const apple = /iPad|iPhone|iPod/.test(navigator.userAgent ?? '')
        || navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1;
    const android = isAndroidDevice();
    if (!apple && !android && navigator.userAgentData?.mobile !== true)
        return 'unavailable';
    return installPrompt ? 'prompt' : apple ? 'apple' : android ? 'android' : 'browser';
}

export function configureWebAppInstallation(onChanged) {
    onInstallationChanged = onChanged;
    onChanged();
}

window.addEventListener('beforeinstallprompt', event => {
    // Leave desktop browser promotion alone; this suggestion belongs to the phone client.
    if (getWebAppInstallMode() === 'unavailable')
        return;
    event.preventDefault();
    installPrompt = event;
    onInstallationChanged?.();
});

window.addEventListener('appinstalled', () => {
    appInstalled = true;
    installPrompt = undefined;
    onInstallationChanged?.();
});

for (const mode of ['standalone', 'minimal-ui', 'fullscreen', 'window-controls-overlay']) {
    window.matchMedia(`(display-mode: ${mode})`).addEventListener?.('change', () => {
        if (isInstalledApp())
            installPrompt = undefined;
        onInstallationChanged?.();
    });
}

export async function installWebApp() {
    const prompt = installPrompt;
    if (!prompt || getWebAppInstallMode() === 'unavailable')
        return 'unavailable';
    // Each browser-issued event is single-use, even when the user dismisses it.
    installPrompt = undefined;
    try {
        await prompt.prompt();
        return (await prompt.userChoice).outcome;
    } finally {
        onInstallationChanged?.();
    }
}

/**
 * Resolves true when the service worker reports that a test notification arrived and was shown,
 * false when none arrives in time. Watching starts at once, before the test is sent.
 */
export function expectTestPush(timeoutMs) {
    return new Promise(resolve => {
        const worker = navigator.serviceWorker;
        if (!worker) {
            resolve(false);
            return;
        }
        const finish = arrived => {
            clearTimeout(timer);
            worker.removeEventListener('message', received);
            resolve(arrived);
        };
        const received = event => {
            if (event.data?.type === 'lumi-push-received' && event.data.kind === 'test')
                finish(true);
        };
        const timer = setTimeout(() => finish(false), timeoutMs);
        worker.addEventListener('message', received);
        worker.startMessages?.();
    });
}

export async function requestNotificationPermission() {
    if (!('Notification' in window))
        return 'denied';
    return await window.Notification.requestPermission();
}

async function pushRegistration() {
    const registration = await registerAppCache();
    if (!registration)
        throw new Error('The app service worker is unavailable.');
    // Subscribing needs an active worker; a first visit may still be installing the app.
    let timeout;
    try {
        await Promise.race([
            navigator.serviceWorker.ready,
            new Promise((_, reject) => {
                timeout = setTimeout(
                    () => reject(new Error('The app service worker did not start.')),
                    workerReadyTimeout);
            })
        ]);
    } finally {
        clearTimeout(timeout);
    }
    return registration;
}

function base64UrlBytes(value) {
    const base64 = value.replace(/-/g, '+').replace(/_/g, '/');
    const binary = atob(base64 + '='.repeat((4 - base64.length % 4) % 4));
    return Uint8Array.from(binary, character => character.charCodeAt(0));
}

function sameKey(current, expected) {
    if (!current)
        return false;
    const bytes = new Uint8Array(current);
    return bytes.length === expected.length && bytes.every((value, index) => value === expected[index]);
}

export async function subscribeToPush(serverKey, notificationText) {
    const registration = await pushRegistration();
    const cache = await caches.open(notificationCache);
    await cache.put(
        new URL('notification-text.json', registration.scope).href,
        new Response(notificationText, { headers: { 'Content-Type': 'application/json' } }));

    const applicationServerKey = base64UrlBytes(serverKey);
    let subscription = await registration.pushManager.getSubscription();
    if (subscription && !sameKey(subscription.options?.applicationServerKey, applicationServerKey)) {
        // Made for another key, so the PC's pushes would be refused.
        await subscription.unsubscribe();
        subscription = null;
    }
    subscription ??= await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey });

    const { endpoint, keys } = subscription.toJSON();
    // A browser without a working push service can still hand out an address nothing reaches.
    if (!endpoint || new URL(endpoint).hostname.endsWith('.invalid')) {
        await subscription.unsubscribe().catch(() => {});
        throw new Error('This browser has no working push service.');
    }
    return JSON.stringify({ endpoint, p256dh: keys?.p256dh ?? '', auth: keys?.auth ?? '' });
}

export async function unsubscribeFromPush() {
    const registration = await navigator.serviceWorker?.getRegistration(appUrl.href);
    const subscription = await registration?.pushManager?.getSubscription();
    await subscription?.unsubscribe();
}

export function clearChatNotifications(tag) {
    void (async () => {
        const registration = await navigator.serviceWorker?.getRegistration(appUrl.href);
        for (const notification of await registration?.getNotifications?.({ tag }) ?? [])
            notification.close();
    })().catch(error => console.warn('[Lumi PWA] Could not take down notifications.', error));
}

// A suggestion picked in a reply's notification, which the service worker left for the app. It goes in
// the chat it was offered for, only once the app is in front (so never from a locked phone), and only
// shortly after the tap.
async function takePendingSend(chatId, pick) {
    if (typeof caches === 'undefined')
        return null;
    try {
        const cache = await caches.open(notificationCache);
        const url = new URL(`pending-send.json?pick=${pick}`, appUrl).href;
        const saved = await cache.match(url);
        if (!saved || !await cache.delete(url))
            return null;
        const pending = await saved.json();
        return pending?.chatId === chatId && typeof pending.text === 'string' ? pending.text : null;
    } catch (error) {
        console.warn('[Lumi PWA] A suggestion from a notification could not be read.', error);
        return null;
    }
}

function whenVisible(callback) {
    if (!document.hidden) {
        callback();
        return;
    }
    const shown = () => {
        if (document.hidden)
            return;
        document.removeEventListener('visibilitychange', shown);
        callback();
    };
    document.addEventListener('visibilitychange', shown);
}

let openNotifiedChat;

export function listenForNotificationClicks(isStopped, retryWithCopyFree) {
    navigator.serviceWorker?.addEventListener('message', ({ data }) => {
        if (data?.type !== 'lumi-open-chat' || !guidPattern.test(data.chatId ?? ''))
            return;
        if (openNotifiedChat && !isStopped()) {
            openNotifiedChat(data.chatId, data.title, data.pick);
            return;
        }
        // A fresh tap with no usable UI is a cold launch. Only the new page may take its reply.
        const url = new URL(appUrl);
        url.searchParams.set('lumi-chat', data.chatId);
        if (isNotificationPick(data.pick))
            url.searchParams.set('lumi-pick', data.pick);
        keepRendererChoice(url, isStopped() && retryWithCopyFree());
        window.location.replace(url.href);
    });
    navigator.serviceWorker?.startMessages?.();
}

export function configureNotificationClicks(openChat, sendFromNotification) {
    openNotifiedChat = (chatId, title, pick) => {
        if (typeof chatId !== 'string' || !guidPattern.test(chatId))
            return;
        openChat(chatId, typeof title === 'string' ? title : '');
        // A plain tap only opens the chat, even if a crash left an earlier suggestion in the cache.
        if (!isNotificationPick(pick))
            return;
        whenVisible(() => void takePendingSend(chatId, pick).then(text => {
            if (text)
                whenVisible(() => {
                    if (Date.now() < Number.parseInt(pick, 10))
                        sendFromNotification(chatId, text);
                });
        }));
    };
    // A tap that had to open the app names the chat in the address.
    const url = new URL(window.location.href);
    const chatId = url.searchParams.get('lumi-chat');
    const pick = url.searchParams.get('lumi-pick');
    if (chatId !== null || pick !== null) {
        url.searchParams.delete('lumi-chat');
        url.searchParams.delete('lumi-pick');
        window.history.replaceState(window.history.state, '', url.href);
        openNotifiedChat(chatId, '', pick);
    }
}
