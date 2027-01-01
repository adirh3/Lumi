import {
    configureBrowserRecovery,
    configureDocumentPreviews,
    configureFilePickerCancellation,
    configureMediaPreviews,
    configureMicrophone,
    configureNativeTextInputs,
    configureViewportInsets,
    hasPendingNativeInput,
    isRuntimeStopped,
    recoverFromGraphicsLoss,
    setWebInvitation,
    showRuntimeRecovery,
    takeWebInvitation
} from './browserHost.js';

window.dispatchEvent(new Event('lumi-pwa-main'));
if (document.documentElement?.dataset)
    document.documentElement.dataset.lumiBootActive = 'true';

// Chrome puts off whatever a page posts through its scheduler for 100 ms after a finger lands, in case a scroll follows.
// Avalonia posts every step of its UI that way, so a touch showed nothing until the finger lifted again. A page without
// postTask gets messages from it instead, and those are not put off.
if (navigator.maxTouchPoints > 0 && globalThis.scheduler)
    globalThis.scheduler.postTask = undefined;

const workerEntry = /^render-worker\/[0-9a-f]{64}\/index\.html$/;
const hostAssets = new URL('./', import.meta.url);
const legacyWorkerPage = workerEntry.test(location.pathname.slice('/app/'.length))
    && location.pathname.startsWith('/app/');
const search = new URLSearchParams(location.search);
const workerFrameMode = search.get('workerframes');
const workerAttemptKey = 'lumi.pwa.worker-start.v1';
const workerAttemptLifetimeMs = 10 * 60_000;
let retryStartup = () => window.location.reload();
let mainStarted = false;
let workerStarted = false;
let workerFailed = false;
let startupLimitMs = 0;
let startupTimeout;
const uiText = (key, fallback, ...args) =>
    globalThis.lumiLocalization?.text(key, fallback, ...args) ?? fallback;

function useCopyFreeRenderer() {
    const destination = new URL(location.href);
    const invitation = takeWebInvitation();
    if (invitation)
        destination.hash = `lumi-pair=${invitation}`;
    destination.pathname = '/app/';
    destination.searchParams.set('renderer', 'copy-free');
    destination.searchParams.delete('lumi-refresh');
    window.location.replace(destination.href);
}

async function selectRenderWorker() {
    if (search.get('renderer') === 'copy-free' || workerFrameMode !== null)
        return;
    if (legacyWorkerPage)
        return beginWorkerStart(hostAssets);

    try {
        const response = await fetch(new URL('render-worker-entry.json', hostAssets), {
            mode: 'same-origin', redirect: 'error', signal: AbortSignal.timeout(2500)
        });
        if (response.status === 404)
            return; // Desktop packages without a worker payload still support the ordinary app.
        if (!response.ok)
            throw new Error(`Could not locate the render worker (HTTP ${response.status}).`);
        const { entry } = await response.json();
        if (typeof entry !== 'string' || !workerEntry.test(entry))
            throw new Error('Invalid render worker entry.');
        return beginWorkerStart(new URL('./', new URL(entry, hostAssets)));
    } catch (error) {
        console.warn('[Lumi PWA] The render worker is unavailable; using copy-free rendering.', error);
    }
}

// A browser process killed while starting the runtime cannot call our error handler. Record
// only the worker revision and time, never the document URL (it can carry an invitation).
function beginWorkerStart(assets) {
    const now = Date.now();
    const attempt = assets.pathname + now;
    try {
        const storage = window.localStorage;
        const previous = storage.getItem(workerAttemptKey);
        const age = previous?.startsWith(assets.pathname) ? now - Number(previous.slice(assets.pathname.length)) : NaN;
        if (age >= 0 && age < workerAttemptLifetimeMs) {
            console.warn('[Lumi PWA] The previous worker did not present a frame; using copy-free rendering.');
            return;
        }
        storage.setItem(workerAttemptKey, attempt);
        const clear = () => {
            window.removeEventListener('pagehide', clear);
            try {
                if (!workerFailed && !isRuntimeStopped() && storage.getItem(workerAttemptKey) === attempt)
                    storage.removeItem(workerAttemptKey);
            } catch (error) {
                console.warn('[Lumi PWA] Could not clear worker startup state.', error);
            }
        };
        window.addEventListener('pagehide', clear);
        return { assets, confirm: clear };
    } catch (error) {
        console.warn('[Lumi PWA] Cannot guard worker startup; using copy-free rendering.', error);
    }
}

function watchWorkerStartup(timeout = 30_000) {
    startupLimitMs = timeout;
    resetWorkerDeadline();
}

function resetWorkerDeadline() {
    // A frozen tab can deliver an overdue timeout only after it becomes visible again.
    clearTimeout(startupTimeout);
    if (document.hidden || workerStarted || workerFailed || isRuntimeStopped())
        return;
    startupTimeout = setTimeout(() => {
        if (!document.hidden)
            reportWorkerFailure(new Error('Render worker startup timed out.'));
    }, startupLimitMs);
}

function reportWorkerFailure(error, { contextLost = false } = {}) {
    if (workerFailed || isRuntimeStopped())
        return;
    workerFailed = true;
    console.error('[Lumi PWA] Render worker failed.', error);
    retryStartup = useCopyFreeRenderer;
    if (workerStarted) {
        if (!contextLost) {
            showRuntimeRecovery();
            return;
        }
        recoverFromGraphicsLoss({
            canFallbackToCopyFree: true,
            onReload: () => window.location.reload(),
            onFallback: useCopyFreeRenderer,
            message: uiText('WebContextLost', 'Your browser stopped displaying Lumi. Reload to reconnect.')
        });
    } else {
        useCopyFreeRenderer();
    }
}

document.getElementById('startup-retry').addEventListener('click', () => retryStartup());

function runtimeFailed(error) {
    // Only a failed worker bootstrap can be retried automatically, not a managed operation.
    if (startupLimitMs && !mainStarted)
        reportWorkerFailure(error);
    else
        showRuntimeRecovery();
}

function observeRuntimeFailure(error) {
    // The single-threaded runtime can reject with Emscripten's ExitStatus without calling onExit.
    if ((typeof WebAssembly !== 'undefined' && error instanceof WebAssembly.RuntimeError)
        || (error?.name === 'ExitStatus' && Number.isInteger(error.status))) {
        if (error.status !== 0)
            runtimeFailed(error);
        return true;
    }
    return false;
}

const showFatalError = error => {
    console.error(error);
    if (observeRuntimeFailure(error))
        return;
    const splash = document.querySelector('.lumi-splash');
    if (isRuntimeStopped() || !splash || splash.classList.contains('splash-close'))
        return;
    const message = String(error?.message || error);
    const status = splash.querySelector('span');
    status.removeAttribute('data-lumi-string');
    const show = () => status.textContent = !navigator.onLine
            ? uiText('WebOffline', 'You are offline. Connect to the internet and try again.')
            : uiText('WebStartFailed', `Lumi could not start: ${message}`, message);
    show();
    void globalThis.lumiLocalization?.ready.then(show);
    document.getElementById('startup-retry').hidden = false;
};

window.addEventListener('error', event => showFatalError(event.error || event.message));
window.addEventListener('unhandledrejection', event => showFatalError(event.reason));

const notify = callback => (...args) => {
    if (isRuntimeStopped())
        return;
    try {
        const result = callback(...args);
        if (typeof result?.then === 'function')
            void result.catch(error => {
                console.error('[Lumi PWA] Browser event failed.', error);
                observeRuntimeFailure(error);
            });
        return result;
    } catch (error) {
        observeRuntimeFailure(error);
        throw error;
    }
};

async function start() {
    // Remove the invitation from history immediately, before downloading the runtime.
    const invitation = /^#lumi-pair=([0-9a-f]{64})$/i.exec(location.hash)?.[1];
    if (invitation) {
        setWebInvitation(invitation);
        history.replaceState(history.state, '', location.pathname + location.search);
    }

    if (location.protocol === 'http:' && !window.isSecureContext && globalThis.crypto?.subtle === undefined) {
        const { installHttpDigest } = await import('./httpDigest.js');
        installHttpDigest(globalThis.crypto);
    }

    const {
        configureAppBack,
        configureAppLifecycle,
        configureAppUpdates,
        configureNotificationClicks,
        configureWebAppInstallation,
        checkAppUpdate,
        isAndroidDevice,
        listenForNotificationClicks,
        openRecoveryChatList,
        prepareAppCache,
        registerAppCache,
        reloadWebApp,
        retryAfterCrash,
        supportsRenderWorker,
        tryApplyAppUpdate
    } = await import('./pwaHost.js');
    retryStartup = reloadWebApp;
    const workerSelection = supportsRenderWorker() ? selectRenderWorker() : undefined;
    const firstCache = navigator.serviceWorker && !navigator.serviceWorker.controller
        ? registerAppCache()
        : undefined;

    const worker = await workerSelection;
    if (legacyWorkerPage && !worker) {
        useCopyFreeRenderer();
        return;
    }
    const runtimeAssets = worker?.assets ?? hostAssets;
    const retryWithCopyFree = () => !!worker && (!workerStarted || workerFailed);
    listenForNotificationClicks(isRuntimeStopped, retryWithCopyFree);
    configureBrowserRecovery(() => {
        if (isRuntimeStopped())
            retryAfterCrash(retryWithCopyFree(), worker && !workerStarted ? takeWebInvitation() : null);
        else
            retryStartup();
    }, { onAutoReload: () => window.location.reload() });
    document.getElementById('lumi-recovery-home').addEventListener('click', () => openRecoveryChatList(retryWithCopyFree()));
    if (worker && firstCache && !navigator.serviceWorker.controller) {
        // Let a genuinely first install intercept the large runtime downloads, but do not stall
        // a bypass-SW reload (such as a foldable Phone<->Tablet UA switch) when an active worker
        // is already registered.
        await new Promise(resolve => {
            const timer = setTimeout(resolve, 3000);
            void firstCache.then(registration =>
                registration && !registration.active ? navigator.serviceWorker.ready : undefined)
                .catch(error => console.warn('[Lumi PWA] Could not prepare the offline cache.', error))
                .finally(() => { clearTimeout(timer); resolve(); });
        });
    }

    const splash = document.querySelector('.lumi-splash');
    document.documentElement.dataset.lumiRenderBoot = 'true';
    if (worker) {
        window.addEventListener('lumi-render-worker-error', event => reportWorkerFailure(event.detail));
        window.addEventListener('lumi-render-worker-context-lost', () =>
            reportWorkerFailure(new Error('WebGL context lost.'), { contextLost: true }));
        document.addEventListener('visibilitychange', resetWorkerDeadline);
        retryStartup = useCopyFreeRenderer;
        watchWorkerStartup(6 * 60_000);
    }
    const canvas = worker ? new Promise(resolve => {
        window.addEventListener('lumi-render-worker-canvas', event => resolve(event.detail), { once: true });
    }) : undefined;
    const runtimeModule = import(new URL('_framework/dotnet.js', runtimeAssets));
    const rendererModule = worker ? import(new URL('renderWorkerRuntime.js', runtimeAssets)) : null;
    let [{ dotnet }, renderer] = await Promise.all([runtimeModule, rendererModule]);
    let verifyRuntime;
    if (renderer) {
        verifyRuntime = renderer.verifyRenderWorkerRuntime;
        dotnet = renderer.configureRenderWorker(dotnet, watchWorkerStartup);
    }

    const runtime = await dotnet
        .withModuleConfig({
            onAbort: runtimeFailed,
            onExit: code => { if (code !== 0) runtimeFailed(new Error(`Runtime exited with ${code}.`)); }
        })
        .withDiagnosticTracing(false)
        .withApplicationCulture(globalThis.lumiLocalization?.language ?? 'en')
        // Standalone WASM otherwise leaves the UI's satellite resource assemblies unloaded.
        .withConfig({ loadAllSatelliteResources: true })
        // A larger young generation collects ~3x less often while scrolling and switching chats;
        // each collection is a main-thread pause that would otherwise drop frames.
        .withEnvironmentVariable('MONO_GC_PARAMS', 'nursery-size=16m')
        .withApplicationArgumentsFromQuery()
        .create();
    if (workerFailed || isRuntimeStopped())
        return;
    if (worker) {
        watchWorkerStartup();
        verifyRuntime(runtime);
    }
    const config = runtime.getConfig();
    const exports = await runtime.getAssemblyExports(config.mainAssemblyName);
    const interop = exports.Lumi.Mobile.Browser.BrowserInterop;
    if (await globalThis.lumiGatewayLaunch?.() === 'navigating')
        return;

    // Avalonia's storage module resolves managed exports when it loads, so the runtime must exist.
    try {
        configureFilePickerCancellation(await import(new URL('_content/Avalonia.Browser/storage.js', runtimeAssets)));
    } catch (error) {
        console.warn('[Lumi PWA] The attachment picker could not be prepared.', error);
    }

    if (!worker && (workerFrameMode === '1' || workerFrameMode === 'clock' ||
        (workerFrameMode !== '0' && isAndroidDevice() && /Chrome\//.test(navigator.userAgent)))) {
        try {
            const { installWorkerFrames } = await import('./workerFrames.js');
            installWorkerFrames({
                threaded: globalThis.getDotnetRuntime(0).runtimeBuildInfo.wasmEnableThreads,
                showStatus: workerFrameMode === '1',
                presentBitmaps: workerFrameMode === '1'
            });
        } catch (error) {
            console.warn('[Lumi PWA] Worker renderer could not be loaded; using normal rendering.', error);
        }
    }

    configureNativeTextInputs(
        notify(interop.SetNativeTextInputText),
        notify(worker ? interop.HandleNativeTextInputKeyAsync : interop.HandleNativeTextInputKey),
        notify(interop.SetNativeTextInputFocus),
        notify(interop.SetNativeCompletionEligibility),
        tryApplyAppUpdate,
        notify(interop.PasteNativeImages));
    configureMediaPreviews(notify(interop.MediaPreviewFailed));
    configureDocumentPreviews(notify(interop.DocumentPreviewEvent));
    configureMicrophone(notify(interop.MicrophoneAudio));

    if (workerFailed || isRuntimeStopped())
        return;
    mainStarted = true;
    try {
        const exitCode = await runtime.runMain(config.mainAssemblyName, [location.href, runtimeAssets.pathname]);
        if (exitCode) {
            console.error('[Lumi PWA] The app exited with code', exitCode);
            showRuntimeRecovery();
            return;
        }
    } catch (error) {
        console.error('[Lumi PWA] The app entry point failed.', error);
        showRuntimeRecovery();
        return;
    }
    if (workerFailed || isRuntimeStopped())
        return;
    if (worker && await canvas !== 'webgl2')
        throw new Error('The render worker requires WebGL 2.');
    if (workerFailed || isRuntimeStopped())
        return;

    // Only an explicitly instrumented fixture build exports this control channel.
    if (search.get('smoothness') === '1') {
        const benchmark = exports.Lumi.Mobile.Browser.BrowserSmoothness;
        if (!benchmark)
            throw new Error('The mobile smoothness harness was not compiled into this build.');
        globalThis.lumiSmoothness = {
            command: async request => JSON.parse(await benchmark.Command(JSON.stringify(request)))
        };
        for (const name of ['pointerdown', 'pointerup'])
            window.addEventListener(name, event => {
                if (event.isTrusted && event.pointerType === 'touch') {
                    const box = document.getElementById('out').getBoundingClientRect();
                    void notify(benchmark.ObserveTouch)(event.clientX - box.left, event.clientY - box.top,
                        name === 'pointerdown', event.timeStamp);
                }
            }, { capture: true, passive: true });
        window.addEventListener('keydown', event => {
            if (event.isTrusted)
                void notify(benchmark.ObserveKey)(event.timeStamp);
        }, { capture: true, passive: true });
    }

    configureAppLifecycle(notify(interop.SetApplicationActive));
    configureAppBack(notify(interop.RequestAppBack));
    const nativeInputIsSettled = () => !workerFailed && !isRuntimeStopped() && !hasPendingNativeInput();
    const canApplyAppUpdate = notify(interop.CanApplyAppUpdate);
    configureAppUpdates(
        async () => nativeInputIsSettled() && await canApplyAppUpdate() === true && nativeInputIsSettled(),
        notify(interop.SetAppUpdateState));
    configureNotificationClicks(notify(interop.OpenChatFromNotification), notify(interop.SendFromNotification));
    configureWebAppInstallation(notify(interop.WebAppInstallationChanged));

    // Reconnect as soon as the network returns instead of waiting out a retry pause.
    const setNetworkAvailable = notify(interop.SetNetworkAvailable);
    window.addEventListener('online', () => setNetworkAvailable(true));
    window.addEventListener('offline', () => setNetworkAvailable(false));
    if (!navigator.onLine)
        setNetworkAvailable(false);

    configureViewportInsets(notify(interop.SetViewportInsets));
    // The DOM can paint many frames while the UI worker is still laying out its first one.
    // Keep the splash and native input mutually exclusive, on both renderers.
    if (worker) {
        watchWorkerStartup();
        await interop.WaitForFirstFrame();
        if (workerFailed || isRuntimeStopped())
            return;
        worker.confirm();
        workerStarted = true;
        retryStartup = reloadWebApp;
    } else if (!document.hidden) {
        let timeout;
        try {
            await Promise.race([
                interop.WaitForFirstFrame(),
                new Promise(resolve => {
                    timeout = setTimeout(() => {
                        console.warn('[Lumi PWA] No frame confirmation; revealing the running app.');
                        resolve();
                    }, 5000);
                })
            ]);
        } finally {
            clearTimeout(timeout);
        }
    }
    if (workerFailed || isRuntimeStopped())
        return;
    splash.classList.add('splash-close');
    delete document.documentElement.dataset.lumiRenderBoot;

    // Install updates after startup, not alongside the runtime the user is waiting for.
    prepareAppCache(!!worker);
    void checkAppUpdate();
}

try {
    await start();
} catch (error) {
    if (startupLimitMs)
        reportWorkerFailure(error);
    else
        showFatalError(error);
} finally {
    document.removeEventListener('visibilitychange', resetWorkerDeadline);
    clearTimeout(startupTimeout);
}
