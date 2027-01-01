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
    showRuntimeRecovery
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
const isAndroid = /Android/.test(navigator.userAgent)
    || navigator.userAgentData?.platform === 'Android'
    || (/Linux/.test(navigator.userAgent) && navigator.maxTouchPoints > 0
        && window.matchMedia?.('(pointer: coarse)').matches === true);
const androidChromium = isAndroid && /Chrome\//.test(navigator.userAgent);
let retryStartup = () => window.location.reload();
let workerStarted = false;
let workerFailed = false;
let startupTimeout;
const uiText = (key, fallback, ...args) =>
    globalThis.lumiLocalization?.text(key, fallback, ...args) ?? fallback;

function useCopyFreeRenderer() {
    const destination = new URL(location.href);
    destination.pathname = '/app/';
    destination.searchParams.set('renderer', 'copy-free');
    destination.searchParams.delete('lumi-refresh');
    window.location.replace(destination.href);
}

async function selectWorkerAssets() {
    if (legacyWorkerPage)
        return hostAssets;
    if (search.get('renderer') === 'copy-free' || workerFrameMode !== null ||
        !androidChromium || !window.crossOriginIsolated ||
        typeof Worker !== 'function' || typeof OffscreenCanvas !== 'function' ||
        typeof HTMLCanvasElement.prototype.transferControlToOffscreen !== 'function')
        return;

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
        return new URL('./', new URL(entry, hostAssets));
    } catch (error) {
        console.warn('[Lumi PWA] The render worker is unavailable; using copy-free rendering.', error);
    }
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

function observeRuntimeFailure(error) {
    // The single-threaded runtime can reject with Emscripten's ExitStatus without calling onExit.
    if ((typeof WebAssembly !== 'undefined' && error instanceof WebAssembly.RuntimeError)
        || (error?.name === 'ExitStatus' && Number.isInteger(error.status))) {
        if (error.status !== 0)
            showRuntimeRecovery();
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
    // Keep the invitation only for this launch, even while the WebAssembly runtime downloads.
    const invitedEntry = /^#lumi-pair=[0-9a-f]{64}$/i.test(location.hash) ? location.href : null;
    if (invitedEntry)
        history.replaceState(history.state, '', location.pathname + location.search);

    if (location.protocol === 'http:' && !window.isSecureContext && globalThis.crypto?.subtle === undefined) {
        const { installHttpDigest } = await import('./httpDigest.js');
        installHttpDigest(globalThis.crypto);
    }

    const workerSelection = selectWorkerAssets();
    const {
        configureAppBack,
        configureAppLifecycle,
        configureAppUpdates,
        configureNotificationClicks,
        configureWebAppInstallation,
        checkAppUpdate,
        listenForNotificationClicks,
        openRecoveryChatList,
        prepareAppCache,
        registerAppCache,
        reloadWebApp,
        retryAfterCrash,
        tryApplyAppUpdate
    } = await import('./pwaHost.js');
    retryStartup = reloadWebApp;
    const firstCache = navigator.serviceWorker && !navigator.serviceWorker.controller
        ? registerAppCache()
        : undefined;

    const workerAssets = await workerSelection;
    const runtimeAssets = workerAssets ?? hostAssets;
    const retryWithCopyFree = () => !!workerAssets && (!workerStarted || workerFailed);
    listenForNotificationClicks(isRuntimeStopped, retryWithCopyFree);
    configureBrowserRecovery(() => isRuntimeStopped() ? retryAfterCrash(retryWithCopyFree()) : retryStartup(),
        { onAutoReload: () => window.location.reload() });
    document.getElementById('lumi-recovery-home').addEventListener('click', () => openRecoveryChatList(retryWithCopyFree()));
    if (workerAssets && firstCache && !navigator.serviceWorker.controller) {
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
    if (workerAssets) {
        window.addEventListener('lumi-render-worker-error', event => reportWorkerFailure(event.detail));
        window.addEventListener('lumi-render-worker-context-lost', () =>
            reportWorkerFailure(new Error('WebGL context lost.'), { contextLost: true }));
        retryStartup = useCopyFreeRenderer;
        startupTimeout = setTimeout(() => reportWorkerFailure(new Error('Worker download timed out.')), 6 * 60_000);
    }
    const canvas = workerAssets ? new Promise(resolve => {
        window.addEventListener('lumi-render-worker-canvas', event => resolve(event.detail), { once: true });
    }) : undefined;
    const runtimeModule = import(new URL('_framework/dotnet.js', runtimeAssets));
    const rendererModule = workerAssets ? import(new URL('renderWorkerRuntime.js', runtimeAssets)) : null;
    let [{ dotnet }, renderer] = await Promise.all([runtimeModule, rendererModule]);
    let verifyRuntime;
    if (renderer) {
        verifyRuntime = renderer.verifyRenderWorkerRuntime;
        dotnet = renderer.configureRenderWorker(dotnet);
    }

    const runtime = await dotnet
        .withModuleConfig({
            onAbort: showRuntimeRecovery,
            onExit: code => { if (code !== 0) showRuntimeRecovery(); }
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
    if (workerAssets) {
        clearTimeout(startupTimeout);
        startupTimeout = setTimeout(() => reportWorkerFailure(new Error('Render worker startup timed out.')), 30000);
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

    if (!workerAssets && (workerFrameMode === '1' || workerFrameMode === 'clock' ||
        (workerFrameMode !== '0' && androidChromium))) {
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
        notify(workerAssets ? interop.HandleNativeTextInputKeyAsync : interop.HandleNativeTextInputKey),
        notify(interop.SetNativeTextInputFocus),
        notify(interop.SetNativeCompletionEligibility),
        tryApplyAppUpdate,
        notify(interop.PasteNativeImages));
    configureMediaPreviews(notify(interop.MediaPreviewFailed));
    configureDocumentPreviews(notify(interop.DocumentPreviewEvent));
    configureMicrophone(notify(interop.MicrophoneAudio));

    try {
        const exitCode = await runtime.runMain(config.mainAssemblyName, [invitedEntry ?? location.href, runtimeAssets.pathname]);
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
    if (workerAssets && await canvas !== 'webgl2')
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
    if (workerAssets && !workerFailed) {
        clearTimeout(startupTimeout);
        workerStarted = true;
        retryStartup = reloadWebApp;
    }
    // The DOM can paint many frames while the UI worker is still laying out its first one.
    // Keep the splash and native input mutually exclusive, on both renderers.
    if (!document.hidden) {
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
    prepareAppCache(!!workerAssets);
    void checkAppUpdate();
}

try {
    await start();
} catch (error) {
    if (startupTimeout !== undefined)
        reportWorkerFailure(error);
    else
        showFatalError(error);
} finally {
    if (startupTimeout !== undefined)
        clearTimeout(startupTimeout);
}
