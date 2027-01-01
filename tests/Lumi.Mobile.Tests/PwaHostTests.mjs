import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';
import { brotliDecompressSync, gunzipSync } from 'node:zlib';

const source = name => readFileSync(
    new URL(`../../src/Lumi.Mobile.Browser/wwwroot/${name}`, import.meta.url), 'utf8');

function eventTarget(properties = {}) {
    const listeners = new Map();
    return Object.assign(properties, {
        addEventListener(name, callback) {
            const callbacks = listeners.get(name) ?? [];
            if (!callbacks.includes(callback))
                callbacks.push(callback);
            listeners.set(name, callbacks);
        },
        removeEventListener(name, callback) {
            listeners.set(name, (listeners.get(name) ?? []).filter(value => value !== callback));
        },
        dispatch(name, event = {}) {
            for (const callback of listeners.get(name) ?? [])
                callback(event);
        },
        dispatchEvent(event) {
            this.dispatch(event.type, event);
            return true;
        }
    });
}

function host({
    hidden = false, secure = true, dark = false, registrationError,
    origin = 'https://lumi.test', storage = new Map(), storageError, registration,
    controller = null, updateError, updateTask, notifications, displayMode = 'browser', referrer = '', runtimeStopped = false, reducedMotion = false
} = {}) {
    const meta = {};
    const media = eventTarget({ matches: dark });
    const document = eventTarget({
        hidden, referrer,
        documentElement: { style: {}, dataset: {} },
        querySelector: () => meta
    });
    const registrations = [];
    const warnings = [];
    const navigations = [];
    const displayMedia = new Map();
    const timers = new Map();
    let timerId = 0;
    let updates = 0;
    let reloads = 0;
    registration ??= eventTarget({
        active: {},
        waiting: null,
        installing: null,
        async update() {
            updates++;
            if (updateError)
                throw updateError;
            await updateTask?.();
            return this;
        }
    });
    registration.scope ??= `${origin}/app/`;
    if (notifications) {
        registration.pushManager ??= notifications.pushManager ?? pushManager();
        registration.getNotifications ??= async ({ tag } = {}) =>
            (notifications.shown ?? []).filter(notification => tag === undefined || notification.tag === tag);
    }
    const window = eventTarget({
        isSecureContext: secure,
        matchMedia: query => {
            if (query === '(pointer: coarse)')
                return eventTarget({ matches: notifications?.coarsePointer === true });
            if (query === '(prefers-reduced-motion: reduce)')
                return eventTarget({ matches: reducedMotion });
            if (!query.includes('display-mode'))
                return media;
            if (!displayMedia.has(query)) {
                const mode = query.match(/display-mode: ([^)]+)/)[1];
                displayMedia.set(query, eventTarget({
                    matches: mode === (notifications?.standalone ? 'standalone' : displayMode)
                }));
            }
            return displayMedia.get(query);
        },
        location: {
            origin,
            href: `${origin}/app/`,
            assign: url => navigations.push(url),
            replace: url => navigations.push(url),
            reload: () => reloads++
        },
        sessionStorage: {
            getItem(key) {
                if (storageError)
                    throw storageError;
                return storage.get(key) ?? null;
            },
            setItem(key, value) {
                if (storageError)
                    throw storageError;
                storage.set(key, value);
            },
            removeItem(key) {
                if (storageError)
                    throw storageError;
                storage.delete(key);
            }
        },
        history: {
            state: null,
            replaceState(_state, _title, url) { window.location.href = url; }
        },
        launchQueue: { setConsumer(callback) { this.consume = callback; } }
    });
    if (notifications && notifications.supported !== false) {
        window.Notification = {
            permission: notifications.permission ?? 'default',
            async requestPermission() {
                this.permission = notifications.answer ?? 'granted';
                return this.permission;
            }
        };
        window.PushManager = function PushManager() {};
    }
    const serviceWorker = eventTarget({
        controller,
        async register(url, options) {
            registrations.push({ url, options });
            if (registrationError)
                throw registrationError;
            return registration;
        },
        ready: Promise.resolve(registration),
        async getRegistration() { return registration; },
        startMessages() { serviceWorker.messagesStarted = true; }
    });
    const context = vm.createContext({
        document, window, URL, queueMicrotask, Response, atob,
        MessageChannel: class {
            port1 = { close() {} };
            port2 = { postMessage: data => this.port1.onmessage({ data }) };
        },
        setTimeout(callback, ms) {
            const id = ++timerId;
            timers.set(id, { callback, ms });
            return id;
        },
        clearTimeout: id => timers.delete(id),
        navigator: {
            serviceWorker,
            userAgent: notifications?.userAgent ?? 'Mozilla/5.0 (Linux; Android 15) Chrome/143.0.0.0 Mobile',
            platform: notifications?.platform ?? 'Linux armv8l',
            maxTouchPoints: notifications?.maxTouchPoints ?? 5
        },
        caches: notifications?.caches,
        console: { warn: (...args) => warnings.push(args) }
    });
    vm.runInContext(source('pwaHost.js').replace(/^export /gm, ''), context);
    context.listenForNotificationClicks(() => runtimeStopped, () => false);
    return {
        context, document, window, media, meta, registrations, warnings, navigations, storage,
        registration, serviceWorker, timers, displayMedia,
        get updates() { return updates; },
        get reloads() { return reloads; }
    };
}

const settle = async () => {
    for (let i = 0; i < 8; i++)
        await Promise.resolve();
};

test('Android Back dismisses in-app surfaces but is not intercepted at home', async () => {
    const { context, window, navigations } = host();
    const active = new Set();
    window.CloseWatcher = class {
        constructor() { active.add(this); }
        addEventListener(name, callback) {
            assert.equal(name, 'close');
            this.onClose = callback;
        }
        destroy() { active.delete(this); }
        close() {
            this.destroy();
            return this.onClose();
        }
    };
    let openSurfaces = 2;
    context.setAppCanGoBack(true); // A cold launch can restore an open surface.
    context.configureAppBack(async () => {
        await Promise.resolve();
        context.setAppCanGoBack(--openSurfaces > 0);
    });

    assert.equal(active.size, 1);
    const closed = [...active][0].close();
    assert.equal(active.size, 0);
    await closed;
    assert.equal(openSurfaces, 1);
    assert.equal(active.size, 1);
    await [...active][0].close();
    assert.equal(openSurfaces, 0);
    assert.equal(active.size, 0);

    context.setAppCanGoBack(true);
    assert.equal(active.size, 1);
    context.setAppCanGoBack(false); // The in-app Back button can close a page too.
    assert.equal(active.size, 0);
    assert.deepEqual(navigations, []);
});

const notifiedChat = '8a0f6c4e-5d0a-4c55-9c93-1f0b2a7d4e61';
const notificationPick = (expires = Date.now() + 5 * 60_000) => `${expires}.${randomUUID()}`;
const pcKey = Buffer.from([4, ...Array.from({ length: 64 }, (_, index) => index)]).toString('base64url');
// Objects made inside a test's VM come from its own realm; compare their plain JSON.
const plain = value => JSON.parse(JSON.stringify(value));

/** A browser's push manager: the subscription it holds, and what was asked of it. */
function pushManager({ existing = null, endpoint = 'https://fcm.googleapis.com/fcm/send/browser' } = {}) {
    const calls = { subscribed: [], unsubscribed: 0 };
    const subscription = (key, url) => ({
        options: { applicationServerKey: key },
        toJSON: () => ({ endpoint: url, expirationTime: null, keys: { p256dh: 'BBrowserKey', auth: 'Secret' } }),
        async unsubscribe() {
            calls.unsubscribed++;
            manager.current = null;
            return true;
        }
    });
    const manager = {
        calls,
        current: existing ? subscription(existing.key, existing.endpoint ?? endpoint) : null,
        async getSubscription() { return manager.current; },
        async subscribe(options) {
            calls.subscribed.push(options);
            manager.current = subscription(options.applicationServerKey, endpoint);
            return manager.current;
        }
    };
    return manager;
}

function notificationCaches() {
    const saved = new Map();
    return {
        saved,
        async open(name) {
            return {
                async put(url, response) { saved.set(`${name} ${url}`, await response.text()); },
                async match(url) {
                    const text = saved.get(`${name} ${url}`);
                    return text === undefined ? undefined : { async json() { return JSON.parse(text); } };
                },
                async delete(url) { return saved.delete(`${name} ${url}`); }
            };
        }
    };
}

function viewportHost({
    height = 844, visibleHeight = height, offsetTop = 0, scale = 1,
    top = 59, right = 0, bottom = 34, left = 0, standalone = false,
    active = { tagName: 'BODY' }, userAgent = '', localStorage
} = {}) {
    const inputs = [];
    const frames = new Map();
    const observers = [];
    let frameId = 0;
    const bounds = { height, bottom: height, width: 390, left: 0, top: 0 };
    const out = { getBoundingClientRect: () => bounds };
    const viewport = eventTarget({ height: visibleHeight, offsetTop, scale });
    const rootStyle = new Map();
    const document = eventTarget({
        hidden: false,
        activeElement: active,
        documentElement: {
            dataset: {}, appendChild() {},
            style: {
                getPropertyValue: key => rootStyle.get(key) ?? '',
                setProperty: (key, value) => rootStyle.set(key, value)
            }
        },
        body: { appendChild: input => inputs.push(input) },
        getElementById: () => out,
        createElement: tag => {
            const classes = new Set();
            const attributes = new Map();
            return eventTarget({
                tagName: tag.toUpperCase(), style: {}, value: '',
                classList: {
                    add: name => classes.add(name),
                    remove: name => classes.delete(name),
                    toggle: (name, add) => add ? classes.add(name) : classes.delete(name),
                    contains: name => classes.has(name)
                },
                setAttribute: (name, value) => attributes.set(name, value),
                getAttribute: name => attributes.get(name),
                setSelectionRange(start, end) { this.selectionStart = start; this.selectionEnd = end; }
            });
        }
    });
    const window = eventTarget({
        visualViewport: viewport,
        requestAnimationFrame(callback) {
            const id = ++frameId;
            frames.set(id, callback);
            return id;
        }
    });
    const context = vm.createContext({
        document, window, localStorage, navigator: { standalone, userAgent }, queueMicrotask, Event,
        getComputedStyle: () => ({
            paddingTop: `${top}px`, paddingRight: `${right}px`,
            paddingBottom: `${bottom}px`, paddingLeft: `${left}px`
        }),
        ResizeObserver: class {
            constructor(callback) { observers.push(callback); }
            observe(element) { assert.equal(element, out); }
        }
    });
    vm.runInContext(source('browserHost.js')
        .replace(/^export /gm, '')
        .replace('import.meta.url', '"https://lumi.test/app/browserHost.js"'), context);
    const insets = [];
    return {
        context, document, window, viewport, bounds, frames, observers, inputs, insets,
        publish() { context.publishViewportInsets((...values) => insets.push(values)); },
        configure() { context.configureViewportInsets((...values) => insets.push(values)); },
        flush() {
            const pending = [...frames.values()];
            frames.clear();
            for (const callback of pending)
                callback();
        }
    };
}

test('portrait and landscape CSS safe areas retain their physical edge ordering', () => {
    for (const edges of [
        { top: 59, right: 0, bottom: 34, left: 0 },
        { top: 0, right: 59, bottom: 21, left: 59 }
    ]) {
        const app = viewportHost(edges);
        app.publish();
        assert.deepEqual(app.insets[0],
            [edges.top, edges.right, edges.bottom, edges.left, 0, 844]);
    }
});

test('Safari chrome and a stale dismissed keyboard are never treated as an active IME', () => {
    for (const active of [
        { tagName: 'BODY' },
        { tagName: 'TEXTAREA', readOnly: true },
        { tagName: 'INPUT', disabled: true }
    ]) {
        const app = viewportHost({ visibleHeight: 544, active });
        app.publish();
        assert.equal(app.insets[0][4], 0);
        assert.equal(app.insets[0][2], 34);
    }
});

test('keyboard overlap uses the current canvas and visual viewport offset without double shrinking', () => {
    for (const [height, visibleHeight, offsetTop, expected] of [
        [844, 544, 0, 300],
        [810, 510, 0, 300],
        [844, 510, 34, 300],
        [544, 544, 0, 0]
    ]) {
        const app = viewportHost({
            height, visibleHeight, offsetTop, active: { tagName: 'TEXTAREA' }
        });
        app.publish();
        assert.deepEqual(app.insets[0], [59, 0, 34, 0, expected, height]);
    }
});

test('standalone home-indicator exclusion and pinch zoom do not open a phantom keyboard', () => {
    for (const [visibleHeight, scale] of [[810, 1], [809.5, 1], [785, 1], [422, 2]]) {
        const app = viewportHost({
            visibleHeight, scale, standalone: true, userAgent: 'iPhone', active: { tagName: 'TEXTAREA' }
        });
        app.publish();
        assert.equal(app.insets[0][4], 0);
        assert.equal(app.document.documentElement.dataset.lumiStandalone, 'true');
    }
});

test('iPhone Home Screen apps and tabs use the visible height and cancel WebKit keyboard panning once', () => {
    for (const [standalone, height, visibleHeight, top, bottom, offsets] of [
        [true, 956, 543, 62, 34, [413, 351]],
        [false, 793, 443, 0, 0, [350]]
    ]) {
        const app = viewportHost({
            height, top, bottom, standalone, userAgent: 'iPhone', active: { tagName: 'TEXTAREA' }
        });
        app.configure();
        const pan = () => app.document.documentElement.style.getPropertyValue('--lumi-keyboard-pan');

        // Replay the device's pans and re-report after CSS has already aligned the canvas.
        app.viewport.height = visibleHeight;
        for (const [offset, rectTop] of [...offsets.map(offset => [offset, -offset]), [offsets.at(-1), 0]]) {
            app.viewport.offsetTop = offset;
            app.bounds.top = rectTop;
            app.bounds.bottom = height + rectTop;
            app.viewport.dispatch('scroll');
            app.flush();
            assert.deepEqual(app.insets.at(-1), [top, 0, bottom, 0, height - visibleHeight, height]);
            assert.equal(pan(), `${offset}px`);
        }

        app.viewport.height = height;
        app.viewport.offsetTop = 0;
        app.viewport.dispatch('resize');
        app.flush();
        assert.deepEqual(app.insets.at(-1), [top, 0, bottom, 0, 0, height]);
        assert.equal(pan(), '');
    }
});

test('viewport updates coalesce after layout and cover focus, rotation, host resize and resume', () => {
    const app = viewportHost({ visibleHeight: 544, active: { tagName: 'TEXTAREA' } });
    app.configure();
    assert.equal(app.insets[0][4], 300);
    assert.equal(app.observers.length, 1);

    app.window.dispatch('resize');
    app.viewport.dispatch('resize');
    app.viewport.dispatch('scroll');
    app.bounds.height = app.bounds.bottom = 810;
    assert.equal(app.frames.size, 1);
    app.flush();
    assert.deepEqual(app.insets.at(-1), [59, 0, 34, 0, 266, 810]);

    app.document.activeElement = { tagName: 'BODY' };
    app.document.dispatch('focusout');
    app.flush();
    assert.equal(app.insets.at(-1)[4], 0);

    for (const notify of [
        () => app.window.dispatch('orientationchange'),
        () => app.window.dispatch('pageshow'),
        () => app.observers[0](),
        () => app.document.dispatch('focusin'),
        () => app.document.dispatch('visibilitychange')
    ]) {
        const previous = app.insets.length;
        notify();
        app.flush();
        assert.equal(app.insets.length, previous + 1);
    }

    app.document.hidden = true;
    app.document.dispatch('visibilitychange');
    assert.equal(app.frames.size, 0);
    app.document.hidden = false;
    app.document.dispatch('visibilitychange');
    app.flush();
    assert.equal(app.insets.at(-1)[4], 0);
});

test('Android browsers resize the app above the keyboard instead of panning it', () => {
    const viewport = source('index.html').match(/<meta name="viewport" content="([^"]+)"/)[1];
    assert.match(viewport, /interactive-widget=resizes-content/);

    const app = viewportHost({ height: 544, active: { tagName: 'TEXTAREA' } });
    app.publish();
    assert.deepEqual(app.insets[0], [59, 0, 34, 0, 0, 544]);
});

test('browsers without visualViewport keep only their safe area', () => {
    const app = viewportHost({ active: { tagName: 'TEXTAREA' } });
    app.window.visualViewport = undefined;
    app.publish();
    assert.deepEqual(app.insets[0], [59, 0, 34, 0, 0, 844]);
});

test('native editors prevent Safari focus zoom while preserving larger typography', () => {
    const app = viewportHost();
    for (const fontSize of [14, 16, 18]) {
        app.context.showNativeTextInput(
            1, 84, 742, 260, 48, 0, 0, 390, 844, '', 'Message Lumi',
            true, 0, 'text', 'send', false, true, true, true,
            'Inter', fontSize, 400, 'normal', 20, 0, 0, 0, 0, 0, 'left', 'ltr', false);
        assert.equal(app.inputs[0].style.fontSize, `${Math.max(16, fontSize)}px`);
    }
    assert.equal(app.inputs.length, 1);
    assert.ok(!/user-scalable\s*=\s*no|maximum-scale\s*=\s*1/i.test(source('index.html')));
});

test('the long message editor owns its visible text even before focus', () => {
    const app = viewportHost();
    const value = 'A long paragraph.\n\n'.repeat(20);
    const args = [
        1, 20, 90, 350, 120, 20, 90, 350, 120, value, '', true, 5000,
        'text', 'enter', false, true, true, true,
        'Inter', 16, 400, 'normal', 20, 0, 12, 14, 12, 14, 'left', 'ltr', false, 0, false
    ];
    app.context.showNativeTextInput(...args, true, 'Edit message');
    const [input] = app.inputs;
    assert.equal(input.value, value);
    assert.equal(input.getAttribute('aria-label'), 'Edit message');
    assert.ok(input.classList.contains('draw-unfocused-text'));
    assert.ok(!input.classList.contains('focused'));

    app.context.showNativeTextInput(2, ...args.slice(1));
    assert.ok(!app.inputs[1].classList.contains('draw-unfocused-text'));
});

test('canceling the native file picker resolves its wait and allows another selection', async () => {
    const app = viewportHost();
    const inputs = [];
    const removed = [];
    const storage = {
        StorageProvider: {
            openFileDialog(...args) {
                assert.equal(this, storage.StorageProvider);
                assert.deepEqual(args, ['start', true, null, false, true]);
                const input = eventTarget({
                    tagName: 'INPUT', type: 'file', files: [],
                    remove() { removed.push(this); }
                });
                inputs.push(input);
                return new Promise(resolve => {
                    input.addEventListener('change', () => resolve({ files: input.files }));
                    app.document.dispatch('click', { target: input });
                });
            }
        }
    };
    app.context.configureFilePickerCancellation(storage);
    for (let attempt = 0; attempt < 2; attempt++) {
        const pending = storage.StorageProvider.openFileDialog('start', true, null, false, true);
        inputs[attempt].dispatch('cancel');
        assert.deepEqual((await pending).files, []);
        assert.equal(removed.at(-1), inputs[attempt]);
    }
    const selected = storage.StorageProvider.openFileDialog('start', true, null, false, true);
    inputs[2].files = [{ name: 'chosen.png' }];
    inputs[2].dispatch('change');
    assert.deepEqual((await selected).files, [{ name: 'chosen.png' }]);
    assert.equal(removed.length, 3);
});

test('Take photo asks the picker its input for the camera, and only for that pick', async () => {
    const app = viewportHost();
    const inputs = [];
    const storage = {
        StorageProvider: {
            openFileDialog() {
                const input = eventTarget({ tagName: 'INPUT', type: 'file', files: [], accept: '', attributes: new Map() });
                input.setAttribute = (name, value) => input.attributes.set(name, value);
                input.remove = () => {};
                inputs.push(input);
                return new Promise(resolve => {
                    input.addEventListener('change', () => resolve({ files: input.files }));
                    app.document.dispatch('click', { target: input });
                });
            }
        }
    };
    app.context.configureFilePickerCancellation(storage);

    app.context.setPickWithCamera(true);
    const photo = storage.StorageProvider.openFileDialog();
    assert.equal(inputs[0].accept, 'image/*');
    assert.equal(inputs[0].attributes.get('capture'), 'environment', 'a mobile browser opens its rear camera');
    inputs[0].files = [{ name: 'image.jpg' }];
    inputs[0].dispatch('change');
    assert.deepEqual((await photo).files, [{ name: 'image.jpg' }]);
    app.context.setPickWithCamera(false);

    const picked = storage.StorageProvider.openFileDialog();
    assert.equal(inputs[1].accept, '');
    assert.equal(inputs[1].attributes.has('capture'), false, 'Files and photos keeps the file chooser');
    inputs[1].dispatch('cancel');
    assert.deepEqual((await picked).files, []);
});

test('native picker errors still reach the caller without retaining its input or listeners', async () => {
    const app = viewportHost();
    let removed = false;
    const input = eventTarget({
        tagName: 'INPUT', type: 'file', files: [],
        remove() { removed = true; }
    });
    const storage = { StorageProvider: { openFileDialog() {
        app.document.dispatch('click', { target: input });
        throw new Error('Picker unavailable');
    } } };
    app.context.configureFilePickerCancellation(storage);
    await assert.rejects(storage.StorageProvider.openFileDialog(), /Picker unavailable/);
    assert.equal(removed, true);
    let changes = 0;
    input.addEventListener('change', () => changes++);
    input.dispatch('cancel');
    assert.equal(changes, 0, 'The canceled handler is removed after failure');
});

const workerEntry = `render-worker/${'a'.repeat(64)}/index.html`;

function pendingStartup() {
    let resolve;
    const promise = new Promise(done => resolve = done);
    return { promise, resolve };
}

function startup(failedModule, {
    storage = new Map(), storageError, poolReady, beforePairing, shared = true, atomics = Atomics,
    userAgent = 'Chrome/143.0.0.0', search = '', language, entry, renderThread = false,
    canvas = 'webgl2', supported = true, isolated = true, secure = true, localizationReady = Promise.resolve(),
    mainError, mainExitCode = 0, gateway, firstFrame, maxTouchPoints = 0, scheduler, onRuntime
} = {}) {
    const retry = eventTarget({ hidden: true });
    const recoveryHome = eventTarget({ hidden: true });
    const reload = eventTarget({});
    let goBack;
    const label = { textContent: 'Opening Lumi...', removeAttribute() {} };
    const splashClasses = new Set();
    const errors = [];
    const modules = [];
    const lifecycle = [];
    const warnings = [];
    const installed = [];
    const navigations = [];
    const recoveriesShown = [];
    let runtimeStopped = false;
    let moduleConfig;
    let workerProgress;
    let reloads = 0;
    let recoveries = 0;
    let started = false;
    let culture;
    let runtimeConfig = {};
    const location = new URL(`${secure ? 'https' : 'http'}://lumi.test/app/${renderThread ? workerEntry : ''}${search}`);
    const browserHost = viewportHost().context;
    let claimedInvitation;
    location.reload = () => reloads++;
    location.replace = url => navigations.push(url);
    const pwa = host({ storage, storageError, notifications: { userAgent } });
    const window = Object.assign(pwa.window, {
        location, isSecureContext: secure, crossOriginIsolated: isolated, localStorage: pwa.window.sessionStorage
    });
    Object.assign(pwa.context, {
        Worker: class {}, OffscreenCanvas: supported ? class {} : undefined, WebGL2RenderingContext: class {},
        SharedArrayBuffer: shared ? SharedArrayBuffer : undefined, Atomics: atomics,
        HTMLCanvasElement: class { transferControlToOffscreen() {} }
    });
    const mainUrl = new URL('main.js', location);
    const interop = {
        WaitForFirstFrame: () => firstFrame ?? Promise.resolve(),
        SetNativeTextInputText() {}, HandleNativeTextInputKey() {}, SetNativeTextInputFocus() {},
        SetApplicationActive() {}, CanApplyAppUpdate() {}, SetAppUpdateState() {}, SetNetworkAvailable() {},
        OpenChatFromNotification() {}, WebAppInstallationChanged() {}, RequestAppBack() {}
    };
    const notificationClicks = [];
    const runtime = {
        getConfig: () => ({ mainAssemblyName: 'Lumi.Mobile.Browser' }),
        getAssemblyExports: async () => ({ Lumi: { Mobile: { Browser: { BrowserInterop: interop } } } }),
        runMain: async (_, [appUrl, assets]) => {
            assert.equal(appUrl, location.href);
            assert.ok(!appUrl.includes('#lumi-pair='));
            lifecycle.push('app-start');
            started = true;
            if (mainError)
                throw mainError;
            if (beforePairing)
                await beforePairing;
            claimedInvitation = browserHost.takeWebInvitation();
            if (assets.includes('/render-worker/'))
                window.dispatch('lumi-render-worker-canvas', { detail: canvas });
            return mainExitCode;
        }
    };
    const dotnet = {
        withModuleConfig(value) { moduleConfig = value; return this; },
        withDiagnosticTracing() { return this; },
        withApplicationCulture(value) { culture = value; return this; },
        withConfig(value) { runtimeConfig = { ...runtimeConfig, ...value }; return this; },
        withEnvironmentVariable() { return this; },
        withApplicationArgumentsFromQuery() { return this; },
        create: async () => {
            assert.equal(typeof context.crypto.subtle, 'object');
            if (poolReady) {
                workerProgress();
                await poolReady;
            }
            lifecycle.push('runtime-created');
            onRuntime?.();
            return runtime;
        }
    };
    const context = vm.createContext({
        window, location, URL, URLSearchParams, Event, mainUrl, navigator: { onLine: true, userAgent, maxTouchPoints }, scheduler,
        lumiGatewayLaunch: gateway,
        history: { replaceState(_, __, href) { location.href = new URL(href, location).href; } },
        crypto: secure ? { subtle: {} } : { getRandomValues() {} },
        AbortSignal, WebAssembly, setTimeout: pwa.context.setTimeout, clearTimeout: pwa.context.clearTimeout,
        fetch: async () => entry
            ? { ok: true, async json() { return { entry }; } }
            : { status: 404 },
        getDotnetRuntime: () => ({ runtimeBuildInfo: { wasmEnableThreads: false } }),
        lumiLocalization: language
            ? { language, ready: localizationReady, text: (key, fallback) => fallback }
            : undefined,
        document: eventTarget({
            documentElement: { dataset: {} },
            getElementById: id => id === 'lumi-recovery-home' ? recoveryHome : retry,
            querySelector: () => ({
                classList: { contains: name => splashClasses.has(name), add: name => splashClasses.add(name) },
                querySelector: () => label
            })
        }),
        console: { error: error => errors.push(error), warn: (...args) => warnings.push(args) },
        async loadModule(name) {
            const url = new URL(name, mainUrl);
            name = url.pathname.startsWith('/app/render-worker/')
                ? `./${url.pathname.slice(5)}` : `./${url.pathname.slice('/app/'.length)}`;
            modules.push(name);
            if (name === failedModule)
                throw new Error(`HTTP 503 loading ${name}`);
            if (name.endsWith('/browserHost.js'))
                return { configureBrowserRecovery(retryRuntime) { reload.addEventListener('click', retryRuntime); },
                    setWebInvitation: browserHost.setWebInvitation, takeWebInvitation: browserHost.takeWebInvitation,
                    configureNativeTextInputs() {}, configureViewportInsets() {}, configureMediaPreviews() {}, configureDocumentPreviews() {},
                    configureMicrophone() {},
                    recoverFromGraphicsLoss: options => recoveriesShown.push(options),
                    isRuntimeStopped: () => runtimeStopped, showRuntimeRecovery: () => runtimeStopped = true,
                    configureFilePickerCancellation() { lifecycle.push('picker-prepared'); } };
            if (name.endsWith('/_content/Avalonia.Browser/storage.js')) {
                lifecycle.push('storage-loaded');
                return { StorageProvider: {} };
            }
            if (name.endsWith('/pwaHost.js'))
                return {
                    isAndroidDevice: pwa.context.isAndroidDevice,
                    supportsRenderWorker: pwa.context.supportsRenderWorker,
                    checkAppUpdate() {}, registerAppCache() {}, prepareAppCache() {}, reloadWebApp: () => recoveries++,
                    listenForNotificationClicks() {},
                    openRecoveryChatList: copyFree => navigations.push(copyFree === true ? 'copy-free chat list' : 'chat list'),
                    retryAfterCrash: pwa.context.retryAfterCrash,
                    configureAppLifecycle() {}, configureAppUpdates() {},
                    configureAppBack(callback) {
                        assert.ok(started);
                        goBack = callback;
                    },
                    configureWebAppInstallation() {},
                    configureNotificationClicks(open) {
                        lifecycle.push('notification-clicks');
                        notificationClicks.push(open);
                    }
                };
            if (name.endsWith('/_framework/dotnet.js'))
                return { dotnet };
            if (name === './httpDigest.js')
                return import(`data:text/javascript,${encodeURIComponent(source('httpDigest.js'))}`);
            if (name.endsWith('/renderWorkerRuntime.js'))
                return {
                    configureRenderWorker(builder, progress) { workerProgress = progress; return builder; },
                    verifyRenderWorkerRuntime() { lifecycle.push('checked-worker-ABI'); }
                };
            if (name === './workerFrames.js')
                return { installWorkerFrames: options => installed.push(options) };
            throw new Error(`Unexpected fixture module ${name}`);
        }
    });
    const main = source('main.js')
        .replace('import.meta.url', 'mainUrl.href')
        .replace(/^import\s+\{([^}]+)\}\s+from\s+(['"])([^'"]+)\2;/gm,
            'const {$1} = await loadModule("$3");')
        .replace(/\bimport\s*\(/g, 'loadModule(');
    const ready = vm.runInContext(`(async () => { ${main} })()`, context)
        .catch(error => errors.push(error));
    return {
        retry, label, errors, modules, ready, installed, warnings, lifecycle, interop, notificationClicks,
        window, navigations, recoveriesShown, recoveryHome, reload, goBack: () => goBack(),
        timers: pwa.timers, document: context.document,
        get splashVisible() { return !splashClasses.has('splash-close'); },
        get inputsHidden() { return !!context.document.documentElement.dataset.lumiRenderBoot; },
        get runtimeStopped() { return runtimeStopped; },
        get moduleConfig() { return moduleConfig; },
        get claimedInvitation() { return claimedInvitation; },
        get started() { return started; },
        get reloads() { return reloads; },
        get recoveries() { return recoveries; },
        get culture() { return culture; },
        get runtimeConfig() { return runtimeConfig; }
    };
}

test('a web invitation reaches the app without remaining in history, even if startup fails', async () => {
    const search = `?lumi-home=1#lumi-pair=${'a'.repeat(64)}`;
    for (const failure of [null, './_framework/dotnet.js']) {
        const app = startup(failure, { search });
        await app.ready;
        assert.equal(app.window.location.href, 'https://lumi.test/app/?lumi-home=1');
        assert.equal(app.started, !failure);
        assert.equal(app.claimedInvitation, failure ? undefined : 'a'.repeat(64));
    }
});

test('a worker fallback hands off an invitation exactly until the app claims it for pairing', async () => {
    const invitation = `#lumi-pair=${'c'.repeat(64)}`;
    const options = { entry: workerEntry, search: invitation };
    const bootstrap = startup(`./${workerEntry.replace('index.html', '_framework/dotnet.js')}`, options);
    await bootstrap.ready;
    assert.equal(bootstrap.started, false);
    assert.equal(bootstrap.window.location.hash, '');
    assert.deepEqual(bootstrap.navigations, [`https://lumi.test/app/?renderer=copy-free${invitation}`]);

    const pending = pendingStartup();
    const stalled = startup(null, { ...options, beforePairing: pending.promise });
    await new Promise(done => setImmediate(done));
    assert.equal(stalled.started, true);
    assert.equal(stalled.window.location.hash, '');
    [...stalled.timers.values()][0].callback();
    pending.resolve();
    await stalled.ready;
    assert.deepEqual(stalled.navigations, bootstrap.navigations);
    assert.equal(stalled.claimedInvitation, null, 'Late startup must not reuse the ticket sent to the fallback');

    const manual = startup(null, { ...options, mainError: new Error('managed startup failed') });
    await manual.ready;
    assert.deepEqual(manual.navigations, []);
    manual.reload.dispatch('click');
    assert.deepEqual(manual.navigations, bootstrap.navigations);

    const managed = startup(null, { ...options, canvas: 'webgl' });
    await managed.ready;
    assert.equal(managed.started, true);
    assert.equal(managed.claimedInvitation, 'c'.repeat(64));
    assert.deepEqual(managed.navigations, ['https://lumi.test/app/?renderer=copy-free']);
});

test('the Android setup page puts a QR invitation only in the Lumi intent, never in the APK link', async () => {
    const ticket = 'F'.repeat(64);
    const location = new URL(`https://lumi.test/app/android.html?version=1.2.3#lumi-pair=${ticket}`);
    const open = {}, download = {};
    let codeStep = true;
    const controls = {
        '#open-lumi': open, '#download-apk': download, '#version-label': {},
        '#code-step': { remove() { codeStep = false; } }
    };
    await vm.runInNewContext(`(async () => { ${source('android-install.js')} })()`, {
        location, URLSearchParams, document: { querySelector: id => controls[id] },
        history: { replaceState(_, __, href) { location.href = new URL(href, location).href; } }
    });
    assert.equal(location.href, 'https://lumi.test/app/android.html?version=1.2.3');
    assert.equal(codeStep, false);
    assert.ok(!download.href.includes(ticket));
    assert.ok(open.href.includes(`package=com.lumi.mobile;S.lumiInvitation=${ticket};`));
    assert.ok(open.href.endsWith(`S.browser_fallback_url=${encodeURIComponent(download.href)};end`));
});

test('Android sign-in hands only the encrypted reply back to the app on the same private tunnel', async () => {
    const origin = 'https://fs3t88qv-47653.euw.devtunnels.ms';
    const proof = 'A'.repeat(112);
    for (const scenario of ['ready', 'wrong-origin', 'gateway', 'expired']) {
        const location = new URL(`/app/android-sign-in.html?request=${proof}`,
            scenario === 'wrong-origin' ? `${origin}.example.test` : origin);
        const nodes = { '#ready': { hidden: true }, '#return': {}, '#status': {} };
        let post;
        await vm.runInNewContext(`(async () => { ${source('android-sign-in.js')} })()`, {
            location, URLSearchParams, AbortSignal, document: { querySelector: id => nodes[id] },
            history: { replaceState(_, __, href) { location.href = new URL(href, location).href; } },
            fetch: async (url, options) => {
                post = { url, ...options };
                return {
                    ok: scenario !== 'expired', status: scenario === 'expired' ? 401 : 200,
                    headers: { get: key => scenario !== 'gateway' && key === 'X-Lumi-Response' ? 'remote' : null },
                    json: async () => 'sealed+reply/=='
                };
            }
        });
        assert.equal(location.search, '');
        assert.equal(!!post, scenario !== 'wrong-origin');
        if (post) {
            assert.equal(post.url, '/lumi/tunnel-sign-in');
            assert.equal(post.method, 'POST');
            assert.equal(post.mode, 'same-origin');
            assert.equal(post.redirect, 'error');
            assert.deepEqual({ ...post.headers }, { 'X-Lumi-Tunnel-Proof': proof });
        }
        assert.equal(nodes['#ready'].hidden, scenario !== 'ready');
        assert.equal(nodes['#return'].href, scenario === 'ready'
            ? `intent://connect?server=${encodeURIComponent(origin)}#Intent;scheme=lumi;package=com.lumi.mobile;` +
              `S.lumiTunnelProof=${proof};S.lumiTunnelReply=sealed%2Breply%2F%3D%3D;end`
            : undefined);
    }
});

test('a failed PWA host import exposes the startup error and a working retry without that module', async () => {
    const app = startup('./pwaHost.js');
    await app.ready;
    assert.equal(app.retry.hidden, false);
    assert.match(app.label.textContent, /Lumi could not start:.*503.*pwaHost\.js/);
    assert.ok(!app.modules.includes('./_framework/dotnet.js'));
    app.retry.dispatch('click');
    assert.equal(app.reloads, 1);
    assert.equal(app.recoveries, 0);
});

test('a runtime import failure retains explicit PWA recovery once the host module loaded', async () => {
    const app = startup('./_framework/dotnet.js');
    await app.ready;
    assert.equal(app.retry.hidden, false);
    assert.match(app.label.textContent, /Lumi could not start:.*503.*dotnet\.js/);
    app.retry.dispatch('click');
    assert.equal(app.recoveries, 1);
    assert.equal(app.reloads, 0);
});

test('picker preparation requires the runtime, precedes app startup, and fails without preventing chatting', async () => {
    const ready = startup(null);
    await ready.ready;
    assert.deepEqual(ready.lifecycle, ['runtime-created', 'storage-loaded', 'picker-prepared', 'app-start', 'notification-clicks']);
    assert.equal(ready.errors.length, 0);
    assert.equal(ready.warnings.length, 0);
    const failed = startup('./_content/Avalonia.Browser/storage.js');
    await failed.ready;
    assert.equal(failed.started, true);
    assert.equal(failed.errors.length, 0);
    assert.match(failed.warnings[0][0], /attachment picker could not be prepared/);
});

test('both renderers keep the splash exclusive until Avalonia presents the first screen', async () => {
    for (const options of [{}, { userAgent: 'Android Chrome/145', entry: workerEntry }]) {
        const { promise: firstFrame, resolve: presented } = pendingStartup();
        const app = startup(null, { ...options, firstFrame });
        await new Promise(resolve => setImmediate(resolve));
        assert.equal(app.started, true);
        assert.equal(app.splashVisible, true);
        assert.equal(app.inputsHidden, true);
        presented();
        await app.ready;
        assert.equal(app.splashVisible, false);
        assert.equal(app.inputsHidden, false);
        assert.deepEqual(app.errors, []);
    }
});

test('a touch is answered while the finger is still down: a touch page keeps Avalonia off the scheduler', async () => {
    for (const [maxTouchPoints, scheduled] of [[5, false], [0, true]]) {
        const scheduler = { postTask() {} };
        // Avalonia picks how it posts its work when its script loads, with the runtime.
        const app = startup(null, { maxTouchPoints, scheduler, onRuntime: () => assert.equal(!!scheduler.postTask, scheduled) });
        await app.ready;
        assert.equal(app.started, true);
        assert.deepEqual(app.errors, []);
    }
    const safari = startup(null, { maxTouchPoints: 5 });
    await safari.ready;
    assert.equal(safari.started, true);
    assert.deepEqual(safari.errors, []);
});

test('the runtime starts in the page language and loads every translated resource assembly', async () => {
    const english = startup(null);
    await english.ready;
    assert.equal(english.culture, 'en');
    assert.equal(english.runtimeConfig.loadAllSatelliteResources, true);
    const japanese = startup(null, { language: 'ja', localizationReady: new Promise(() => {}) });
    await japanese.ready;
    assert.equal(japanese.culture, 'ja');
    assert.equal(japanese.started, true);
    assert.equal(japanese.errors.length, 0);
});

test('without a worker package, Android Chromium keeps the copy-free clock and preserves explicit overrides', async () => {
    for (const [userAgent, search, mode] of [
        ['Android 15 Chrome/143.0.0.0', '', 'clock'],
        ['Android 15 SamsungBrowser/30 Chrome/143.0.0.0', '', 'clock'],
        ['Android 15 Firefox/143.0', '', 'direct'],
        ['Windows Chrome/143.0.0.0', '', 'direct'],
        ['iPhone Safari/605.1', '', 'direct'],
        ['Android 15 Chrome/143.0.0.0', '?workerframes=0', 'direct'],
        ['Android 15 Chrome/143.0.0.0', '?workerframes=1', 'bitmap'],
        ['Windows Chrome/143.0.0.0', '?workerframes=1', 'bitmap'],
        ['Windows Chrome/143.0.0.0', '?workerframes=clock', 'clock']
    ]) {
        const app = startup(null, { userAgent, search });
        await app.ready;
        assert.equal(app.installed.length, mode === 'direct' ? 0 : 1, `${userAgent} ${search}`);
        if (mode !== 'direct') {
            assert.equal(app.installed[0].showStatus, mode === 'bitmap');
            assert.equal(app.installed[0].presentBitmaps, mode === 'bitmap');
        }
        assert.equal(app.started, true);
        assert.equal(app.errors.length, 0);
        assert.ok(!app.modules.includes('./pwaDiagnostics.js'));
    }
});

test('an isolated capable document loads the worker in place independently of the browser name', async () => {
    for (const userAgent of ['Android Chrome/145', 'Windows NT 10.0 Chrome/158 Edg/158', 'X11; Linux x86_64 Chrome/158',
        'Firefox/162', 'iPhone CriOS/158 Safari/605']) {
        const app = startup(null, { userAgent, entry: workerEntry, search: '?lumi-chat=chat' });
        await app.ready;
        assert.deepEqual(app.navigations, []);
        assert.equal(app.window.location.pathname, '/app/');
        assert.equal(app.window.location.search, '?lumi-chat=chat');
        assert.equal(app.started, true);
        assert.ok(app.modules.includes(`./${workerEntry.replace('index.html', '_framework/dotnet.js')}`));
        assert.equal(app.label.textContent, 'Opening Lumi...');
        assert.ok(!app.modules.includes('./_framework/dotnet.js'));
        assert.equal(app.errors.length, 0);
    }
    for (const options of [{ supported: false }, { shared: false }, { isolated: false }, { entry: '../_framework/index.html' },
        { userAgent: 'Firefox/143', atomics: {} },
        { userAgent: 'Windows Chrome/158', isolated: false }, { userAgent: 'iPhone CriOS/158 Safari/605', isolated: false },
        { search: '?workerframes=clock' }, { search: '?renderer=copy-free' }]) {
        const fallback = startup(null, { userAgent: 'Android Chrome/145', entry: workerEntry, ...options });
        await fallback.ready;
        assert.deepEqual(fallback.navigations, []);
        assert.equal(fallback.started, true);
        assert.ok(fallback.modules.includes('./_framework/dotnet.js'));
        assert.equal(fallback.errors.length, 0);
    }
});

test('an interrupted launch skips only that worker revision and commits success only after an actual frame', async () => {
    const storage = new Map();
    const options = { storage, entry: workerEntry };
    const { promise: firstFrame, resolve } = pendingStartup();
    const interrupted = startup(null, { ...options, firstFrame, search: `?lumi-chat=private#lumi-pair=${'c'.repeat(64)}` });
    await new Promise(done => setImmediate(done));
    assert.equal(interrupted.started, true);
    assert.equal(interrupted.splashVisible, true);
    assert.equal(storage.size, 1);
    assert.doesNotMatch([...storage.values()][0], /private|lumi-pair|cccccccc/);
    const restarted = startup(null, options);
    await restarted.ready;
    assert.ok(restarted.modules.includes('./_framework/dotnet.js'));
    assert.equal(restarted.modules.some(name => name.endsWith('renderWorkerRuntime.js')), false);
    const direct = startup(null, { ...options, renderThread: true });
    await direct.ready;
    assert.deepEqual(direct.navigations, ['https://lumi.test/app/?renderer=copy-free']);
    assert.equal(direct.started, false);
    const next = startup(null, { storage, entry: `render-worker/${'b'.repeat(64)}/index.html` });
    await next.ready;
    assert.ok(next.lifecycle.includes('checked-worker-ABI'));
    assert.equal(storage.size, 0);
    resolve();
    await interrupted.ready;
});

test('a normal navigation before first paint and a completed launch both let the worker start again', async () => {
    const storage = new Map();
    const { promise: firstFrame, resolve } = pendingStartup();
    const app = startup(null, { entry: workerEntry, storage, firstFrame });
    await new Promise(done => setImmediate(done));
    assert.equal(storage.size, 1);
    app.window.dispatch('pagehide');
    assert.equal(storage.size, 0);
    resolve();
    await app.ready;
    const restart = startup(null, { entry: workerEntry, storage });
    await restart.ready;
    assert.ok(restart.lifecycle.includes('checked-worker-ABI'));
    assert.equal(storage.size, 0);
});

test('a stalled runtime or missing first frame falls back once; late callbacks cannot reveal the failed app', async () => {
    for (const phase of ['poolReady', 'firstFrame']) {
        const pending = pendingStartup();
        const app = startup(null, { entry: workerEntry, search: '?lumi-chat=chat', [phase]: pending.promise });
        await new Promise(done => setImmediate(done));
        assert.equal(app.started, phase === 'firstFrame');
        const [deadline] = app.timers.values();
        assert.ok(deadline.ms <= 30_000);
        app.document.hidden = true;
        deadline.callback();
        assert.deepEqual(app.navigations, []);
        app.document.hidden = false;
        app.document.dispatch('visibilitychange');
        [...app.timers.values()].at(-1).callback();
        pending.resolve();
        await app.ready;
        assert.deepEqual(app.navigations, ['https://lumi.test/app/?lumi-chat=chat&renderer=copy-free']);
        assert.equal(app.splashVisible, true);
        assert.equal(app.started, phase === 'firstFrame');
    }
    const blocked = startup(null, { entry: workerEntry, storageError: new Error('unavailable') });
    await blocked.ready;
    assert.ok(blocked.modules.includes('./_framework/dotnet.js'));
});

test('a suspended launch gets a fresh deadline on resume even if the old timer never ran while hidden', async () => {
    const pending = pendingStartup();
    const app = startup(null, { entry: workerEntry, firstFrame: pending.promise });
    await new Promise(done => setImmediate(done));
    const [deadline] = app.timers.values();
    app.document.hidden = true;
    app.document.dispatch('visibilitychange');
    assert.equal(app.timers.size, 0);
    app.document.hidden = false;
    app.document.dispatch('visibilitychange');
    const [resumed] = app.timers.values();
    assert.notEqual(resumed, deadline);
    assert.equal(resumed.ms, deadline.ms);
    pending.resolve();
    await app.ready;
    assert.equal(app.splashVisible, false);
    assert.equal(app.timers.size, 0);
    assert.deepEqual(app.navigations, []);
});

test('an abort before the managed entry point can fall back, without running the aborted app', async () => {
    const pending = pendingStartup();
    const app = startup(null, { entry: workerEntry, poolReady: pending.promise });
    await new Promise(done => setImmediate(done));
    app.moduleConfig.onAbort('worker bootstrap failed');
    app.moduleConfig.onExit(1);
    pending.resolve();
    await app.ready;
    assert.deepEqual(app.navigations, ['https://lumi.test/app/?renderer=copy-free']);
    assert.equal(app.started, false);
});

test('a failed worker boot falls back immediately, and live worker graphics loss recovers automatically', async () => {
    const worker = { userAgent: 'Android Chrome/145', entry: workerEntry };
    const failed = startup(null, { ...worker, canvas: 'webgl' });
    await failed.ready;
    assert.deepEqual(failed.navigations, ['https://lumi.test/app/?renderer=copy-free']);
    const live = startup(null, worker);
    await live.ready;
    assert.ok(live.lifecycle.includes('checked-worker-ABI'));
    assert.deepEqual(live.installed, []);
    live.window.dispatch('lumi-render-worker-context-lost');
    assert.equal(live.recoveriesShown.length, 1);
    assert.equal(live.recoveriesShown[0].canFallbackToCopyFree, true);
    live.recoveriesShown[0].onReload();
    assert.equal(live.reloads, 1);
    live.recoveriesShown[0].onFallback();
    assert.deepEqual(live.navigations, ['https://lumi.test/app/?renderer=copy-free']);

    const crashed = startup(null, worker);
    await crashed.ready;
    crashed.window.dispatch('lumi-render-worker-error', { detail: 'worker crash' });
    assert.equal(crashed.runtimeStopped, true);
    assert.equal(crashed.recoveriesShown.length, 0);
    assert.deepEqual(crashed.navigations, []);
});

test('only a fatal runtime signal opens manual recovery; duplicate and late worker events never navigate', async () => {
    for (const signal of ['abort', 'exit', 'rejection', 'trap']) {
        const app = startup(null, { userAgent: 'Android Chrome/145', entry: workerEntry });
        await app.ready;
        app.moduleConfig.onExit(0);
        app.window.dispatch('unhandledrejection', { reason: new Error('Preview unavailable') });
        assert.equal(app.runtimeStopped, false);
        if (signal === 'abort') app.moduleConfig.onAbort('abort');
        if (signal === 'exit') app.moduleConfig.onExit(1);
        if (signal === 'rejection') app.window.dispatch('unhandledrejection', { reason: { name: 'ExitStatus', status: 1 } });
        if (signal === 'trap') app.window.dispatch('error', { error: new WebAssembly.RuntimeError('unhandled trap') });
        assert.equal(app.runtimeStopped, true, signal);
        app.moduleConfig.onExit(1);
        app.window.dispatch('lumi-render-worker-context-lost');
        app.window.dispatch('lumi-render-worker-error', { detail: 'already stopped' });
        assert.equal(app.recoveriesShown.length, 0);
        assert.equal(app.reloads, 0);
        assert.deepEqual(app.navigations, []);
        app.recoveryHome.dispatch('click');
        assert.deepEqual(app.navigations, ['chat list']);
    }
});

test('a failed managed entry point stops before waiting for the worker canvas or retrying the same screen', async () => {
    for (const failure of [{ mainError: new Error('managed startup failed') }, { mainExitCode: 1 }]) {
        const app = startup(null, { userAgent: 'Android Chrome/145', entry: workerEntry, ...failure });
        await app.ready;
        assert.equal(app.runtimeStopped, true);
        assert.deepEqual(app.navigations, []);
        assert.equal(app.notificationClicks.length, 0);
        app.reload.dispatch('click');
        app.recoveryHome.dispatch('click');
        assert.deepEqual(app.navigations, ['https://lumi.test/app/?renderer=copy-free', 'copy-free chat list']);
    }
});

test('a fatal signal caught by a managed callback still opens recovery, without converting ordinary errors to crashes', async () => {
    const app = startup(null);
    const exit = Object.assign(new Error('runtime exited'), { name: 'ExitStatus', status: 1 });
    app.interop.OpenChatFromNotification = async id => { throw id ? exit : new Error('chat unavailable'); };
    app.interop.RequestAppBack = () => { throw new WebAssembly.RuntimeError('UI stopped'); };
    await app.ready;
    const [open] = app.notificationClicks;
    await assert.rejects(open(''), /chat unavailable/);
    assert.equal(app.runtimeStopped, false);
    await assert.rejects(open(notifiedChat), /runtime exited/);
    assert.equal(app.runtimeStopped, true);
    const back = startup(null);
    back.interop.RequestAppBack = app.interop.RequestAppBack;
    await back.ready;
    assert.throws(() => back.goBack(), WebAssembly.RuntimeError);
    assert.equal(back.runtimeStopped, true);
    assert.deepEqual(back.navigations, []);
});

async function tunnelLaunch({ ready = true, isolated = true } = {}) {
    const location = new URL('https://private-47654.uks1.devtunnels.ms/app/');
    const app = host({ origin: location.origin, controller: {
        postMessage(message, [port]) {
            assert.equal(message.type, 'lumi-installed');
            port.postMessage({ ready, renderer: 'worker' });
        }
    } });
    app.window.crossOriginIsolated = isolated;
    Object.assign(app.context, { location, Worker: class {}, OffscreenCanvas: class {}, WebGL2RenderingContext: class {},
        HTMLCanvasElement: class { transferControlToOffscreen() {} } });
    const launch = { modules: [], timers: [] };
    const context = vm.createContext({
        location, URL, console, AbortController, setTimeout: callback => launch.timers.push(callback),
        async loadModule(url) {
            launch.modules.push(new URL(url, location).pathname);
            return {
                prepareTunnelLaunch(opened) { launch.opened = opened; return pending; },
                canStartFromCache: app.context.canStartFromCache
            };
        }
    });
    const pending = vm.runInContext('new Promise(resolve => globalThis.answer = resolve)', context);
    launch.answer = context.answer;
    launch.boot = vm.runInContext(source('startup.js').replaceAll('import(', 'loadModule('), context);
    launch.gateway = () => context.lumiGatewayLaunch();
    await settle();
    return launch;
}

test('only a locally ready renderer starts ahead of a private gateway check', async () => {
    for (const [ready, isolated] of [[true, true], [false, true], [true, false]]) {
        const launch = await tunnelLaunch({ ready, isolated });
        assert.equal(launch.modules.includes('/app/main.js'), ready && isolated);
        launch.answer('connected');
        await launch.boot;
        assert.equal(launch.modules.at(-1), '/app/main.js');
    }
});

test('a gateway that does not answer holds a cached app up only briefly, and cannot send it away once it opens', async () => {
    const launch = await tunnelLaunch();
    const answers = [];
    void launch.gateway().then(answer => answers.push(answer));
    await settle();
    assert.deepEqual([answers, launch.opened.aborted], [[], false], 'it can still be sent to sign in');
    launch.timers.forEach(expire => expire());
    await settle();
    assert.deepEqual([answers, launch.opened.aborted], [[undefined], true]);

    // On a slow phone the gateway has until the app is ready.
    const slowPhone = await tunnelLaunch();
    slowPhone.timers.forEach(expire => expire());
    await settle();
    assert.equal(slowPhone.opened.aborted, false);
    slowPhone.answer('navigating');
    await settle();
    assert.equal(await slowPhone.gateway(), 'navigating');
});

test('an overlapped runtime never starts the paired client during sign-in navigation', async () => {
    let release;
    const answer = new Promise(resolve => release = resolve);
    const app = startup(null, { gateway: () => answer });
    await new Promise(resolve => setImmediate(resolve));
    assert.ok(app.lifecycle.includes('runtime-created'));
    assert.equal(app.started, false);
    release('navigating');
    await app.ready;
    assert.equal(app.started, false);
    assert.deepEqual(app.errors, []);
});

test('a failed worker entry module falls back without executing any of its imports', async () => {
    const navigations = [];
    const location = new URL(`https://lumi.test/app/${workerEntry}?lumi-chat=chat`);
    location.replace = url => navigations.push(url);
    const window = eventTarget();
    const timers = new Map();
    const context = {
        URL, location, window, Event, console: { error() {} },
        setTimeout(callback) { timers.set(1, callback); return 1; },
        clearTimeout(key) { timers.delete(key); },
        async loadModule(url) {
            assert.equal(url.href, new URL('main.js', location).href);
            throw new Error('Failed to fetch browserHost.js');
        }
    };
    const run = source('startup.js').replace("await import(new URL('./main.js'", "await loadModule(new URL('./main.js'");
    await vm.runInNewContext(run, context);
    assert.deepEqual(navigations, ['https://lumi.test/app/?lumi-chat=chat&renderer=copy-free']);
});

test('a worker module download failure still starts the normal app and reports the fallback', async () => {
    const app = startup('./workerFrames.js', { userAgent: 'Android Chrome/143.0.0.0' });
    await app.ready;
    assert.equal(app.started, true);
    assert.equal(app.warnings.length, 1);
    assert.equal(app.errors.length, 0);
    assert.equal(app.retry.hidden, true);
});

test('notification taps reach the app only once it runs', async () => {
    const app = startup(null);
    await app.ready;
    assert.equal(app.notificationClicks.length, 1);
    assert.ok(app.lifecycle.indexOf('notification-clicks') > app.lifecycle.indexOf('app-start'));
});

function waitingWorker() {
    const messages = [];
    return eventTarget({
        state: 'installed',
        messages,
        postMessage: message => messages.push(message.type)
    });
}

test('startup and duplicate resume events do not initiate extra handshakes', () => {
    const app = host();
    const active = [];
    app.context.configureAppLifecycle(value => active.push(value));
    app.window.dispatch('pageshow');
    app.window.launchQueue.consume();
    assert.deepEqual(active, []);

    app.document.hidden = true;
    app.document.dispatch('visibilitychange');
    app.window.dispatch('pagehide');
    app.window.dispatch('pageshow');
    assert.deepEqual(active, [false]);

    app.document.hidden = false;
    app.document.dispatch('visibilitychange');
    app.window.dispatch('pageshow');
    app.window.launchQueue.consume();
    assert.deepEqual(active, [false, true]);
});

test('a hidden startup and BFCache pagehide/pageshow publish the actual active state', () => {
    const app = host({ hidden: true });
    const active = [];
    app.context.configureAppLifecycle(value => active.push(value));
    assert.deepEqual(active, [false]);
    app.document.hidden = false;
    app.window.dispatch('pageshow');
    app.window.dispatch('pagehide');
    app.window.dispatch('pageshow');
    assert.deepEqual(active, [false, true, false, true]);
});

test('browser theme follows explicit Lumi choices, OS mode, and the active top surface color', () => {
    const app = host({ dark: true });
    assert.equal(app.meta.content, '#18181b');
    assert.equal(app.document.documentElement.style.backgroundColor, '#18181b');
    app.context.setTheme('Dark', true);
    assert.equal(app.meta.content, '#242428');
    assert.equal(app.document.documentElement.style.backgroundColor, '#242428');
    app.context.setTheme('Light', false);
    assert.equal(app.meta.content, '#f5f5f7');
    app.media.dispatch('change');
    assert.equal(app.meta.content, '#f5f5f7');
    app.context.setTheme('Light', true);
    assert.equal(app.meta.content, '#fafafb');
    app.context.setTheme('Dark', false);
    app.media.matches = false;
    app.media.dispatch('change');
    assert.equal(app.meta.content, '#18181b');
    app.context.setTheme('System');
    assert.equal(app.meta.content, '#f5f5f7');
    app.media.matches = true;
    app.media.dispatch('change');
    assert.equal(app.meta.content, '#18181b');
    assert.equal(app.document.documentElement.style.colorScheme, 'dark');
});

test('explicit recovery reaches the same origin and removes its cache-bypass marker after startup', () => {
    const app = host();
    app.context.reloadWebApp();
    assert.deepEqual(app.navigations, ['https://lumi.test/app/?lumi-refresh=1']);
    app.window.location.href = 'https://lumi.test/app/?lumi-refresh=1&other=kept';
    app.context.configureAppLifecycle(() => {});
    assert.equal(app.window.location.href, 'https://lumi.test/app/?other=kept');
});

test('the versioned worker uses the canonical install scope and cache recovery entry', async () => {
    const app = host();
    app.window.location.href = `https://lumi.test/app/${workerEntry}`;

    await app.context.checkAppUpdate();
    app.context.reloadWebApp();

    assert.equal(app.registrations.length, 1);
    assert.equal(app.reloads, 0);
    assert.deepEqual(app.navigations, ['https://lumi.test/app/?lumi-refresh=1']);
});

test('gateway sign-in is a separate manual navigation and does not rebuild the cache', () => {
    const origin = 'https://private-47654.uks1.devtunnels.ms';
    const app = host({ origin });
    app.context.configureAppLifecycle(() => {});
    assert.deepEqual(app.navigations, []);
    assert.equal(app.context.signInToGateway(), true);
    assert.deepEqual(app.navigations, [`${origin}/app/?lumi-signin=1`]);
    assert.equal(app.registrations.length, 0, 'Sign-in must not rebuild the app cache');
});

test('recovery home survives a gateway handoff but never replays the failed chat or its notification action', () => {
    const origin = 'https://private-47654.uks1.devtunnels.ms';
    const app = host({ origin });
    const pick = notificationPick();
    app.window.location.href = `${origin}/app/${workerEntry}?lumi-chat=${notifiedChat}&lumi-pick=${pick}&renderer=copy-free&unrelated=1`;
    app.context.openRecoveryChatList();
    assert.deepEqual(app.navigations, [`${origin}/app/?lumi-home=1&renderer=copy-free`]);
    app.window.location.href = `${app.navigations[0]}&lumi-chat=${notifiedChat}&lumi-pick=${pick}`;
    app.context.signInToGateway();
    assert.equal(app.navigations[1], `${origin}/app/?lumi-signin=1&lumi-home=1&renderer=copy-free`);
    app.context.configureAppLifecycle(() => {});
    const unexpected = () => assert.fail('recovery must not open or send from the old notification');
    app.context.configureNotificationClicks(unexpected, unexpected);
    assert.equal(app.window.location.href, `${origin}/app/?renderer=copy-free`);
    app.window.location.href += `&lumi-chat=${notifiedChat}&lumi-pick=${pick}`;
    app.context.retryAfterCrash();
    assert.equal(app.navigations[2], `${origin}/app/?renderer=copy-free`);
});

test('gateway sign-in strips stale recovery markers without carrying unrelated query values', () => {
    const origin = 'https://private-47654.uks1.devtunnels.ms';
    const app = host({ origin });
    app.window.location.href = `${origin}/app/?lumi-refresh=1&workerframes=0&token=SECRET`;
    app.context.signInToGateway();
    assert.deepEqual(app.navigations, [`${origin}/app/?lumi-signin=1&workerframes=0`]);
    app.window.location.href = `${origin}/app/?lumi-signin=1&lumi-refresh=1&other=kept`;
    app.context.configureAppLifecycle(() => {});
    assert.equal(app.window.location.href, `${origin}/app/?other=kept`);
});

test('Microsoft sign-in is restricted to an HTTPS Dev Tunnel origin', () => {
    for (const origin of [
        'https://lumi.test', 'http://private-47654.uks1.devtunnels.ms',
        'https://private-47654.uks1.devtunnels.ms.attacker.test', 'https://my-pc.example.ts.net'
    ]) {
        const app = host({ origin });
        assert.equal(app.context.signInToGateway(), false, origin);
        assert.equal(app.navigations.length, 0);
    }
});

test('manual cache repair remains available separately from gateway sign-in', () => {
    const app = host({ origin: 'https://private-47654.uks1.devtunnels.ms' });
    assert.equal(app.context.signInToGateway(), true);
    app.context.reloadWebApp();
    assert.equal(app.navigations.length, 2);
    assert.equal(new URL(app.navigations[0]).search, '?lumi-signin=1');
    assert.equal(new URL(app.navigations[1]).search, '?lumi-refresh=1');
});

test('unavailable storage does not prevent explicit sign-in', () => {
    const app = host({
        origin: 'https://private-47654.uks1.devtunnels.ms',
        storageError: new Error('Storage is unavailable')
    });
    assert.equal(app.context.signInToGateway(), true);
    assert.equal(app.navigations.length, 1);
});

test('registration is app-scoped, bypasses HTTP caches for updates and does not block boot on failure', async () => {
    const app = host();
    await app.context.registerAppCache();
    assert.equal(app.registrations.length, 1);
    assert.equal(app.registrations[0].url, 'https://lumi.test/app/service-worker.js');
    assert.equal(app.registrations[0].options.scope, '/app/');
    assert.equal(app.registrations[0].options.updateViaCache, 'none');
    const failed = host({ registrationError: new Error('Sign-in required') });
    await failed.context.registerAppCache();
    assert.equal(failed.warnings.length, 1);
    assert.match(failed.warnings[0][0], /launches will need the network/);
    const insecure = host({ secure: false });
    await insecure.context.registerAppCache();
    assert.equal(insecure.registrations.length, 0);
});

test('a waiting verified update requires an explicit restart and reloads only once', async () => {
    const app = host({ controller: {} });
    const worker = waitingWorker();
    app.registration.waiting = worker;
    await app.context.registerAppCache();
    await settle();
    assert.equal(worker.messages.length, 0, 'WASM safety must be available before activation');
    let safe = false;
    const states = [];
    app.context.configureAppUpdates(() => safe, state => states.push(state));
    await settle();
    assert.deepEqual(states, ['ready']);
    assert.equal(worker.messages.length, 0);
    safe = true;
    app.context.tryApplyAppUpdate();
    await settle();
    assert.deepEqual(worker.messages, []);
    app.context.requestAppUpdate();
    app.context.tryApplyAppUpdate();
    await settle();
    assert.deepEqual(worker.messages, ['lumi-activate-update']);
    assert.equal(app.reloads, 0, 'Do not reload before the fresh controller owns this page');
    app.serviceWorker.controller = {};
    app.serviceWorker.dispatch('controllerchange');
    await settle();
    app.serviceWorker.dispatch('controllerchange');
    app.context.tryApplyAppUpdate();
    await settle();
    assert.equal(app.reloads, 1);
    assert.equal(app.navigations.length, 0, 'Normal updates do not use the sign-in/recovery link');
    assert.equal(app.timers.size, 0);
    assert.deepEqual(states, ['ready', 'applying']);
});

test('a late asynchronous safety reply cannot activate after a draft has changed', async () => {
    const app = host({ controller: {} });
    const update = waitingWorker();
    app.registration.waiting = update;
    await app.context.registerAppCache();
    const checks = [];
    app.context.configureAppUpdates(() => new Promise(resolve => checks.push(resolve)), () => {});
    app.context.requestAppUpdate();

    await settle();
    assert.equal(checks.length, 1);
    assert.deepEqual(update.messages, []);
    app.context.tryApplyAppUpdate(); // A draft change arrived while the check was in flight.
    checks[0](true);
    await settle();
    assert.deepEqual(update.messages, []);
    assert.equal(checks.length, 2);
    checks[1](false);
    await settle();
    assert.deepEqual(update.messages, []);

    app.context.tryApplyAppUpdate();
    await settle();
    checks[2](true);
    await settle();
    assert.deepEqual(update.messages, ['lumi-activate-update']);
    app.serviceWorker.controller = {};
    app.serviceWorker.dispatch('controllerchange');
    await settle();
    assert.equal(checks.length, 4);
    app.document.hidden = true;
    checks[3](true);
    await settle();
    assert.equal(app.reloads, 0, 'Reload needs a fresh result while the page is still visible.');
    app.document.hidden = false;
    app.context.tryApplyAppUpdate();
    await settle();
    checks[4](true);
    await settle();
    assert.equal(app.reloads, 1);
});

test('failed or still pending asynchronous update safety leaves the app alone', async () => {
    const app = host({ controller: {} });
    const update = waitingWorker();
    app.registration.waiting = update;
    await app.context.registerAppCache();
    let reject;
    app.context.configureAppUpdates(() => new Promise((_, fail) => { reject = fail; }), () => {});
    app.context.requestAppUpdate();
    await settle();
    assert.deepEqual(update.messages, []);
    reject(new Error('Managed state unavailable'));
    await settle();
    assert.deepEqual(update.messages, []);
    assert.match(app.warnings.at(-1)[0], /Could not verify that reloading is safe/);
});

test('safe notifications are coalesced past transient draft restoration or send startup', async () => {
    const app = host({ controller: {} });
    const worker = waitingWorker();
    app.registration.waiting = worker;
    await app.context.registerAppCache();
    let safe = true;
    app.context.configureAppUpdates(() => safe, () => {});
    app.context.requestAppUpdate();
    safe = false;
    await settle();
    assert.equal(worker.messages.length, 0);
    assert.equal(app.reloads, 0);
});

test('work started during activation still prevents reload until it is finished', async () => {
    const app = host({ controller: {} });
    const worker = waitingWorker();
    app.registration.waiting = worker;
    await app.context.registerAppCache();
    let safe = true;
    const states = [];
    app.context.configureAppUpdates(() => safe, state => states.push(state));
    app.context.requestAppUpdate();
    await settle();
    safe = false;
    app.serviceWorker.controller = {};
    app.serviceWorker.dispatch('controllerchange');
    await settle();
    assert.equal(app.reloads, 0);
    assert.equal(states.at(-1), 'applying');
    safe = true;
    app.context.tryApplyAppUpdate();
    await settle();
    assert.equal(app.reloads, 1);
    assert.equal(worker.messages.length, 1);
});

test('HTTP starts the copy-free runtime without making the page secure or loading a render worker', async () => {
    const app = startup(undefined, { secure: false });
    await app.ready;
    assert.deepEqual(app.errors, []);
    assert.equal(app.started, true);
    assert.equal(app.window.isSecureContext, false);
    assert.ok(app.modules.indexOf('./httpDigest.js') < app.modules.indexOf('./_framework/dotnet.js'));
    assert.ok(!app.modules.some(name => name.includes('/render-worker/')));
});

test('the HTTP cache digest matches SHA-256 across padding boundaries and does not replace native crypto', async () => {
    const { installHttpDigest } = await import(`data:text/javascript,${encodeURIComponent(source('httpDigest.js'))}`);
    const getRandomValues = () => { throw new Error('Randomness should not be used by a digest'); };
    const native = { getRandomValues, subtle: {} };
    installHttpDigest(native);
    assert.deepEqual(native.subtle, {});
    const http = { getRandomValues };
    installHttpDigest(http);
    assert.equal(http.getRandomValues, getRandomValues);
    assert.deepEqual(Object.keys(http.subtle), ['digest']);
    for (const length of [0, 3, 55, 56, 64, 4097]) {
        const bytes = Uint8Array.from({ length: length + 8 }, (_, i) => i % 251).subarray(3, 3 + length);
        const digest = await http.subtle.digest({ name: 'SHA-256' }, bytes);
        assert.equal(Buffer.from(digest).toString('hex'), createHash('sha256').update(bytes).digest('hex'));
    }
    await assert.rejects(http.subtle.digest('SHA-1', new ArrayBuffer(0)), { name: 'NotSupportedError' });
});

test('another app window can activate an update without navigating this window or losing its draft', async () => {
    const app = host({ controller: {} });
    await app.context.registerAppCache();
    let draft = 'Keep this unsent text';
    const states = [];
    app.context.configureAppUpdates(() => draft.length === 0, state => states.push(state));
    app.serviceWorker.controller = {};
    app.serviceWorker.dispatch('controllerchange');
    await settle();
    assert.equal(draft, 'Keep this unsent text');
    assert.equal(app.reloads, 0);
    assert.equal(states.at(-1), 'ready');
    draft = '';
    app.context.tryApplyAppUpdate();
    await settle();
    assert.equal(app.reloads, 0);
    app.context.requestAppUpdate();
    await settle();
    assert.equal(app.reloads, 1);
});

test('first-time cache installation claims the app without an unnecessary reload', async () => {
    const app = host();
    await app.context.registerAppCache();
    app.context.configureAppUpdates(() => true, () => {});
    app.serviceWorker.controller = {};
    app.serviceWorker.dispatch('controllerchange');
    await settle();
    assert.equal(app.reloads, 0);
    const worker = waitingWorker();
    app.registration.waiting = worker;
    await app.context.checkAppUpdate();
    await settle();
    assert.deepEqual(worker.messages, []);
    app.context.requestAppUpdate();
    await settle();
    assert.deepEqual(worker.messages, ['lumi-activate-update']);
    app.serviceWorker.controller = {};
    app.serviceWorker.dispatch('controllerchange');
    await settle();
    assert.equal(app.reloads, 1);
});

test('a late controller automatically fills the app cache and retries an interrupted fill on reconnect', async () => {
    const app = host();
    await app.context.registerAppCache();
    app.context.prepareAppCache(true);
    const messages = [];
    app.serviceWorker.controller = {
        postMessage(message, [port]) {
            messages.push({ message, port });
        }
    };
    app.serviceWorker.dispatch('controllerchange');
    await app.context.checkAppUpdate();
    assert.equal(messages.length, 1, 'The first check and controller claim share one fill');
    assert.equal(messages[0].message.type, 'lumi-cache-app');
    assert.equal(messages[0].message.renderer, 'worker');
    messages[0].port.postMessage(false);
    await settle();
    assert.equal(app.warnings.length, 1);
    app.window.dispatch('online');
    assert.equal(messages.length, 2);
    messages[1].port.postMessage(true);
    await settle();
    await app.context.checkAppUpdate();
    assert.equal(messages.length, 2);
    assert.equal(app.reloads, 0);
});

test('opening a saved app offline does not announce a failed update and checks again when online', async () => {
    const app = host({ controller: {} });
    const states = [];
    app.context.configureAppUpdates(() => true, state => states.push(state));
    app.context.navigator.onLine = false;
    await app.context.checkAppUpdate();
    assert.equal(app.registrations.length, 0);
    app.context.navigator.onLine = true;
    app.window.dispatch('online');
    await settle();
    assert.equal(app.updates, 1);
    assert.deepEqual(states, ['current']);
});

test('unchanged assets only get checked on launch, resume, network recovery and desktop reconnect', async () => {
    const app = host({ controller: {} });
    const states = [];
    app.context.configureAppUpdates(() => true, state => states.push(state));
    app.context.configureAppLifecycle(() => {});
    await app.context.checkAppUpdate();
    assert.equal(app.updates, 1);
    assert.equal(app.registrations.length, 1);
    app.document.hidden = true;
    app.document.dispatch('visibilitychange');
    app.document.hidden = false;
    app.document.dispatch('visibilitychange');
    await app.context.checkAppUpdate();
    assert.equal(app.updates, 2);
    app.window.dispatch('online');
    await app.context.checkAppUpdate();
    assert.equal(app.updates, 3);
    await app.context.checkAppUpdate();
    assert.equal(app.updates, 4, 'A real desktop reconnect checks even just after an earlier launch');
    assert.equal(app.reloads, 0);
    assert.equal(app.navigations.length, 0);
    assert.deepEqual(states, ['current']);
});

test('concurrent launch, resume and reconnect checks share one in-flight update', async () => {
    let complete;
    const pending = new Promise(resolve => { complete = resolve; });
    const app = host({ controller: {}, updateTask: () => pending });
    const checks = [
        app.context.checkAppUpdate(),
        app.context.checkAppUpdate(),
        app.context.checkAppUpdate()
    ];
    await settle();
    assert.equal(app.updates, 1);
    complete();
    await Promise.all(checks);
    assert.equal(app.registrations.length, 1);
    assert.equal(app.updates, 1);
});

test('resume does not restart for a ready update unless the user requested it', async () => {
    const app = host({ controller: {}, hidden: true });
    const worker = waitingWorker();
    app.registration.waiting = worker;
    await app.context.registerAppCache();
    app.context.configureAppLifecycle(() => {});
    app.context.configureAppUpdates(() => true, () => {});
    await settle();
    assert.equal(worker.messages.length, 0);
    app.document.hidden = false;
    app.window.dispatch('pageshow');
    await settle();
    assert.equal(worker.messages.length, 0);
    app.context.requestAppUpdate();
    await settle();
    assert.equal(worker.messages.length, 1);
});

test('failed downloads and update checks keep the running app and expose a retryable state', async () => {
    const app = host({ controller: {} });
    const states = [];
    app.context.configureAppUpdates(() => true, state => states.push(state));
    app.context.requestAppUpdate();
    await app.context.registerAppCache();
    const worker = waitingWorker();
    worker.state = 'installing';
    app.registration.installing = worker;
    app.registration.dispatch('updatefound');
    assert.equal(states.at(-1), 'downloading');
    worker.state = 'redundant';
    app.registration.installing = null;
    worker.dispatch('statechange');
    assert.equal(states.at(-1), 'failed');
    assert.equal(app.reloads, 0);
    await app.context.checkAppUpdate();
    assert.equal(states.at(-1), 'current');

    const offline = host({ controller: {}, updateError: new Error('Offline') });
    const offlineStates = [];
    offline.context.configureAppUpdates(() => true, state => offlineStates.push(state));
    await offline.context.checkAppUpdate();
    assert.equal(offlineStates.at(-1), 'failed');
    assert.equal(offline.reloads, 0);
    assert.equal(offline.warnings.length, 1);
});

test('a failed initial registration can be retried without clearing pairing or other storage', async () => {
    const storage = new Map([['pairing-test', 'kept']]);
    const app = host({ storage, registrationError: new Error('Offline') });
    await app.context.checkAppUpdate();
    app.serviceWorker.register = async () => app.registration;
    await app.context.checkAppUpdate();
    assert.equal(app.updates, 1);
    assert.equal(storage.get('pairing-test'), 'kept');
    assert.equal(app.reloads, 0);
});

test('retry replaces a workerless registration instead of updating it forever', async () => {
    const app = host({ storage: new Map([['pairing-test', 'kept']]) });
    const states = [];
    app.context.configureAppUpdates(() => false, state => states.push(state));
    await app.context.registerAppCache();
    const failed = app.registration;
    failed.active = null;
    failed.update = async () => { throw new Error('The abandoned registration must not be updated'); };
    const worker = eventTarget({ state: 'installing' });
    const replacement = eventTarget({
        active: null, waiting: null, installing: worker, async update() {}
    });
    let registrations = 0;
    app.serviceWorker.register = async () => { registrations++; return replacement; };
    const checks = [app.context.checkAppUpdate(), app.context.checkAppUpdate()];
    await Promise.all(checks);
    assert.equal(registrations, 1);
    worker.state = 'redundant';
    replacement.installing = null;
    worker.dispatch('statechange');
    assert.equal(states.at(-1), 'failed');
    replacement.active = {};
    app.serviceWorker.controller = replacement.active;
    app.serviceWorker.dispatch('controllerchange');
    assert.equal(states.at(-1), 'current', 'A successful first controller clears the prior failure');
    assert.equal(app.storage.get('pairing-test'), 'kept');
    assert.equal(app.reloads, 0);
});

test('an update without an active or installing worker does not report a failed cache as current', async () => {
    const app = host();
    const states = [];
    app.context.configureAppUpdates(() => true, state => states.push(state));
    await app.context.registerAppCache();
    const worker = eventTarget({ state: 'installing' });
    app.registration.installing = worker;
    app.registration.dispatch('updatefound');
    app.registration.active = null;
    app.registration.installing = null;
    worker.state = 'redundant';
    worker.dispatch('statechange');
    await app.context.checkAppUpdate();
    assert.equal(states.at(-1), 'failed');
    assert.equal(app.reloads, 0);
});

test('activation timeout or post failure is visible and does not reload an unactivated worker', async () => {
    for (const throwOnPost of [false, true]) {
        const app = host({ controller: {} });
        const worker = waitingWorker();
        if (throwOnPost)
            worker.postMessage = () => { throw new Error('Worker stopped'); };
        app.registration.waiting = worker;
        await app.context.registerAppCache();
        const states = [];
        app.context.configureAppUpdates(() => true, state => states.push(state));
        app.context.requestAppUpdate();
        await settle();
        if (!throwOnPost) {
            const timer = [...app.timers.values()][0];
            assert.equal(timer.ms, 60000);
            timer.callback();
        }
        assert.equal(states.at(-1), 'failed');
        assert.equal(app.reloads, 0);
        assert.equal(app.warnings.length, 1);
    }
});

test('a deferred restart keeps the update ready without retrying when another window is open', async () => {
    const app = host({ controller: {} });
    const worker = waitingWorker();
    app.registration.waiting = worker;
    await app.context.registerAppCache();
    const states = [];
    app.context.configureAppUpdates(() => true, state => states.push(state));
    app.context.requestAppUpdate();
    await settle();
    app.serviceWorker.dispatch('message', { source: worker, data: { type: 'lumi-update-deferred' } });
    app.context.tryApplyAppUpdate();
    await settle();
    assert.deepEqual(worker.messages, ['lumi-activate-update']);
    assert.deepEqual(states, ['ready', 'applying', 'ready']);
    assert.equal(app.reloads, 0);
    assert.equal(app.timers.size, 0);
});

test('resume drafts stay local to the current pairing and stale windows cannot rewrite them', () => {
    const app = viewportHost();
    const storage = new Map();
    app.context.localStorage = {
        getItem: key => storage.get(key) ?? null,
        setItem: (key, value) => storage.set(key, value),
        removeItem: key => storage.delete(key)
    };
    const { saveMobileConnection, saveMobileResume, loadMobileResume } = app.context;
    saveMobileConnection(JSON.stringify({ token: 'paired-a', theme: 'Dark' }));
    assert.equal(saveMobileResume('paired-a', 'fp-a', '{"draft":"Never sent"}'), true);
    const earlierWrite = storage.get('lumi.mobile.resume.v1');
    saveMobileConnection(JSON.stringify({ token: 'paired-a', theme: 'Light' }));
    assert.equal(loadMobileResume('paired-a', 'fp-a'), '{"draft":"Never sent"}');
    assert.equal(loadMobileResume('paired-b', 'fp-b'), null);
    saveMobileConnection(JSON.stringify({ token: 'paired-b' }));
    assert.equal(loadMobileResume('paired-b', 'fp-b'), null);
    assert.equal(saveMobileResume('paired-a', 'fp-a', '{"draft":"Wrong PC"}'), false);
    // Simulate an already-started write by a tab with the old pairing.
    storage.set('lumi.mobile.resume.v1', earlierWrite);
    assert.equal(loadMobileResume('paired-b', 'fp-b'), null);
    assert.equal(saveMobileResume('paired-b', 'fp-b', '{"draft":"New PC"}'), true);
    saveMobileConnection(JSON.stringify({ token: '' }));
    assert.equal(loadMobileResume('paired-b', 'fp-b'), null);
    assert.equal(storage.size, 1, 'Unpair also deletes the local checkpoint.');
});

test('a tab that has not heard does not undo what another chose about keeping chats', () => {
    const key = 'lumi.mobile.connection.v1';
    const storage = new Map([[key, JSON.stringify({ token: 'paired', keepsChats: true })]]);
    const localStorage = { getItem: k => storage.get(k) ?? null, setItem: (k, v) => storage.set(k, v), removeItem: k => storage.delete(k) };
    const [app, stale] = [viewportHost({ localStorage }).context, viewportHost({ localStorage }).context];
    app.getStorageItem(key);
    stale.getStorageItem(key);
    const save = (tab, settings) => {
        tab.saveMobileConnection(JSON.stringify({ token: 'paired', ...settings }));
        return JSON.parse(storage.get(key));
    };

    save(app, { keepsChats: false });
    // Each time it saves, it saves everything it knows.
    save(stale, { keepsChats: true, theme: 'Dark' });
    assert.deepEqual(save(stale, { keepsChats: true, theme: 'Light' }), { token: 'paired', keepsChats: false, theme: 'Light' });

    // A choice made in it counts all the same.
    save(stale, { keepsChats: false });
    assert.equal(save(stale, { keepsChats: true }).keepsChats, true);
    assert.equal(save(app, { keepsChats: false, theme: 'Dark' }).keepsChats, true);

    // Even when the choice it changes was made while its page was loading.
    save(app, { keepsChats: true });
    save(app, { keepsChats: false });
    const loading = viewportHost({ localStorage }).context;
    save(app, { keepsChats: true });
    loading.getStorageItem(key);
    assert.equal(save(loading, { keepsChats: false }).keepsChats, false);
});

async function recovery({
    scope = 'https://lumi.test/app/', failure, registrationFailure, updateFailure,
    serviceWorker = true, query = '?lumi-refresh=1'
} = {}) {
    const status = { textContent: '' };
    const retry = eventTarget({ hidden: true });
    const navigations = [];
    const errors = [];
    const messages = [];
    let unregisters = 0;
    let updates = 0;
    const worker = eventTarget({
        state: 'installed',
        postMessage(value) {
            messages.push(value.type);
            this.state = 'activated';
            this.dispatch('statechange');
        }
    });
    const context = {
        document: { getElementById: id => id === 'cache-recovery-status' ? status : retry },
        window: {
            location: {
                origin: 'https://lumi.test', href: `https://lumi.test/app/${query}`,
                replace: url => navigations.push(url)
            },
            get localStorage() { throw new Error('Pairing storage must not be touched'); },
            get sessionStorage() { throw new Error('App session state must not be touched'); }
        },
        navigator: serviceWorker ? { serviceWorker: {
            async getRegistration(url) {
                assert.equal(url, 'https://lumi.test/app/');
                return { scope, async unregister() {
                    unregisters++;
                    if (failure)
                        throw failure;
                    return true;
                } };
            },
            async register(url, options) {
                assert.equal(url, 'https://lumi.test/app/service-worker.js');
                assert.equal(options.scope, 'https://lumi.test/app/');
                assert.equal(options.updateViaCache, 'none');
                if (registrationFailure)
                    throw registrationFailure;
                return { waiting: worker, async update() {
                    updates++;
                    if (updateFailure)
                        throw updateFailure;
                } };
            }
        } } : {},
        URL, setTimeout, clearTimeout,
        console: { error: (...args) => errors.push(args) }
    };
    await vm.runInNewContext(source('cache-recovery.js')
        .replace('void recoverCachedApp();', 'recoverCachedApp();'), context);
    return { unregisters, navigations, errors, retry, status, messages, updates };
}

test('fresh recovery leaves pairing and browser state alone while replacing only the app registration', async () => {
    const app = await recovery();
    assert.equal(app.unregisters, 1);
    assert.deepEqual(app.navigations, ['https://lumi.test/app/']);
    assert.deepEqual(app.messages, ['lumi-activate-recovery']);
    assert.equal(app.updates, 1);
    assert.equal(app.errors.length, 0);
    assert.equal(app.retry.hidden, true);
    const unrelated = await recovery({ scope: 'https://lumi.test/other/' });
    assert.equal(unrelated.unregisters, 0);
    assert.deepEqual(unrelated.navigations, ['https://lumi.test/app/']);
    const unsupported = await recovery({ serviceWorker: false });
    assert.deepEqual(unsupported.navigations, ['https://lumi.test/app/']);
});

test('fresh recovery exposes an unregister failure instead of looping or silently clearing state', async () => {
    const app = await recovery({ failure: new Error('Controller could not be removed') });
    assert.equal(app.unregisters, 1);
    assert.equal(app.navigations.length, 0);
    assert.equal(app.errors.length, 1);
    assert.equal(app.retry.hidden, false);
    assert.match(app.status.textContent, /pairing is kept/);
    assert.match(app.status.textContent, /Replacing the app registration/);
    assert.match(app.status.textContent, /Controller could not be removed/);
});

test('recovery reports the failing browser step instead of only a generic refresh error', async () => {
    for (const [options, stage, reason] of [
        [{ registrationFailure: new Error('Script fetch was redirected') },
            'Registering the current app', 'Script fetch was redirected'],
        [{ updateFailure: new Error('Storage is unavailable') },
            'Checking for the current build', 'Storage is unavailable']
    ]) {
        const app = await recovery(options);
        assert.equal(app.retry.hidden, false);
        assert.equal(app.navigations.length, 0);
        assert.equal(app.errors.length, 1);
        assert.ok(app.status.textContent.includes(stage));
        assert.ok(app.status.textContent.includes(reason));
        assert.match(app.status.textContent, /pairing is kept/);
    }
});

test('fresh recovery drops profiling and unrelated query values without touching pairing', async () => {
    const app = await recovery({ query: '?lumi-refresh=1&profile=1&token=private&returnTo=https://other.test/' });
    assert.deepEqual(app.navigations, ['https://lumi.test/app/']);
    const refresh = await recovery({ query: '?lumi-refresh=1&profile=refresh&token=SECRET' });
    assert.deepEqual(refresh.navigations, ['https://lumi.test/app/']);
    const normal = await recovery({ query: '?lumi-refresh=1&profile=0' });
    assert.deepEqual(normal.navigations, ['https://lumi.test/app/']);
});

test('exact worker-renderer overrides survive cache recovery and app reload without retaining other queries', async () => {
    const recovered = await recovery({
        query: '?lumi-refresh=1&workerframes=1&token=SECRET&returnTo=https://other.test/'
    });
    assert.deepEqual(recovered.navigations, ['https://lumi.test/app/?workerframes=1']);
    const combined = await recovery({ query: '?workerframes=1&profile=refresh' });
    assert.deepEqual(combined.navigations, ['https://lumi.test/app/?workerframes=1']);
    const disabled = await recovery({ query: '?workerframes=0' });
    assert.deepEqual(disabled.navigations, ['https://lumi.test/app/?workerframes=0']);
    const clockOnly = await recovery({ query: '?workerframes=clock&token=SECRET' });
    assert.deepEqual(clockOnly.navigations, ['https://lumi.test/app/?workerframes=clock']);
    const invalid = await recovery({ query: '?workerframes=true' });
    assert.deepEqual(invalid.navigations, ['https://lumi.test/app/']);
    const safeHome = await recovery({ query: `?lumi-refresh=1&lumi-home=1&renderer=copy-free&lumi-chat=${notifiedChat}&lumi-pick=${notificationPick()}` });
    assert.deepEqual(safeHome.navigations, ['https://lumi.test/app/?lumi-home=1&renderer=copy-free']);
    const app = host();
    app.window.location.href = 'https://lumi.test/app/?workerframes=1&secret=private';
    app.context.reloadWebApp();
    assert.deepEqual(app.navigations, ['https://lumi.test/app/?lumi-refresh=1&workerframes=1']);
    app.window.location.href = 'https://lumi.test/app/?workerframes=0';
    app.context.reloadWebApp();
    assert.equal(app.navigations.at(-1), 'https://lumi.test/app/?lumi-refresh=1&workerframes=0');
    app.window.location.href = 'https://lumi.test/app/?workerframes=clock&secret=private';
    app.context.reloadWebApp();
    assert.equal(app.navigations.at(-1), 'https://lumi.test/app/?lumi-refresh=1&workerframes=clock');
});

function worker({
    installError, missingCache = false,
    scope = 'https://lumi.test/app/', networkError, networkStatus = 200, networkType = 'basic',
    networkHeaders, fetchNetwork,
    appClients = [], legacyFramework, assets, cacheAsset, notificationText, maxActions,
    userAgent, userAgentData, updating = false, atomics = Atomics
} = {}) {
    const handlers = new Map();
    const requests = [];
    const network = [];
    const deleted = [];
    const networkOptions = [];
    const warnings = [];
    const notifications = [];
    const updateReplies = [];
    const pendingSends = [];
    const displayed = new Map();
    const openedWindows = [];
    const stored = new Map();
    const timers = new Map();
    let timerId = 0;
    let claims = 0;
    let skips = 0;
    const cache = {
        async keys() { return [...stored.keys()].map(url => ({ url })); },
        async add(request) {
            requests.push(request);
            if (installError)
                throw installError;
            await cacheAsset?.(request);
            stored.set(request.url, { cached: request.url });
        },
        async match(url) {
            // Chromium can abort what this hands to a runtime worker.
            assert.ok(!url.includes('/render-worker/'), url);
            return stored.get(url) ?? (missingCache ? undefined : { cached: url });
        },
        async matchAll(url) {
            return stored.has(url) ? [stored.get(url)] : missingCache ? [] : [{ cached: url }];
        },
        async put(url, response) {
            stored.set(url, response);
        }
    };
    const notificationCache = {
        async keys() {
            return pendingSends.map(({ pick }) => new Request(new URL(`pending-send.json?pick=${pick}`, scope)));
        },
        async delete(request) {
            const index = pendingSends.findIndex(({ pick }) => pick === new URL(request.url).searchParams.get('pick'));
            if (index < 0) return false;
            pendingSends.splice(index, 1);
            return true;
        },
        async match(url) {
            return notificationText && url === new URL('notification-text.json', scope).href
                ? { async json() { return notificationText; } }
                : undefined;
        },
        async put(url, response) {
            const key = new URL(url);
            const pick = key.searchParams.get('pick');
            key.search = '';
            assert.equal(key.href, new URL('pending-send.json', scope).href);
            pendingSends.push({ ...JSON.parse(await response.text()), pick });
        }
    };
    const self = {
        crypto: { randomUUID },
        navigator: { userAgent, ...(userAgentData ? { userAgentData } : {}) },
        // Browsers that show no buttons on notifications (Safari) have no maxActions.
        ...(maxActions === undefined ? {} : { Notification: { maxActions } }),
        registration: {
            scope,
            active: updating ? {} : null,
            async showNotification(title, options) {
                notifications.push({ title, options });
                // As browsers do, a notification with the same tag replaces the one showing.
                displayed.set(options.tag, { title, ...options });
            },
            async getNotifications({ tag } = {}) {
                return [...displayed.values()].filter(shown => tag === undefined || shown.tag === tag);
            }
        },
        lumiAssetVersion: 'build2',
        lumiAssets: assets ?? [
            { url: 'index.html', hash: 'sha256-shell' },
            { url: 'main.js', hash: 'sha256-main' },
            { url: '_framework/runtime.wasm', hash: 'sha256-wasm' }
        ],
        addEventListener: (name, callback) => handlers.set(name, callback),
        clients: {
            async claim() { claims++; },
            async matchAll() { return appClients; },
            async openWindow(url) { openedWindows.push(url); }
        },
        skipWaiting() { skips++; }
    };
    vm.runInNewContext(source('service-worker.js'), {
        self, URL, Request, Response, Set, AbortController, Atomics: atomics,
        setTimeout(callback, ms) {
            timers.set(++timerId, { callback, ms });
            return timerId;
        },
        clearTimeout: id => timers.delete(id),
        importScripts: url => assert.equal(url, './service-worker-assets.js'),
        caches: {
            async open(name) {
                if (name === 'lumi-notifications')
                    return notificationCache;
                if (name === 'lumi-pwa-build1')
                    return {
                        async match(url) { return url === legacyFramework ? { legacy: url } : undefined; },
                        async matchAll() { return []; }
                    };
                assert.equal(name, 'lumi-pwa-build2');
                return cache;
            },
            async keys() { return ['lumi-pwa-build1', 'lumi-pwa-build2', 'lumi-notifications', 'unrelated-cache']; },
            async delete(name) { deleted.push(name); }
        },
        async fetch(request, options) {
            network.push(request);
            networkOptions.push(options);
            if (fetchNetwork)
                return fetchNetwork(request, options);
            if (networkError)
                throw networkError;
            if (request.integrity)
                return new Response('asset', { status: networkStatus, headers: {
                    'Cross-Origin-Embedder-Policy': 'require-corp'
                } });
            const response = { network: request.url, status: networkStatus, type: networkType };
            return networkHeaders ? { ...response, headers: new Headers(networkHeaders) } : response;
        },
        console: { warn: (...args) => warnings.push(args) }
    });
    return {
        requests, network, deleted, networkOptions, warnings, notifications, openedWindows, pendingSends, updateReplies, timers,
        get claims() { return claims; },
        get skips() { return skips; },
        async lifecycle(name) {
            let pending;
            handlers.get(name)({ waitUntil(value) { pending = value; } });
            await pending;
        },
        async message(type, url, renderer, language) {
            let pending;
            const replies = [];
            handlers.get('message')({
                data: { type, renderer, language },
                ports: [{ postMessage: value => replies.push(value) }],
                source: { id: 'requester', url, postMessage: message => updateReplies.push(message.type) },
                waitUntil(value) { pending = value; }
            });
            await pending;
            return replies[0];
        },
        async push(message) {
            let pending;
            handlers.get('push')({
                data: message === undefined ? null : {
                    json() {
                        if (message instanceof Error)
                            throw message;
                        return message;
                    }
                },
                waitUntil(value) { pending = value; }
            });
            await pending;
        },
        async click(data, action = '') {
            let pending;
            let closed = 0;
            handlers.get('notificationclick')({
                action,
                notification: { data, close() { closed++; } },
                waitUntil(value) { pending = value; }
            });
            await pending;
            return closed;
        },
        async fetch(url, { method = 'GET', mode = 'cors' } = {}) {
            let pending;
            const writes = [];
            handlers.get('fetch')({
                request: { url, method, mode },
                waitUntil(value) { writes.push(value); },
                respondWith(value) { pending = value; }
            });
            const response = await pending;
            await Promise.all(writes);
            return response;
        }
    };
}

test('install integrity-checks credentialed static assets and never forcibly activates an update', async () => {
    const app = worker();
    await app.lifecycle('install');
    assert.equal(app.requests.length, 3);
    for (const request of app.requests) {
        assert.equal(request.credentials, 'same-origin');
        assert.equal(request.mode, 'same-origin');
        assert.equal(request.redirect, 'error');
        assert.equal(request.cache, 'reload');
        assert.match(request.integrity, /^sha256-/);
        assert.ok(request.url.startsWith('https://lumi.test/app/'));
    }
    assert.equal(app.skips, 0);
    assert.equal(app.claims, 0);
});

test('document modules cost nothing at install or repair and the chosen parser is verified on first use', async () => {
    const assets = ['index.html', 'documents/office/docx_parser_bg.wasm', 'documents/pdf/pdf.worker.min.mjs']
        .map(url => ({ url, hash: `sha256-${url}` }));
    const app = worker({ assets, missingCache: true });
    await app.lifecycle('install');
    const origin = 'https://lumi.test/app/';
    assert.equal(await app.message('lumi-cache-app', origin, 'ordinary'), true);
    assert.deepEqual(app.requests.map(r => r.url), [origin + 'index.html']);
    await app.fetch(origin + assets[1].url);
    await app.fetch(origin + assets[1].url);
    assert.deepEqual(app.network.map(r => r.integrity), [assets[1].hash]);
});

test('Android Chromium precaches the shell but downloads only the renderer actually opened', async () => {
    const runtime = workerEntry.replace('index.html', '_framework/runtime.wasm');
    const bootstrap = workerEntry.replace('index.html', 'renderWorkerRuntime.js');
    const assets = ['index.html', 'render-worker-entry.json', '_framework/runtime.wasm', workerEntry, runtime, bootstrap]
        .map(url => ({ url, hash: `sha256-${url}` }));
    const app = worker({ missingCache: true, userAgent: 'Android Chrome/145', assets });
    await app.lifecycle('install');
    assert.deepEqual(app.requests.map(request => request.url), [
        'https://lumi.test/app/index.html', 'https://lumi.test/app/render-worker-entry.json', 'https://lumi.test/app/' + bootstrap
    ]);
    const entryUrl = 'https://lumi.test/app/' + workerEntry;
    await app.fetch(`${entryUrl}?lumi-chat=one`, { mode: 'navigate' });
    await app.fetch('https://lumi.test/app/' + runtime);
    const cached = await app.fetch(entryUrl, { mode: 'navigate' });
    assert.equal(cached.headers.get('Cross-Origin-Embedder-Policy'), 'require-corp');
    assert.equal(app.network.length, 2);
    assert.equal(app.network[0].integrity, `sha256-${workerEntry}`);
    assert.equal(app.network[0].credentials, 'same-origin');
    const fallback = worker({ missingCache: true, networkError: new Error('Offline'), assets });
    const redirect = await fallback.fetch(`${entryUrl}?lumi-chat=one`, { mode: 'navigate' });
    assert.equal(redirect.headers.get('Location'), 'https://lumi.test/app/?lumi-chat=one&renderer=copy-free');
});

test('the first install can reuse fingerprinted framework bytes; a bad copy gets one verified fresh read', async () => {
    const assets = ['index.html', '_framework/dotnet.js', '_framework/dotnet.native.6ql8256cdf.wasm']
        .map(url => ({ url, hash: `sha256-${url}` }));
    const app = worker({ assets, cacheAsset(request) {
        if (request.cache === 'force-cache') throw new TypeError('Integrity failed');
    } });
    await app.lifecycle('install');
    assert.deepEqual(app.requests.map(r => r.cache), ['reload', 'reload', 'force-cache', 'reload']);
    const [first, retry] = app.requests.slice(-2);
    assert.equal(retry.integrity, first.integrity);
    assert.equal(retry.redirect, 'error');
    assert.equal(retry.url, first.url);
});

test('a late first install repairs the active renderer first and automatically saves every remaining asset once', async () => {
    const runtime = workerEntry.replace('index.html', '_framework/worker.wasm');
    const fallback = '_framework/fallback.wasm';
    const font = 'fonts/scripts/NotoSansJP-Regular.otf';
    const assets = ['index.html', 'render-worker-entry.json', runtime, fallback, font]
        .map(url => ({ url, hash: `sha256-${url}` }));
    const app = worker({ assets, userAgent: 'Android Chrome/145', missingCache: true });
    await app.lifecycle('install');
    const save = mode => app.message('lumi-cache-app', 'https://lumi.test/app/', mode);
    await app.message('lumi-cache-app', 'https://other.test/app/', 'worker');
    await save('/lumi/hello');
    assert.equal(app.requests.length, 2);
    assert.equal(await save('worker'), true);
    assert.deepEqual(app.requests.map(r => r.integrity), assets.map(a => a.hash));
    await save('worker');
    await app.fetch('https://lumi.test/app/' + fallback);
    await app.fetch('https://lumi.test/app/' + font);
    assert.equal(app.requests.length, assets.length);
    assert.equal(app.network.length, 0);
});

test('qualified desktop browsers cache the worker first without a touch hint and also retain the fallback', async () => {
    const workerFile = workerEntry.replace('index.html', '_framework/runtime.wasm');
    const fallback = '_framework/runtime.wasm';
    const assets = ['index.html', 'render-worker-entry.json', workerFile, fallback].map(url => ({ url, hash: `sha256-${url}` }));
    const origin = 'https://lumi.test/app/';
    for (const userAgent of ['Mozilla/5.0 (X11; Linux x86_64) Chrome/158.0.0.0', 'Windows NT 10.0 Chrome/158 Edg/158',
        'Windows NT 10.0 Firefox/162.0']) {
        const app = worker({ assets, userAgent });
        await app.lifecycle('install');
        assert.equal(await app.message('lumi-cache-app', origin, 'worker'), true);
        const installed = await app.message('lumi-installed', origin, undefined, 'en');
        assert.equal(installed.renderer, 'worker');
        assert.equal(installed.ready, true);
        assert.deepEqual(app.requests.filter(r => r.url.endsWith('.wasm')).map(r => r.url),
            [origin + workerFile, origin + fallback]);
    }
    const older = worker({ assets, userAgent: 'Windows NT 10.0 Firefox/143.0', atomics: {}, updating: true });
    await older.lifecycle('install');
    assert.deepEqual(older.requests.filter(r => r.url.endsWith('.wasm')).map(r => r.url), [origin + fallback]);
    assert.equal((await older.message('lumi-installed', origin, undefined, 'en')).renderer, 'ordinary');
});

test('a desktop update can open either renderer offline before the first background repair', async () => {
    const origin = 'https://lumi.test/app/';
    const fallback = '_framework/runtime.wasm';
    const workerFile = workerEntry.replace('index.html', fallback);
    const assets = ['index.html', 'render-worker-entry.json', workerFile, fallback]
        .map(url => ({ url, hash: `sha256-${url}` }));
    for (const userAgent of ['Windows Chrome/158', 'X11; Linux Chrome/158', 'Firefox/162']) {
        const app = worker({ userAgent, assets, updating: true, missingCache: true, networkError: new Error('Offline') });
        await app.lifecycle('install');
        await app.lifecycle('activate');
        assert.equal((await app.fetch(origin + '?renderer=copy-free', { mode: 'navigate' })).cached, origin + 'index.html');
        for (const file of [fallback, workerFile])
            assert.equal((await app.fetch(origin + file)).cached, origin + file);
        assert.equal(app.network.length, 0);
    }
});

test('an interrupted background fill keeps the active language ready and retries just the missing font', async () => {
    const assets = ['index.html', 'fonts/scripts/NotoSansArabic.ttf', 'fonts/scripts/NotoSansJP-Regular.otf']
        .map(url => ({ url, hash: `sha256-${url}` }));
    const origin = 'https://lumi.test/app/';
    let interrupted = true;
    const app = worker({ assets, cacheAsset(request) {
        if (interrupted && request.url.endsWith('Arabic.ttf'))
            throw new Error('Quota');
    } });
    await app.lifecycle('install');
    const ready = async language => (await app.message('lumi-installed', origin, undefined, language)).ready;
    assert.equal(await ready('en'), true);
    assert.equal(await ready('ja'), false);
    assert.equal(await app.message('lumi-cache-app', origin, 'ordinary', 'ja'), false);
    assert.equal(await ready('ja'), true);
    assert.equal(await ready('ar'), false);
    interrupted = false;
    assert.equal(await app.message('lumi-cache-app', origin, 'ordinary', 'ja'), true);
    assert.equal(await ready('ar'), true);
    assert.deepEqual(app.requests.map(r => r.url), [0, 2, 1, 1].map(i => origin + assets[i].url));
});

test('an Android update precaches and verifies the render worker instead of the unused fallback runtime', async () => {
    const fallback = '_framework/runtime.wasm';
    const workerRuntime = workerEntry.replace('index.html', '_framework/runtime.wasm');
    const assets = ['index.html', 'render-worker-entry.json', fallback, workerEntry, workerRuntime]
        .map(url => ({ url, hash: `sha256-${url}` }));
    const ok = worker({ updating: true, userAgent: 'Android Chrome/145', assets });
    await ok.lifecycle('install');
    assert.deepEqual(ok.requests.map(request => request.url), [
        'https://lumi.test/app/index.html',
        'https://lumi.test/app/render-worker-entry.json',
        'https://lumi.test/app/' + workerEntry,
        'https://lumi.test/app/' + workerRuntime
    ]);
    const failing = worker({ updating: true, userAgent: 'Android Chrome/145', assets,
        cacheAsset(request) {
            if (request.url.endsWith(workerRuntime))
                throw new Error('Incomplete render worker');
        } });
    await assert.rejects(failing.lifecycle('install'), /Incomplete render worker/);
    assert.ok(failing.requests.some(request => request.url.endsWith(workerRuntime)));
    assert.equal(failing.skips, 0);
    assert.deepEqual(failing.deleted, []);

    // Unfolded Android foldables in Desktop site mode send Linux UA + Android userAgentData.platform.
    const unfolded = worker({
        updating: true,
        userAgent: 'Mozilla/5.0 (X11; Linux x86_64) Chrome/158.0.0.0 Edg/158.0.0.0',
        userAgentData: { platform: 'Android' },
        assets
    });
    await unfolded.lifecycle('install');
    assert.ok(unfolded.requests.some(request => request.url.endsWith(workerRuntime)));
    assert.ok(!unfolded.requests.some(request => request.url.endsWith('/app/' + fallback)));
});

test('large CJK and Arabic script fonts stay out of install and update precaching and cache on first fetch', async () => {
    const font = 'fonts/scripts/NotoSansSC-Regular.otf';
    const assets = ['index.html', font].map(url => ({ url, hash: `sha256-${url}` }));
    for (const updating of [false, true]) {
        const app = worker({ missingCache: true, updating, assets });
        await app.lifecycle('install');
        assert.deepEqual(app.requests.map(r => r.url), ['https://lumi.test/app/index.html']);
    }
    const app = worker({ missingCache: true, assets });
    await app.fetch('https://lumi.test/app/' + font);
    await app.fetch('https://lumi.test/app/' + font);
    assert.equal(app.network.length, 1);
    assert.equal(app.network[0].integrity, `sha256-${font}`);
});

test('a rejected asset prevents installation instead of accepting a partial app cache', async () => {
    const app = worker({ installError: new Error('Integrity mismatch') });
    await assert.rejects(app.lifecycle('install'), /Integrity mismatch/);
    assert.equal(app.claims, 0);
    assert.equal(app.skips, 0);
    assert.equal(app.warnings.length, 3);
    assert.equal(app.deleted.length, 0, 'A failed update must not clear an existing cache');
});

test('Safari cache installation uses single-asset adds with at most four in flight', async () => {
    const assets = Array.from({ length: 9 }, (_, i) => ({
        url: `asset-${i}.js`, hash: `sha256-test${i}`
    }));
    const pending = [];
    let inFlight = 0;
    let peak = 0;
    const app = worker({
        assets,
        cacheAsset: () => new Promise(resolve => {
            inFlight++;
            peak = Math.max(peak, inFlight);
            pending.push(() => { inFlight--; resolve(); });
        })
    });
    const install = app.lifecycle('install');
    await settle();
    assert.equal(app.requests.length, 4);
    pending.shift()();
    await settle();
    assert.equal(app.requests.length, 4, 'Finish the current batch before starting the next');
    pending.splice(0).forEach(resolve => resolve());
    await settle();
    assert.equal(app.requests.length, 8);
    pending.splice(0).forEach(resolve => resolve());
    await settle();
    assert.equal(app.requests.length, 9);
    pending.splice(0).forEach(resolve => resolve());
    await install;
    assert.equal(peak, 4);
    assert.equal(inFlight, 0);
    assert.equal(app.claims, 0);
    assert.equal(app.skips, 0);
});

test('a later asset failure stops installation before any further batch or activation', async () => {
    const assets = Array.from({ length: 9 }, (_, i) => ({
        url: `asset-${i}.js`, hash: `sha256-test${i}`
    }));
    const app = worker({
        assets,
        cacheAsset: async request => {
            if (request.url.endsWith('/asset-4.js'))
                throw new Error('Integrity mismatch');
        }
    });
    await assert.rejects(app.lifecycle('install'), /Integrity mismatch/);
    assert.equal(app.requests.length, 8);
    assert.equal(app.claims, 0);
    assert.equal(app.skips, 0);
    assert.equal(app.deleted.length, 0);
    assert.equal(app.warnings.length, 1);
    assert.match(app.warnings[0][0], /asset-4\.js/);
});

test('activation removes only obsolete Lumi app caches', async () => {
    const app = worker();
    await app.lifecycle('activate');
    assert.deepEqual(app.deleted, ['lumi-pwa-build1']);
    assert.equal(app.claims, 1);
});

test('a pushed reply shows in the app\'s language, one notification per chat that rings again', async () => {
    const app = worker({ notificationText: { lang: 'he', replyFallback: 'סיים לענות.' } });

    await app.push({
        id: `reply:${notifiedChat}`, kind: 'reply', chatId: notifiedChat, title: 'Trip plan',
        agent: 'Travel Lumi', text: 'Three hotels fit.', host: 'LIGHTO', at: 1793000000000
    });
    await app.push({
        id: `reply:${notifiedChat}`, kind: 'reply', chatId: notifiedChat, title: 'Trip plan', text: '', at: 1793000060000
    });

    const [first, second] = app.notifications.map(plain);
    assert.equal(first.title, 'Trip plan');
    assert.deepEqual(first.options, {
        body: 'Travel Lumi: Three hotels fit.',
        tag: notifiedChat,
        renotify: true,
        timestamp: 1793000000000,
        lang: 'he',
        icon: 'https://lumi.test/app/icons/lumi-192.png',
        badge: 'https://lumi.test/app/icons/lumi-badge-96.png',
        data: { chatId: notifiedChat, title: 'Trip plan', at: 1793000000000 }
    });
    assert.equal(second.options.body, 'סיים לענות.');
    assert.equal(second.options.tag, notifiedChat);
    assert.equal(second.options.renotify, true);
    assert.equal(second.options.timestamp, 1793000060000);
});

test('a push that arrives late never replaces what a chat shows about something newer', async () => {
    const otherChat = '0d6f2c3a-1b2c-4d5e-8f90-a1b2c3d4e5f6';
    const app = worker();

    await app.push({ kind: 'approval', chatId: notifiedChat, title: 'Trip plan', text: 'Run setup.ps1', host: 'LIGHTO', at: 2000 });
    // A reply the push service held while the phone slept arrives after the approval that followed it.
    await app.push({ kind: 'reply', chatId: notifiedChat, title: 'Trip plan', text: 'Done.', host: 'LIGHTO', at: 1000 });
    await app.push({ kind: 'reply', chatId: otherChat, title: 'Groceries', text: 'List ready.', host: 'LIGHTO', at: 500 });
    await app.push({ kind: 'reply', chatId: notifiedChat, title: 'Trip plan', text: 'All set.', host: 'LIGHTO', at: 3000 });

    const [approval, late, other, newest] = app.notifications.map(plain);
    assert.equal(approval.options.body, 'Needs your approval on LIGHTO: Run setup.ps1');
    // Every push must show a notification, so the late one shows the approval again, quietly.
    assert.equal(late.title, 'Trip plan');
    assert.equal(late.options.body, approval.options.body);
    assert.equal(late.options.tag, notifiedChat);
    assert.equal(late.options.renotify, false);
    assert.equal(late.options.timestamp, 2000);
    assert.deepEqual(late.options.data, approval.options.data);
    // Other chats keep their own notifications.
    assert.equal(other.options.body, 'List ready.');
    assert.equal(other.options.renotify, true);
    // Something newer replaces it and rings again.
    assert.equal(newest.options.body, 'All set.');
    assert.equal(newest.options.renotify, true);
});

test('questions, forms, approvals and tests say what Lumi waits for, in English until the app saves its words', async () => {
    const app = worker();

    await app.push({ kind: 'question', chatId: notifiedChat, title: 'Trip plan', text: 'Which city first?', host: 'LIGHTO' });
    await app.push({ kind: 'input', chatId: notifiedChat, title: 'Trip plan', text: 'Trip details', host: 'LIGHTO' });
    await app.push({ kind: 'approval', chatId: notifiedChat, title: 'Trip plan', text: 'Run setup.ps1', host: 'LIGHTO' });
    await app.push({ kind: 'test', id: 'test:1', title: '', text: '', host: 'LIGHTO' });

    const shown = app.notifications.map(plain);
    assert.deepEqual(shown.map(notification => notification.options.body), [
        'Which city first?',
        'Needs your input: Trip details',
        'Needs your approval on LIGHTO: Run setup.ps1',
        'This is how LIGHTO will reach you while you\'re away.'
    ]);
    assert.equal(shown[3].title, 'Notifications work');
    assert.equal(shown[3].options.tag, 'lumi-test');
    assert.equal(shown[3].options.data.chatId, null);
    assert.equal(shown[0].options.lang, 'en');
});

test('the worker\'s English wording is the app\'s own', () => {
    const catalog = readFileSync(
        new URL('../../src/Lumi.Mobile/Localization/ChatSessionStrings.resx', import.meta.url), 'utf8');
    const worker = source('service-worker.js');
    for (const [field, key] of [
        ['testTitle', 'NotificationTestTitle'],
        ['testText', 'NotificationTestText'],
        ['inputText', 'NotificationInputText'],
        ['approvalText', 'NotificationApprovalText'],
        ['replyFallback', 'NotificationReplyFallback']
    ]) {
        const expected = catalog.match(new RegExp(`<data name="${key}"[^>]*><value>([^<]*)</value>`))[1];
        const actual = worker.match(new RegExp(`${field}: '((?:[^'\\\\]|\\\\.)*)'`))[1].replace(/\\'/g, '\'');
        assert.equal(actual, expected, field);
    }
});

test('an unreadable push still shows a notification, as browsers require', async () => {
    const app = worker();

    await app.push(new Error('Not JSON'));
    await app.push(undefined);

    assert.equal(app.notifications.length, 2);
    assert.equal(app.notifications[0].title, 'Lumi');
    assert.equal(app.notifications[0].options.body, '');
    assert.equal(app.notifications[0].options.tag, 'lumi');
    assert.equal(app.warnings.length, 1);
});

test('tapping a notification brings the open app forward on its chat', async () => {
    const focused = [];
    const posted = [];
    const client = (url, focusError) => ({
        url,
        async focus() {
            if (focusError)
                throw focusError;
            focused.push(url);
            return this;
        },
        postMessage: message => posted.push({ url, message })
    });
    const app = worker({
        appClients: [client('https://lumi.test/elsewhere/'), client('https://lumi.test/app/?workerframes=1')]
    });

    const closed = await app.click({ chatId: notifiedChat, title: 'Trip plan' });

    assert.equal(closed, 1);
    assert.deepEqual(focused, ['https://lumi.test/app/?workerframes=1']);
    assert.deepEqual(plain(posted), [{
        url: 'https://lumi.test/app/?workerframes=1',
        message: { type: 'lumi-open-chat', chatId: notifiedChat, title: 'Trip plan' }
    }]);
    assert.deepEqual(app.openedWindows, []);

    // A window the browser will not bring forward still opens the chat.
    const stubborn = worker({ appClients: [client('https://lumi.test/app/', new Error('Not allowed'))] });
    await stubborn.click({ chatId: notifiedChat, title: 'Trip plan' });
    assert.equal(posted.length, 2);
    assert.equal(stubborn.warnings.length, 1);
});

test('tapping a notification with the app closed opens it on that chat', async () => {
    const app = worker();

    await app.click({ chatId: notifiedChat, title: 'Trip plan' });
    await app.click({ chatId: null, title: '' });

    assert.deepEqual(app.openedWindows, [`https://lumi.test/app/?lumi-chat=${notifiedChat}`, 'https://lumi.test/app/']);
});

test('a reply offers its suggestions as buttons, as many as the browser shows', async () => {
    const reply = {
        kind: 'reply', chatId: notifiedChat, title: 'Trip plan', text: 'Three hotels fit.', host: 'LIGHTO', at: 2000,
        suggestions: ['Book the Dan', 'Compare prices', 'Show me more']
    };
    const app = worker({ maxActions: 2 });

    await app.push(reply);
    await app.push({ ...reply, kind: 'question', chatId: '0d6f2c3a-1b2c-4d5e-8f90-a1b2c3d4e5f6', at: 2500 });
    // An older push that arrives late shows the reply again, buttons and all.
    await app.push({ kind: 'approval', chatId: notifiedChat, title: 'Trip plan', text: 'Run setup.ps1', host: 'LIGHTO', at: 1000 });

    const [shown, question, late] = app.notifications.map(plain);
    assert.deepEqual(shown.options.actions, [
        { action: 'suggest:0', title: 'Book the Dan' },
        { action: 'suggest:1', title: 'Compare prices' }
    ]);
    assert.deepEqual(shown.options.data.suggestions, ['Book the Dan', 'Compare prices']);
    assert.equal(question.options.actions, undefined);
    assert.deepEqual(late.options.actions, shown.options.actions);
    assert.deepEqual(late.options.data, shown.options.data);

    // A browser without notification buttons, like Safari, shows the reply alone.
    const safari = worker();
    await safari.push(reply);
    assert.equal(plain(safari.notifications[0]).options.actions, undefined);
    assert.equal(plain(safari.notifications[0]).options.data.suggestions, undefined);
});

test('picking a suggestion leaves it for the app, which opens on its chat', async () => {
    const data = { chatId: notifiedChat, title: 'Trip plan', at: 2000, suggestions: ['Book the Dan', 'Compare prices'] };
    const app = worker({ maxActions: 2 });

    await app.click(data, 'suggest:1');
    // A tap on the notification itself, or a button it does not have, sends nothing.
    await app.click(data);
    await app.click(data, 'suggest:7');

    assert.deepEqual(app.pendingSends.map(({ chatId, text }) => ({ chatId, text })), [{ chatId: notifiedChat, text: 'Compare prices' }]);
    const chatUrl = `https://lumi.test/app/?lumi-chat=${notifiedChat}`;
    assert.ok(Number.parseInt(app.pendingSends[0].pick, 10) > Date.now());
    assert.deepEqual(app.openedWindows, [`${chatUrl}&lumi-pick=${app.pendingSends[0].pick}`, chatUrl, chatUrl]);
});

test('the app sends a picked suggestion in its chat once it is in front, once, and only soon after', async () => {
    const caches = notificationCaches();
    const pending = 'lumi-notifications https://lumi.test/app/pending-send.json?pick=';
    const leave = (chatId, at = Date.now()) => {
        const pick = notificationPick(at + 5 * 60_000);
        caches.saved.set(pending + pick, JSON.stringify({ chatId, text: 'Compare prices' }));
        return pick;
    };
    const opened = [];
    const sent = [];
    const app = host({ hidden: true, notifications: { caches } });
    app.context.configureNotificationClicks(chatId => opened.push(chatId), (chatId, text) => sent.push([chatId, text]));
    const flush = () => new Promise(resolve => setImmediate(resolve));
    const tap = async pick => {
        app.serviceWorker.dispatch('message', { data: { type: 'lumi-open-chat', chatId: notifiedChat, title: 'Trip plan', pick } });
        await flush();
    };

    // On a locked phone the app may already be told, but nothing goes until it is in front.
    const pick = leave(notifiedChat);
    await tap(pick);
    assert.deepEqual(opened, [notifiedChat]);
    assert.deepEqual(sent, []);
    app.document.hidden = false;
    app.document.dispatch('visibilitychange');
    await flush();
    assert.deepEqual(sent, [[notifiedChat, 'Compare prices']]);
    assert.equal(caches.saved.has(pending + pick), false);

    // Opening the chat again sends nothing more, nor does a suggestion for another chat, or an old one.
    await tap();
    await tap(leave('0d6f2c3a-1b2c-4d5e-8f90-a1b2c3d4e5f6'));
    await tap(leave(notifiedChat, Date.now() - 6 * 60 * 1000));
    assert.deepEqual(sent, [[notifiedChat, 'Compare prices']]);
    assert.equal(caches.saved.size, 0);

    // An abandoned pick is not permission to send on an ordinary tap in the same chat, or on a stale click.
    const fresh = leave(notifiedChat);
    await tap();
    await tap(pick);
    assert.equal(sent.length, 1);
    await tap(fresh);
    assert.equal(sent.length, 2);
});

test('a notification suggestion that opens the app keeps its receipt through sign-in, not in a retry', async () => {
    const origin = 'https://private-47654.uks1.devtunnels.ms';
    const sender = worker({ scope: `${origin}/app/` });
    await sender.click({ chatId: notifiedChat, suggestions: ['Use this suggestion'] }, 'suggest:0');
    const caches = notificationCaches();
    const { pick, ...pending } = sender.pendingSends[0];
    caches.saved.set(`lumi-notifications ${origin}/app/pending-send.json?pick=${pick}`, JSON.stringify(pending));
    const app = host({ origin, notifications: { caches } });
    app.window.location.href = sender.openedWindows[0];
    app.window.location.assign = () => assert.fail('Do not leave an abandoned reply receipt in browser history');
    assert.equal(app.context.signInToGateway(), true);
    app.window.location.href = app.navigations[0];
    app.context.configureAppLifecycle(() => {});
    const sent = [];
    app.context.configureNotificationClicks(() => {}, (chat, text) => sent.push([chat, text]));
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(sent, [[notifiedChat, 'Use this suggestion']]);
    assert.equal(app.window.location.href, `${origin}/app/`);
    assert.equal(caches.saved.size, 0);
});

test('a fresh notification on the stopped screen navigates without consuming its pick in the dead app', () => {
    const app = host({ runtimeStopped: true });
    const pick = notificationPick();
    app.window.location.href = `https://lumi.test/app/?lumi-home=1&renderer=copy-free`;
    const unexpected = () => assert.fail('Do not call the stopped app');
    app.context.configureNotificationClicks(unexpected, unexpected);
    app.serviceWorker.dispatch('message', { data: { type: 'lumi-open-chat', chatId: notifiedChat, pick } });
    assert.deepEqual(app.navigations, [`https://lumi.test/app/?lumi-chat=${notifiedChat}&lumi-pick=${pick}&renderer=copy-free`]);
});

test('overlapping notification picks cannot consume each other, and a tab hidden during the read waits', async () => {
    const first = notificationPick(), second = notificationPick();
    const stored = new Map([[first, 'First reply'], [second, 'Second reply']]);
    let beginRead, finishRead;
    const reading = new Promise(resolve => { beginRead = resolve; });
    const resume = new Promise(resolve => { finishRead = resolve; });
    const caches = { async open() { return {
        async match(url) {
            const pick = new URL(url).searchParams.get('pick'), text = stored.get(pick);
            if (!text) return;
            return { async json() {
                if (pick === first) { beginRead(); await resume; }
                return { chatId: notifiedChat, text };
            } };
        },
        async delete(url) { return stored.delete(new URL(url).searchParams.get('pick')); }
    }; } };
    const app = host({ notifications: { caches } });
    const sent = [];
    app.context.configureNotificationClicks(() => {}, (_, text) => sent.push(text));
    const tap = pick => app.serviceWorker.dispatch('message', { data: { type: 'lumi-open-chat', chatId: notifiedChat, pick } });
    tap(first);
    await reading;
    tap(second);
    await new Promise(resolve => setImmediate(resolve));
    app.document.hidden = true;
    finishRead();
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(sent, ['Second reply']);
    app.document.hidden = false;
    app.document.dispatch('visibilitychange');
    assert.deepEqual(sent, ['Second reply', 'First reply']);
    assert.equal(stored.size, 0);
});
test('notification support says what a browser needs first', () => {
    const support = (options, secure = true) =>
        host({ secure, notifications: { userAgent: 'Android 15 Chrome/143.0.0.0', ...options } }).context.getNotificationSupport();

    assert.equal(support({}), 'supported');
    assert.equal(support({}, false), 'insecure');
    assert.equal(support({ userAgent: 'iPhone OS 18 Safari/605.1' }), 'home-screen');
    assert.equal(support({ userAgent: 'iPhone OS 18 Safari/605.1', standalone: true }), 'supported');
    assert.equal(support({ userAgent: 'Macintosh Safari/605.1', platform: 'MacIntel', maxTouchPoints: 5 }), 'home-screen');
    assert.equal(support({ userAgent: 'Macintosh Safari/605.1', platform: 'MacIntel', maxTouchPoints: 0 }), 'supported');
    assert.equal(support({ supported: false }), 'unsupported');
});

test('turning notifications on asks the browser and reports its answer', async () => {
    const app = host({ notifications: { permission: 'default', answer: 'granted' } });
    assert.equal(app.context.getNotificationPermission(), 'default');
    assert.equal(await app.context.requestNotificationPermission(), 'granted');
    assert.equal(app.context.getNotificationPermission(), 'granted');

    const without = host({ notifications: { supported: false } });
    assert.equal(without.context.getNotificationPermission(), 'denied');
    assert.equal(await without.context.requestNotificationPermission(), 'denied');
});

test('subscribing leaves the wording for the worker and keeps one subscription for the PC\'s key', async () => {
    const manager = pushManager();
    const caches = notificationCaches();
    const app = host({ notifications: { permission: 'granted', caches, pushManager: manager } });

    const first = JSON.parse(await app.context.subscribeToPush(pcKey, '{"lang":"he"}'));
    const again = JSON.parse(await app.context.subscribeToPush(pcKey, '{"lang":"he"}'));

    assert.deepEqual(first, { endpoint: 'https://fcm.googleapis.com/fcm/send/browser', p256dh: 'BBrowserKey', auth: 'Secret' });
    assert.deepEqual(again, first);
    assert.equal(manager.calls.subscribed.length, 1);
    assert.equal(manager.calls.subscribed[0].userVisibleOnly, true);
    assert.deepEqual(
        Array.from(manager.calls.subscribed[0].applicationServerKey),
        Array.from(Buffer.from(pcKey, 'base64url')));
    assert.equal(caches.saved.get('lumi-notifications https://lumi.test/app/notification-text.json'), '{"lang":"he"}');
});

test('a subscription for another key is replaced, and a browser without a push service is refused', async () => {
    const replaced = pushManager({ existing: { key: new Uint8Array(65).fill(9).buffer } });
    const app = host({ notifications: { permission: 'granted', caches: notificationCaches(), pushManager: replaced } });
    await app.context.subscribeToPush(pcKey, '{}');
    assert.equal(replaced.calls.unsubscribed, 1);
    assert.equal(replaced.calls.subscribed.length, 1);

    const removed = pushManager({ endpoint: 'https://permanently-removed.invalid/fcm/send/browser' });
    const edge = host({ notifications: { permission: 'granted', caches: notificationCaches(), pushManager: removed } });
    await assert.rejects(edge.context.subscribeToPush(pcKey, '{}'), /no working push service/);
    assert.equal(removed.calls.unsubscribed, 1);
});

test('turning notifications off ends the browser\'s subscription', async () => {
    const manager = pushManager({ existing: { key: Buffer.from(pcKey, 'base64url') } });
    const app = host({ notifications: { pushManager: manager } });

    await app.context.unsubscribeFromPush();
    await app.context.unsubscribeFromPush();

    assert.equal(manager.calls.unsubscribed, 1);
});

test('opening a chat takes down only that chat\'s notifications', async () => {
    const closed = [];
    const shown = ['chat-1', 'chat-2', 'chat-1'].map((tag, index) => ({ tag, close: () => closed.push(`${tag}#${index}`) }));
    const app = host({ notifications: { shown } });

    app.context.clearChatNotifications('chat-1');
    await settle();

    assert.deepEqual(closed, ['chat-1#0', 'chat-1#2']);
});

test('a tapped notification opens its chat from the worker, or from the address it opened', () => {
    const opened = [];
    const app = host({ notifications: {} });
    app.window.location.href = `https://lumi.test/app/?workerframes=1&lumi-chat=${notifiedChat}`;

    app.context.configureNotificationClicks((chatId, title) => opened.push([chatId, title]));
    assert.deepEqual(opened, [[notifiedChat, '']]);
    assert.equal(app.window.location.href, 'https://lumi.test/app/?workerframes=1');
    assert.equal(app.serviceWorker.messagesStarted, true);

    app.serviceWorker.dispatch('message', { data: { type: 'lumi-open-chat', chatId: notifiedChat, title: 'Trip plan' } });
    app.serviceWorker.dispatch('message', { data: { type: 'lumi-open-chat', chatId: 'javascript:alert(1)' } });
    app.serviceWorker.dispatch('message', { data: { type: 'lumi-other', chatId: notifiedChat } });
    assert.deepEqual(opened, [[notifiedChat, ''], [notifiedChat, 'Trip plan']]);
});

test('the worker tells the open app about every push it showed, so a test can confirm delivery', async () => {
    const posted = [];
    const client = (url, fails = false) => ({
        url,
        postMessage(message) {
            if (fails)
                throw new Error('The page is closing.');
            posted.push({ url, message });
        }
    });
    const app = worker({
        appClients: [client('https://lumi.test/app/'), client('https://lumi.test/elsewhere/'), client('https://lumi.test/app/?workerframes=1', true)]
    });

    await app.push({ kind: 'test', id: 'test:1', title: '', text: '', host: 'LIGHTO', at: 5000 });
    await app.push({ kind: 'reply', chatId: notifiedChat, title: 'Trip plan', text: 'Done.', host: 'LIGHTO', at: 2000 });
    // A late push that shows the chat's newer notification again still arrived.
    await app.push({ kind: 'reply', chatId: notifiedChat, title: 'Trip plan', text: 'Older.', host: 'LIGHTO', at: 1000 });

    assert.deepEqual(plain(posted), ['test', 'reply', 'reply'].map(kind => ({
        url: 'https://lumi.test/app/',
        message: { type: 'lumi-push-received', kind }
    })));
    // A page that can't be told doesn't keep the notification from showing.
    assert.equal(app.notifications.length, 3);
    assert.equal(app.warnings.length, 3);
});

test('a test counts as delivered only once the worker reports a test push, and as lost when none comes', async () => {
    const app = host({ notifications: {} });

    const arrived = app.context.expectTestPush(20000);
    assert.equal(app.serviceWorker.messagesStarted, true);
    app.serviceWorker.dispatch('message', { data: { type: 'lumi-push-received', kind: 'reply' } });
    app.serviceWorker.dispatch('message', { data: { type: 'lumi-open-chat', kind: 'test' } });
    app.serviceWorker.dispatch('message', { data: { type: 'lumi-push-received', kind: 'test' } });
    assert.equal(await arrived, true);
    assert.equal(app.timers.size, 0);

    const lost = app.context.expectTestPush(20000);
    const [timer] = [...app.timers.values()];
    assert.equal(timer.ms, 20000);
    timer.callback();
    assert.equal(await lost, false);
    // Each wait stops listening when it ends.
    app.serviceWorker.dispatch('message', { data: { type: 'lumi-push-received', kind: 'test' } });
    assert.equal(app.timers.size, 0);
});

test('an app opened from the Home Screen counts as installed; a browser tab does not', () => {
    assert.equal(host({ notifications: {} }).context.isInstalledApp(), false);
    assert.equal(host({ notifications: { standalone: true } }).context.isInstalledApp(), true);
    const safari = host({ notifications: {} });
    safari.context.navigator.standalone = true;
    assert.equal(safari.context.isInstalledApp(), true);
});

test('the app keeps still for a phone that asks for less motion', () => {
    assert.equal(host({ reducedMotion: true, dark: true }).context.isMotionReduced(), true);
    assert.equal(host({ dark: true }).context.isMotionReduced(), false);
});

test('installation help works across mobile browsers without depending on an install event', () => {
    for (const browser of ['Chrome/143.0', 'EdgA/143.0', 'SamsungBrowser/28.0', 'Firefox/143.0']) {
        const app = host({ notifications: { userAgent: `Mozilla/5.0 (Android 15; Mobile) ${browser}` } });
        assert.equal(app.context.getWebAppInstallMode(), 'android');
    }
    for (const browser of ['Safari/604.1', 'CriOS/143.0', 'FxiOS/143.0']) {
        const app = host({ notifications: { userAgent: `Mozilla/5.0 (iPhone) ${browser}` } });
        assert.equal(app.context.getWebAppInstallMode(), 'apple');
    }
    assert.equal(host({ notifications: {
        userAgent: 'Mozilla/5.0 (Macintosh) Safari/604.1', platform: 'MacIntel', maxTouchPoints: 5
    } }).context.getWebAppInstallMode(), 'apple');
    assert.equal(host({ notifications: {
        userAgent: 'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/158.0.0.0 Safari/537.36 Edg/158.0.0.0',
        platform: 'Linux x86_64', maxTouchPoints: 5, coarsePointer: true
    } }).context.getWebAppInstallMode(), 'android');
    assert.equal(host({ notifications: {
        userAgent: 'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/158.0.0.0 Safari/537.36 Edg/158.0.0.0',
        platform: 'Linux x86_64', maxTouchPoints: 5, coarsePointer: false
    } }).context.getWebAppInstallMode(), 'unavailable');
});

test('installed web apps never offer installation, including alternative display modes and Apple standalone', () => {
    for (const displayMode of ['standalone', 'minimal-ui', 'fullscreen', 'window-controls-overlay']) {
        const app = host({ displayMode });
        assert.equal(app.context.getWebAppInstallMode(), 'unavailable');
        app.window.dispatch('beforeinstallprompt', {
            preventDefault() { assert.fail('an installed app must not capture an install prompt'); }
        });
        assert.equal(app.context.getWebAppInstallMode(), 'unavailable');
    }
    const apple = host();
    apple.context.navigator.standalone = true;
    assert.equal(apple.context.getWebAppInstallMode(), 'unavailable');
    assert.equal(host({ referrer: 'android-app://com.example.app' }).context.getWebAppInstallMode(), 'unavailable');
});

test('desktop and insecure browsers are not promoted as installable mobile apps', () => {
    const desktop = host({ notifications: {
        userAgent: 'Mozilla/5.0 (Windows NT 10.0) Chrome/143.0', platform: 'Win32', maxTouchPoints: 0
    } });
    assert.equal(desktop.context.getWebAppInstallMode(), 'unavailable');
    desktop.window.dispatch('beforeinstallprompt', {
        preventDefault() { assert.fail('leave desktop browser installation alone'); }
    });
    assert.equal(host({ secure: false }).context.getWebAppInstallMode(), 'unavailable');
});

test('a real browser-issued install event is invoked once, for either user choice', async () => {
    for (const outcome of ['accepted', 'dismissed']) {
        const app = host();
        const changes = [];
        app.context.configureWebAppInstallation(() => changes.push(app.context.getWebAppInstallMode()));
        let prevented = false;
        let prompts = 0;
        app.window.dispatch('beforeinstallprompt', {
            preventDefault() { prevented = true; },
            prompt() { prompts++; return Promise.resolve(); },
            userChoice: Promise.resolve({ outcome })
        });
        assert.equal(prevented, true);
        assert.equal(app.context.getWebAppInstallMode(), 'prompt');
        assert.equal(await app.context.installWebApp(), outcome);
        assert.equal(await app.context.installWebApp(), 'unavailable');
        assert.equal(prompts, 1);
        assert.deepEqual(changes, ['android', 'prompt', 'android']);
    }
});

test('installing through the browser menu immediately removes installation UI in the existing tab', async () => {
    const app = host();
    const changes = [];
    app.context.configureWebAppInstallation(() => changes.push(app.context.getWebAppInstallMode()));
    app.window.dispatch('beforeinstallprompt', { preventDefault() {} });
    app.window.dispatch('appinstalled');
    // Completing an installation does not turn this tab into the installed app. Notification
    // permissions and their instructions must still describe the browser tab.
    assert.equal(app.context.isInstalledApp(), false);
    assert.equal(app.context.getWebAppInstallMode(), 'unavailable');
    assert.equal(await app.context.installWebApp(), 'unavailable');
    assert.deepEqual(changes, ['android', 'prompt', 'unavailable']);

    const changing = host();
    const modes = [];
    changing.context.configureWebAppInstallation(() => modes.push(changing.context.getWebAppInstallMode()));
    const standalone = changing.displayMedia.get('(display-mode: standalone)');
    standalone.matches = true;
    standalone.dispatch('change');
    assert.deepEqual(modes, ['android', 'unavailable']);
});

test('a failed native install prompt reports the failure and cannot reuse its consumed event', async () => {
    const app = host();
    app.window.dispatch('beforeinstallprompt', {
        preventDefault() {},
        prompt() { return Promise.reject(new Error('browser refused')); }
    });
    await assert.rejects(app.context.installWebApp(), /browser refused/);
    assert.equal(app.context.getWebAppInstallMode(), 'android');
    assert.equal(await app.context.installWebApp(), 'unavailable');
});

test('switching computers opens a bare web app, not the source invitation or notification', () => {
    const { context } = viewportHost();
    const navigations = [];
    context.URL = URL;
    context.location = {
        origin: 'http://100.75.0.2:54741',
        href: 'http://100.75.0.2:54741/app/?lumi-chat=old&lumi-pick=old#lumi-pair=old',
        assign: url => navigations.push(url)
    };
    const other = 'http://100.75.0.2:54742';
    for (const invalid of [context.location.origin, `${other}/another`, `${other}?chat=1`,
        `${other}#lumi-pair=old`, 'http://user@100.75.0.2:54742', 'file:///app/'])
        assert.equal(context.openComputerWebApp(invalid), false);
    assert.equal(context.openComputerWebApp(other), true);
    assert.deepEqual(navigations, [`${other}/app/`]);
});

test('each browser pairs under its own name, so the PC can tell side-by-side browsers apart', () => {
    const app = viewportHost();
    const name = (userAgent, extra = {}) => {
        Object.assign(app.context.navigator, { userAgent, platform: '', maxTouchPoints: 0, ...extra });
        return app.context.getDeviceName();
    };

    assert.equal(name('Mozilla/5.0 (Linux; Android 15; SM-S928B) AppleWebKit/537.36 (KHTML, like Gecko) SamsungBrowser/28.0 Chrome/130.0.0.0 Mobile Safari/537.36'), 'Samsung Internet (Android)');
    assert.equal(name('Mozilla/5.0 (Linux; Android 15; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Mobile Safari/537.36 EdgA/143.0.0.0'), 'Edge (Android)');
    assert.equal(name('Mozilla/5.0 (Linux; Android 15; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Mobile Safari/537.36'), 'Chrome (Android)');
    assert.equal(name('Mozilla/5.0 (Linux; Android 15) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Mobile Safari/537.36 OPR/85.0'), 'Opera (Android)');
    assert.equal(name('Mozilla/5.0 (Android 15; Mobile; rv:143.0) Gecko/143.0 Firefox/143.0'), 'Firefox (Android)');
    assert.equal(name('Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1'), 'Safari (iPhone)');
    assert.equal(name('Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/143.0 Mobile/15E148 Safari/604.1'), 'Chrome (iPhone)');
    assert.equal(name('Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15', { platform: 'MacIntel', maxTouchPoints: 5 }), 'Safari (iPad)');
    assert.equal(name('Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0'), 'Edge (Windows)');
    assert.equal(name(''), '');
});

test('coordinated recovery activation retains older verified runtimes for other open app pages', async () => {
    const app = worker({
        appClients: [{ url: 'https://lumi.test/app/?lumi-fresh=1' }, { url: 'https://lumi.test/app/' }],
        legacyFramework: 'https://lumi.test/app/_framework/runtime.oldhash.wasm'
    });
    await app.message('lumi-activate-recovery', 'https://elsewhere.test/app/');
    assert.equal(app.skips, 0);
    await app.message('lumi-activate-recovery', 'https://lumi.test/outside/');
    assert.equal(app.skips, 0);
    await app.message('lumi-activate-recovery', 'https://lumi.test/app/');
    assert.equal(app.skips, 1);
    await app.lifecycle('activate');
    assert.equal(app.deleted.length, 0);
    assert.deepEqual(await app.fetch('https://lumi.test/app/_framework/runtime.oldhash.wasm'),
        { legacy: 'https://lumi.test/app/_framework/runtime.oldhash.wasm' });
    assert.equal(await app.fetch('https://lumi.test/lumi/transcript'), undefined);
    assert.equal(app.network.length, 0);
});

test('normal update activation stays staged until no other top-level Lumi window is open', async () => {
    const appClients = [
        { id: 'requester', url: 'https://lumi.test/app/' },
        { id: 'another', url: 'https://lumi.test/app/?other=1' },
        { id: 'preview', url: 'https://lumi.test/app/html-preview.html', frameType: 'nested' }
    ];
    const app = worker({
        appClients,
        legacyFramework: 'https://lumi.test/app/_framework/runtime.oldhash.wasm'
    });
    await app.message('lumi-activate-update', 'https://elsewhere.test/app/');
    await app.message('lumi-activate-update', 'https://lumi.test/outside/');
    await app.message('unknown', 'https://lumi.test/app/');
    assert.equal(app.skips, 0);
    await app.message('lumi-activate-update', 'https://lumi.test/app/');
    assert.equal(app.skips, 0);
    assert.deepEqual(app.updateReplies, ['lumi-update-deferred']);
    appClients.splice(1, 1);
    await app.message('lumi-activate-update', 'https://lumi.test/app/');
    assert.equal(app.skips, 1);
    await app.lifecycle('activate');
    assert.equal(app.deleted.length, 0);
    assert.deepEqual(await app.fetch('https://lumi.test/app/_framework/runtime.oldhash.wasm'),
        { legacy: 'https://lumi.test/app/_framework/runtime.oldhash.wasm' });
});

test('warm icon navigation and WASM resources use the installed cache without network requests', async () => {
    const app = worker();
    assert.deepEqual(await app.fetch('https://lumi.test/app/', { mode: 'navigate' }),
        { cached: 'https://lumi.test/app/index.html' });
    assert.deepEqual(await app.fetch('https://lumi.test/app/index.html?source=icon', { mode: 'navigate' }),
        { cached: 'https://lumi.test/app/index.html' });
    assert.deepEqual(await app.fetch('https://lumi.test/app/_framework/runtime.wasm'),
        { cached: 'https://lumi.test/app/_framework/runtime.wasm' });
    assert.equal(app.network.length, 0);
});

test('a private launch opens the installed shell without any document request to the gateway', async () => {
    const origin = 'https://private-47654.uks1.devtunnels.ms';
    const launches = ['/app/', '/app/index.html?source=icon'];
    const app = worker({ scope: origin + '/app/', networkHeaders: { 'X-Lumi-Response': 'remote' } });
    for (const launch of launches) {
        const result = await app.fetch(origin + launch, { mode: 'navigate' });
        assert.deepEqual(result, { cached: origin + '/app/index.html' });
    }
    assert.equal(app.network.length, 0);
    assert.equal(app.requests.length, 0);
});

test('a private launch without a verified shell leaves the real gateway response to the browser', async () => {
    const origin = 'https://private-47654.uks1.devtunnels.ms';
    for (const [status, type] of [[200, 'basic'], [401, 'basic'], [403, 'basic'], [0, 'opaqueredirect']]) {
        const app = worker({ scope: origin + '/app/', missingCache: true, networkStatus: status, networkType: type });
        const result = await app.fetch(origin + '/app/', { mode: 'navigate' });
        assert.equal(result.status, status);
        assert.equal(result.type, type);
        assert.equal(app.network.length, 1);
    }
});

test('a private launch works offline with cached assets but does not cache a gateway error', async () => {
    const origin = 'https://private-47654.uks1.devtunnels.ms';
    for (const options of [
        { networkError: new Error('Offline') }, { networkStatus: 502 },
        { networkStatus: 503 }, { networkStatus: 504 }
    ]) {
        const app = worker({ scope: origin + '/app/', ...options });
        assert.deepEqual(await app.fetch(origin + '/app/', { mode: 'navigate' }),
            { cached: origin + '/app/index.html' });
        assert.equal(app.network.length, 0);
        assert.equal(app.requests.length, 0);
    }
    const missing = worker({
        scope: origin + '/app/', missingCache: true, networkError: new Error('Offline')
    });
    await assert.rejects(missing.fetch(origin + '/app/', { mode: 'navigate' }), /Offline/);
});

test('private navigation sign-in does not put WASM or live APIs on the document network path', async () => {
    const origin = 'https://private-47654.uks1.devtunnels.ms';
    const app = worker({ scope: origin + '/app/' });
    assert.deepEqual(await app.fetch(origin + '/app/_framework/runtime.wasm'),
        { cached: origin + '/app/_framework/runtime.wasm' });
    assert.equal(await app.fetch(origin + '/lumi/hello'), undefined);
    assert.equal(await app.fetch(origin + '/lumi/events'), undefined);
    assert.equal(app.network.length, 0);
});

test('fresh recovery documents and scripts always escape the static app cache', async () => {
    const app = worker();
    assert.equal(await app.fetch('https://lumi.test/app/cache-recovery.html', { mode: 'navigate' }), undefined);
    assert.equal(await app.fetch('https://lumi.test/app/cache-recovery.js'), undefined);
    assert.equal(app.network.length, 0);
    assert.equal(app.requests.length, 0);
});

test('Microsoft sign-in navigation reaches the gateway without intercepting or rebuilding the app', async () => {
    const origin = 'https://private-47654.uks1.devtunnels.ms';
    const app = worker({ scope: origin + '/app/' });
    assert.equal(await app.fetch(origin + '/app/?lumi-signin=1', { mode: 'navigate' }), undefined);
    assert.equal(app.network.length, 0);
    assert.equal(app.requests.length, 0);
});

test('APIs, files, foreign origins, commands and unknown assets are never intercepted or cached', async () => {
    const app = worker();
    for (const url of [
        'https://lumi.test/lumi/hello', 'https://lumi.test/lumi/pair',
        'https://lumi.test/lumi/events', 'https://lumi.test/lumi/transcript',
        'https://lumi.test/lumi/files/secret.txt', 'https://other.test/app/main.js',
        'https://lumi.test/app/unknown.js'
    ]) {
        assert.equal(await app.fetch(url), undefined, url);
    }
    assert.equal(await app.fetch('https://lumi.test/app/main.js', { method: 'POST' }), undefined);
    assert.equal(await app.fetch('https://lumi.test/app/?lumi-refresh=1', { mode: 'navigate' }), undefined);
    assert.equal(app.network.length, 0);
});

test('an evicted cache falls back to the real request without storing an unchecked response', async () => {
    const app = worker({ missingCache: true });
    assert.deepEqual(await app.fetch('https://lumi.test/app/main.js'),
        { network: 'https://lumi.test/app/main.js', status: 200, type: 'basic' });
    assert.equal(app.network.length, 1);
    assert.equal(app.requests.length, 0);
});

const publishRoot = process.env.LUMI_PWA_PUBLISH_ROOT;
test('published inventory covers final app/WASM bytes with stable content hashes', { skip: !publishRoot }, () => {
    const content = readFileSync(path.join(publishRoot, 'service-worker-assets.js'), 'utf8');
    const self = {};
    vm.runInNewContext(content, { self });
    const assets = self.lumiAssets;
    assert.ok(assets.length > 5);
    const avaloniaModules = ['_content/Avalonia.Browser/avalonia.js', '_content/Avalonia.Browser/storage.js'];
    const officeModules = ['docx', 'xlsx', 'pptx'].flatMap(format =>
        [`documents/office/${format}.mjs`, `documents/office/${format}_parser_bg.wasm`]);
    for (const name of ['index.html', 'startup.js', 'main.js', 'browserHost.js', 'pwaHost.js',
        'manifest.webmanifest', 'service-worker.js', '_framework/dotnet.js',
        'documents/viewer.mjs', 'documents/office/tiff.mjs', ...officeModules,
        'pdfPreview.js', 'documents/pdf/pdf.min.mjs', 'documents/pdf/pdf.worker.min.mjs',
        'workerFrames.js', 'workerFramePresenter.js', ...avaloniaModules]) {
        assert.ok(assets.some(asset => asset.url === name), `Missing ${name}`);
    }
    assert.ok(!assets.some(asset => asset.url.startsWith('cache-recovery.')));
    assert.ok(assets.some(asset => asset.url.endsWith('.wasm')));
    const splashIcon = 'icons/lumi-192.png';
    assert.ok(assets.some(asset => asset.url === splashIcon));
    assert.deepEqual(readFileSync(path.join(publishRoot, splashIcon)),
        readFileSync(new URL('../../src/Lumi.Mobile.Android/Resources/mipmap-xxxhdpi/ic_launcher.png', import.meta.url)));
    const workerEntryPath = path.join(publishRoot, 'render-worker-entry.json');
    const { entry } = JSON.parse(readFileSync(workerEntryPath, 'utf8').replace(/^\uFEFF/, ''));
    assert.match(entry, /^render-worker\/[0-9a-f]{64}\/index\.html$/);
    const workerRoot = entry.slice(0, -'index.html'.length);
    assert.deepEqual(
        readFileSync(path.join(publishRoot, entry)),
        readFileSync(path.join(publishRoot, 'index.html')));
    for (const name of ['renderWorkerRuntime.js', 'renderWorkerPlatform.js', 'main.js',
        '_framework/dotnet.js', ...avaloniaModules])
        assert.ok(assets.some(asset => asset.url === workerRoot + name), `Missing worker asset ${name}`);
    assert.ok(assets.some(asset => asset.url === 'fonts/scripts/NotoSansSC-Regular.otf'));
    assert.ok(!assets.some(asset => asset.url.startsWith(workerRoot + 'fonts/scripts/')));
    assert.ok(!assets.some(asset => asset.url.startsWith(workerRoot + 'documents/')));
    assert.ok(assets.some(asset => asset.url.startsWith(workerRoot + '_framework/') && asset.url.endsWith('.wasm')));
    assert.ok(!assets.some(asset => asset.url.startsWith(workerRoot + 'service-worker')));
    assert.ok(!assets.some(asset => asset.url.endsWith('.aotprofile')));
    assert.equal(new Set(assets.map(asset => asset.url)).size, assets.length);
    for (const asset of assets) {
        assert.ok(!asset.url.includes('\\') && !asset.url.includes('..'));
        assert.ok(!/\.(br|gz|map)$/.test(asset.url));
        assert.notEqual(asset.url, 'service-worker-assets.js');
        const bytes = readFileSync(path.join(publishRoot, ...asset.url.split('/')));
        if (asset.url.endsWith('.wasm')) {
            assert.ok(!bytes.includes('AOTPROFILE'), `Mono profiler present in ${asset.url}`);
            assert.ok(!bytes.includes('FinishAotProfile'), `Training hook present in ${asset.url}`);
        }
        assert.equal(asset.hash, 'sha256-' + createHash('sha256').update(bytes).digest('base64'), asset.url);
    }
    for (const name of [...assets.map(asset => asset.url), 'service-worker-assets.js']) {
        const file = path.join(publishRoot, ...name.split('/'));
        for (const [extension, decompress] of [['.br', brotliDecompressSync], ['.gz', gunzipSync]]) {
            if (existsSync(file + extension))
                assert.ok(decompress(readFileSync(file + extension)).equals(readFileSync(file)), name + extension);
        }
    }
    const inventoryBytes = content.slice(0, content.indexOf('self.lumiAssetVersion'));
    assert.equal(self.lumiAssetVersion, createHash('sha256').update(inventoryBytes).digest('hex').toUpperCase());
});
