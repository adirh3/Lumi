const safeAreaProbe = document.createElement('div');
const uiText = (key, fallback) => globalThis.lumiLocalization?.text(key, fallback) ?? fallback;
const isIPhone = /iPhone|iPod/.test(navigator.userAgent ?? '');
safeAreaProbe.className = 'safe-area-probe';
document.documentElement.appendChild(safeAreaProbe);

if (navigator.standalone === true)
    document.documentElement.dataset.lumiStandalone = 'true';

let browserRecoveryActive = false;
let runtimeStopped = false;
let pendingGraphicsRecovery = false;
const graphicsRecoveryKey = 'lumi.pwa.graphics-recovery.v1';
const graphicsRecoveryWindowMs = 20_000;

function readGraphicsRecoveryCount() {
    try {
        const storage = globalThis.sessionStorage;
        if (!storage)
            return null;
        const raw = storage.getItem(graphicsRecoveryKey);
        if (!raw)
            return 0;
        const parsed = JSON.parse(raw);
        if (!parsed || typeof parsed.at !== 'number' || Date.now() - parsed.at > graphicsRecoveryWindowMs)
            return 0;
        return Number(parsed.count) || 0;
    } catch {
        return null;
    }
}

function writeGraphicsRecoveryCount(count) {
    try {
        globalThis.sessionStorage?.setItem(graphicsRecoveryKey, JSON.stringify({ at: Date.now(), count }));
        return true;
    } catch {
        return false;
    }
}

function showReconnectingSplash() {
    for (const input of nativeTextInputs.values()) {
        input.blur();
        input.disabled = true;
    }
    activeNativeTextInputId = undefined;
    if (document.documentElement?.dataset)
        document.documentElement.dataset.lumiRenderBoot = 'true';
    const splash = document.querySelector?.('.lumi-splash');
    if (splash) {
        splash.classList?.remove('splash-close');
        const status = splash.querySelector?.('span');
        if (status)
            status.textContent = uiText('WebOpening', 'Opening Lumi...');
    }
}

export function showBrowserRecovery(message) {
    browserRecoveryActive = true;
    pendingGraphicsRecovery = false;
    for (const input of nativeTextInputs.values()) {
        input.blur();
        input.disabled = true;
    }
    activeNativeTextInputId = undefined;
    document.getElementById('lumi-recovery-message').textContent = message;
    const recovery = document.getElementById('lumi-recovery');
    recovery.hidden = false;
    if (!recovery.open)
        recovery.showModal();
    document.getElementById(runtimeStopped ? 'lumi-recovery-home' : 'lumi-reload').focus();
}

export function isRuntimeStopped() { return runtimeStopped; }

// The runtime can report one abort through several paths. Never restart a failing chat on its own.
export function showRuntimeRecovery() {
    if (runtimeStopped)
        return;
    runtimeStopped = true;
    document.getElementById('lumi-recovery-home').hidden = false;
    document.getElementById('lumi-recovery-message').setAttribute('data-lumi-string', 'WebRuntimeStopped');
    showBrowserRecovery(uiText('WebRuntimeStopped',
        'Lumi stopped unexpectedly. Go back to your chats without reopening this screen, or reload to try it again.'));
}

export function recoverFromGraphicsLoss({
    canFallbackToCopyFree = false,
    onReload,
    onFallback,
    message
} = {}) {
    if (browserRecoveryActive || pendingGraphicsRecovery)
        return;

    const recoveryMessage = message || uiText('WebContextLost', 'Your browser stopped displaying Lumi. Reload to reconnect.');
    const execute = () => {
        pendingGraphicsRecovery = false;
        const count = readGraphicsRecoveryCount();
        if (count === null) {
            showBrowserRecovery(recoveryMessage);
            return;
        }
        if (count === 0 && onReload && writeGraphicsRecoveryCount(1)) {
            showReconnectingSplash();
            onReload();
            return;
        }
        if (canFallbackToCopyFree && count <= 1 && onFallback && writeGraphicsRecoveryCount(2)) {
            showReconnectingSplash();
            onFallback();
            return;
        }
        showBrowserRecovery(recoveryMessage);
    };

    if (document.hidden) {
        pendingGraphicsRecovery = true;
        showReconnectingSplash();
        const resume = () => {
            if (document.hidden || !pendingGraphicsRecovery)
                return;
            document.removeEventListener?.('visibilitychange', resume);
            globalThis.removeEventListener?.('pageshow', resume);
            execute();
        };
        document.addEventListener?.('visibilitychange', resume);
        globalThis.addEventListener?.('pageshow', resume);
        return;
    }

    execute();
}

export function configureBrowserRecovery(
    reload = () => globalThis.location.reload(),
    { onAutoReload } = {}) {
    document.getElementById('lumi-reload').addEventListener('click', reload);
    document.getElementById('lumi-recovery').addEventListener('cancel', event => event.preventDefault());
    // Context-loss events do not bubble. Listen on the host before Avalonia creates its canvas.
    document.getElementById('out').addEventListener('webglcontextlost', event => {
        if (event.target.tagName !== 'CANVAS'
            || !event.target.classList.contains('avalonia-canvas'))
            return;

        console.error('[Lumi] The browser graphics context was lost.');
        recoverFromGraphicsLoss({
            onReload: onAutoReload ?? reload,
            message: uiText('WebContextLost', 'Your browser stopped displaying Lumi. Reload to reconnect.')
        });
    }, true);
}

export function getOrigin() {
    return globalThis.location.origin;
}

// The pairing exchange and a startup fallback compete for the same one-use ticket.
// Keep it in this document only; whichever takes it first leaves nothing to replay.
let webInvitation;
export function setWebInvitation(ticket) {
    webInvitation = ticket;
}

export function takeWebInvitation() {
    const ticket = webInvitation;
    webInvitation = undefined;
    return ticket ?? null;
}

export function openComputerWebApp(origin) {
    // Start a new document. Never carry a pairing fragment, chat, notification or renderer choice.
    try {
        const url = new URL(origin);
        if (url.origin !== origin || !['http:', 'https:'].includes(url.protocol)
            || origin === getOrigin() || hasPendingNativeInput())
            return false;
        url.pathname = '/app/';
        globalThis.location.assign(url.href);
        return true;
    } catch (error) {
        console.warn('[Lumi PWA] Could not open the selected computer.', error.name);
        return false;
    }
}

export function getLanguage() {
    return globalThis.lumiLocalization?.language ?? 'en';
}

/**
 * What the PC lists this browser as, such as "Samsung Internet (Android)", so phones and browsers
 * paired side by side can be told apart. Empty when the browser can't be recognized.
 */
export function getDeviceName() {
    const navigator = globalThis.navigator ?? {};
    const agent = navigator.userAgent ?? '';
    const browser = /SamsungBrowser\//.test(agent) ? 'Samsung Internet'
        : /\bEdg(?:A|iOS)?\//.test(agent) ? 'Edge'
        : /\b(?:Firefox|FxiOS)\//.test(agent) ? 'Firefox'
        : /\b(?:OPR|OPT)\//.test(agent) ? 'Opera'
        : /\b(?:Chrome|CriOS)\//.test(agent) ? 'Chrome'
        : /\bVersion\/[\d.]+.*Safari\//.test(agent) ? 'Safari'
        : '';
    const system = /Android/.test(agent) ? 'Android'
        : /iPhone|iPod/.test(agent) ? 'iPhone'
        : /iPad/.test(agent) || navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1 ? 'iPad'
        : /Windows/.test(agent) ? 'Windows'
        : /Macintosh|Mac OS X/.test(agent) ? 'Mac'
        : /CrOS/.test(agent) ? 'ChromeOS'
        : /Linux/.test(agent) ? 'Linux'
        : '';
    return browser && system ? `${browser} (${system})` : browser || system;
}

export function getStorageItem(key) {
    try {
        const value = globalThis.localStorage.getItem(key);
        if (key === connectionStorageKey)
            knownToKeepChats = keepsChats(JSON.parse(value));
        return value;
    } catch {
        return null;
    }
}

const connectionStorageKey = 'lumi.mobile.connection.v1';
const resumeStorageKey = 'lumi.mobile.resume.v1';
const phoneCopyScopeKey = 'lumi.mobile.phone-copy.v1';

function savedConnection() {
    try {
        return JSON.parse(localStorage.getItem(connectionStorageKey));
    } catch (error) {
        if (!(error instanceof SyntaxError))
            throw error;
    }
}

export function savedPairingToken() {
    return savedConnection()?.token;
}

const keepsChats = connection => connection?.keepsChats === true;

// Whether chats are kept, as this page last read or saved it. Another tab may have changed it since.
let knownToKeepChats = false;

export function saveMobileConnection(value) {
    try {
        const saved = savedConnection();
        const next = JSON.parse(value);
        const previous = saved?.token;
        const changed = previous !== next.token;
        const keeps = keepsChats(next);
        if (changed) {
            localStorage.removeItem(resumeStorageKey);
            // Whatever tab still shows the former PC stops storing its chats from here on. The empty mark stays until
            // they are removed (phoneCopyStore.js).
            if (localStorage.getItem(phoneCopyScopeKey) !== null)
                localStorage.setItem(phoneCopyScopeKey, '');
        } else if (keeps === knownToKeepChats) {
            // A page saves every setting at once. One that didn't change this keeps what another tab chose.
            next.keepsChats = keepsChats(saved);
        }
        knownToKeepChats = keeps;
        localStorage.setItem(connectionStorageKey, JSON.stringify(next));
        if (changed && previous && isPrivateDevTunnel())
            void import('/app/tunnelReconnect.js').then(module => module.forgetPairing(previous))
                .catch(error => console.warn('[Lumi PWA] Could not discard the former tunnel credential.', error.name));
    } catch (error) {
        console.warn('[Lumi PWA] Could not save the browser connection settings.', error);
    }
}

export function isPrivateDevTunnel() {
    return globalThis.location?.protocol === 'https:' && globalThis.location.hostname.endsWith('.devtunnels.ms');
}

export async function rememberTunnelPairing() {
    if (isPrivateDevTunnel()) {
        try {
            const module = await import('/app/tunnelReconnect.js');
            await module.maintainTunnelAccess();
        } catch (error) {
            console.warn('[Lumi PWA] Pairing is saved but tunnel reconnect is not available.', error.name);
        }
    }
}

export async function restoreTunnelSessionState() {
    if (!isPrivateDevTunnel())
        return 'sign-in';
    try {
        const module = await import('/app/tunnelReconnect.js');
        return await module.restoreTunnelSession();
    } catch (error) {
        console.warn('[Lumi PWA] Could not restore the tunnel session.', error.name);
        return 'unavailable';
    }
}

export function loadMobileResume(token, pairing) {
    try {
        if (!token || savedPairingToken() !== token)
            return null;
        const resume = JSON.parse(localStorage.getItem(resumeStorageKey));
        return resume?.pairing === pairing ? resume.value : null;
    } catch (error) {
        console.warn('[Lumi PWA] Could not read the previous screen and draft.', error.name);
        return null;
    }
}

export function saveMobileResume(token, pairing, value) {
    try {
        if (!token || savedPairingToken() !== token)
            return false;
        // Check the owner on read too: another tab can re-pair between the check and this write.
        localStorage.setItem(resumeStorageKey, JSON.stringify({ pairing, value }));
        return true;
    } catch (error) {
        console.warn('[Lumi PWA] Could not keep the current screen and draft.', error.name);
        return false;
    }
}

export function createObjectUrl(bytes, contentType) {
    return URL.createObjectURL(new Blob([bytes], {
        type: contentType || 'application/octet-stream'
    }));
}

export function revokeObjectUrl(url) {
    if (url?.startsWith('blob:'))
        URL.revokeObjectURL(url);
}

export function createHtmlPreview(bytes, fileName) {
    const frame = document.createElement('iframe');
    // Scripts can make the artifact interactive, but must never read Lumi's origin or pairing token.
    frame.setAttribute('sandbox', 'allow-scripts allow-downloads');
    frame.referrerPolicy = 'no-referrer';
    frame.title = fileName;
    frame.style.border = '0';
    frame.style.background = 'white';
    frame.style.width = '100%';
    frame.style.height = '100%';
    // Blob/srcdoc documents inherit the app's CSP, which intentionally forbids inline scripts.
    // The isolated static shell has its own policy; no file URL or authentication token leaves Lumi.
    frame.addEventListener('load', () => {
        if (frame.isConnected)
            frame.contentWindow.postMessage(bytes, '*');
    }, { once: true });
    frame.src = '/app/html-preview.html';
    return frame;
}

export function destroyHtmlPreview(frame) {
    frame.remove();
    frame.src = 'about:blank';
}

// Avalonia captures pointers that bubble to its container. That takes a click away
// from a sheet tab or presses the app beneath a player at the player's coordinates.
// Keep Escape and app shortcuts, including the matching modifier key releases.
function keepPreviewInput(element) {
    const stop = event => event.stopPropagation();
    for (const type of ['pointerdown', 'pointermove', 'pointerup', 'pointercancel', 'wheel'])
        element.addEventListener(type, stop);
    const keepKey = event => {
        if (!['Escape', 'Control', 'Meta'].includes(event.key) && !event.ctrlKey && !event.metaKey)
            event.stopPropagation();
    };
    element.addEventListener('keydown', keepKey);
    element.addEventListener('keyup', keepKey);
}

let documentEvent;
export function configureDocumentPreviews(notify) {
    documentEvent = notify;
}

export function createDocumentPreview(id, bytes, format, title, position) {
    const host = document.createElement('div');
    host.setAttribute('aria-label', title);
    keepPreviewInput(host);
    const surface = document.createElement('div');
    host.appendChild(surface);
    import('/app/documents/viewer.mjs').then(({ mount }) => {
        if (!host.closed)
            host.viewer = mount(surface, format, bytes.buffer, (kind, value) => documentEvent(id, kind, value), position);
    }).catch(error => {
        console.warn('[Preview] Document viewer unavailable', error.name);
        if (!host.closed) documentEvent(id, 'failed', '');
    });
    return host;
}

export function documentPreviewAction(host, action) {
    if (action === 'read') host.viewer?.read();
    else host.viewer?.zoom(Number(action));
}

export function destroyDocumentPreview(host) {
    host.closed = true;
    host.viewer?.destroy();
    host.viewer = null;
    host.remove();
}

const mediaPreviews = new WeakMap();
let mediaPreviewFailed = null;

// The preview offers a file the browser can't play after all to another app instead.
export function configureMediaPreviews(onFailed) {
    mediaPreviewFailed = onFailed;
}

function mediaElementOf(type) {
    return type.startsWith('video/') ? 'video' : type.startsWith('audio/') ? 'audio' : null;
}

// QuickTime is MP4's ancestor: Chrome and Edge claim only MP4, yet play an H.264 .mov from its
// bytes. Labelled with its own type, the same file would be refused unread.
function playbackOf(media, type) {
    if (media.canPlayType(type) !== '')
        return 'typed';
    return type === 'video/quicktime' && media.canPlayType('video/mp4') !== '' ? 'untyped' : null;
}

export function canPlayMedia(fileName) {
    const type = shareTypeOf(fileName);
    const tag = mediaElementOf(type);
    try {
        return tag !== null && playbackOf(document.createElement(tag), type) !== null;
    } catch {
        return false;
    }
}

export function createMediaPreview(id, bytes, fileName) {
    const type = shareTypeOf(fileName);
    const tag = mediaElementOf(type) ?? 'video';
    const url = createObjectUrl(bytes, type);
    // Avalonia sizes this element over the pane; only the player itself takes touches.
    const host = document.createElement('div');
    host.style.pointerEvents = 'none';
    const frame = document.createElement('div');
    frame.style.width = '100%';
    frame.style.height = '100%';
    frame.style.display = 'flex';
    frame.style.alignItems = 'center';
    frame.style.justifyContent = 'center';
    const media = document.createElement(tag);
    media.controls = true;
    media.preload = 'metadata';
    // Inline on an iPhone too, rather than straight to the full-screen player.
    media.setAttribute('playsinline', '');
    media.setAttribute('aria-label', fileName);
    media.style.pointerEvents = 'auto';
    if (tag === 'video') {
        // The player takes the picture's size within the pane, so its controls sit on the picture
        // rather than at the foot of the pane.
        media.style.maxWidth = '100%';
        media.style.maxHeight = '100%';
        media.style.objectFit = 'contain';
    } else {
        media.style.width = 'min(100% - 32px, 480px)';
    }
    // A source, not media.src: some iOS releases won't play a blob assigned to src. It carries the
    // file's type unless the browser can only read it as MP4; the blob keeps it either way.
    const untyped = playbackOf(media, type) === 'untyped';
    const source = document.createElement('source');
    if (!untyped)
        source.type = type;
    source.src = url;
    const state = { url, media, source, closed: false, failed: false };
    const fail = () => {
        if (state.closed || state.failed)
            return;
        state.failed = true;
        mediaPreviewFailed?.(id);
    };
    // A format the browser can't play fails on its source; a damaged file fails on the player.
    source.addEventListener('error', fail);
    media.addEventListener('error', fail);
    // Read as MP4, a .mov whose picture the browser can't decode, such as HEVC without a decoder,
    // would play its sound over an empty frame rather than fail; offer it to another app too.
    if (untyped) {
        media.addEventListener('loadeddata', () => {
            if (media.videoWidth === 0)
                fail();
        });
    }
    keepPreviewInput(media);
    media.appendChild(source);
    frame.appendChild(media);
    host.appendChild(frame);
    mediaPreviews.set(host, state);
    return host;
}

export function destroyMediaPreview(host) {
    host.remove();
    const state = mediaPreviews.get(host);
    if (!state || state.closed)
        return;
    state.closed = true;
    mediaPreviews.delete(host);
    // Stop the sound and let the browser drop its decoded media before the file goes.
    state.media.pause();
    state.source.remove();
    state.media.load();
    URL.revokeObjectURL(state.url);
}

// Mobile browsers hand a file input that asks to `capture` an image straight to the phone's camera. Desktop
// browsers have no such handoff, and there Take photo would only be a second file picker.
export function canTakePhoto() {
    return 'capture' in HTMLInputElement.prototype;
}

let pickWithCamera = false;

// Take photo opens the same picker as Files and photos, with its input asking for the camera while this is set.
export function setPickWithCamera(value) {
    pickWithCamera = value;
}

export function configureFilePickerCancellation({ StorageProvider }) {
    const openFileDialog = StorageProvider.openFileDialog;
    StorageProvider.openFileDialog = async function (...args) {
        let input;
        const canceled = () => {
            // Avalonia's fallback waits for change only; a native cancel must finish that wait too.
            if (input.files.length === 0)
                input.dispatchEvent(new Event('change'));
        };
        const capturePicker = event => {
            const target = event.target;
            if (!input && target?.tagName === 'INPUT' && target.type === 'file') {
                input = target;
                if (pickWithCamera) {
                    // Set while its click is dispatched, before the browser reads them to choose what to open.
                    input.accept = 'image/*';
                    input.setAttribute('capture', 'environment');
                }
                input.addEventListener('cancel', canceled);
            }
        };
        document.addEventListener('click', capturePicker, true);
        try {
            const operation = openFileDialog.apply(this, args);
            document.removeEventListener('click', capturePicker, true);
            return await operation;
        } finally {
            document.removeEventListener('click', capturePicker, true);
            input?.removeEventListener('cancel', canceled);
            input?.remove();
        }
    };
}

let nativeTextInputChanged;
let nativeTextInputKeyPressed;
let nativeTextInputFocusChanged;
let nativeImagesPasted;
let nativeInputSettled;
let nativeCompletionEligibilityChanged;
let activeNativeTextInputId;
const nativeTextInputs = new Map();
const nativeEditState = new WeakMap();
const composingNativeTextInputs = new Set();
const pendingNativeEdits = new Map();

export function hasPendingNativeInput() {
    return pendingNativeEdits.size > 0 || composingNativeTextInputs.size > 0;
}

function trackNativeEdit(id, delivery) {
    if (typeof delivery?.then !== 'function')
        return;
    pendingNativeEdits.set(id, delivery);
    void delivery.then(() => {
        if (pendingNativeEdits.get(id) === delivery) {
            pendingNativeEdits.delete(id);
            nativeInputSettled?.();
        }
    }, () => {
        // The host reports the error. An undelivered edit is not safe to reload over.
    });
}

const textareaValue = value => value.replace(/\r\n?/g, '\n');

function publishNativeTextInput(id, input) {
    if (browserRecoveryActive || !nativeTextInputChanged)
        return;
    const state = nativeEditState.get(input);
    if (state.value === input.value)
        return;
    state.value = input.value;
    state.crlfText = '';
    const delivery = nativeTextInputChanged(
        id,
        input.value,
        input.selectionStart ?? input.value.length,
        ++state.revision);
    trackNativeEdit(id, delivery);
}

export function canCompleteNativePrompt(id, draft) {
    const input = nativeTextInputs.get(id);
    const value = input?.tagName === 'TEXTAREA' ? textareaValue(draft) : draft;
    return !!input && !browserRecoveryActive && document.activeElement === input
        && !composingNativeTextInputs.has(id) && input.value === value
        && input.selectionStart === value.length && input.selectionEnd === value.length;
}

function publishCompletionEligibility(id, input) {
    if (input.tagName !== 'TEXTAREA')
        return;
    const state = nativeEditState.get(input);
    const ready = canCompleteNativePrompt(id, input.value);
    if (ready !== state.completionReady) {
        state.completionReady = ready;
        nativeCompletionEligibilityChanged?.(id, ready);
    }
}

document.addEventListener('selectionchange', () => {
    const id = activeNativeTextInputId;
    const input = nativeTextInputs.get(id);
    if (input)
        publishCompletionEligibility(id, input);
});

document.addEventListener('pointerdown', event => {
    if (activeNativeTextInputId === undefined)
        return;

    const input = nativeTextInputs.get(activeNativeTextInputId);
    if (!input || event.target === input)
        return;

    // iOS can commit the final autocorrect/composition replacement only as focus leaves the
    // textarea. Publish the DOM value before Avalonia handles the button click so Send never
    // captures the previous marked-text snapshot.
    publishNativeTextInput(activeNativeTextInputId, input);
}, true);

function applyInputClip(input, x, y, width, height, clipX, clipY, clipWidth, clipHeight) {
    const top = Math.max(0, clipY - y);
    const right = Math.max(0, (x + width) - (clipX + clipWidth));
    const bottom = Math.max(0, (y + height) - (clipY + clipHeight));
    const left = Math.max(0, clipX - x);
    const clip = `inset(${top}px ${right}px ${bottom}px ${left}px)`;
    input.style.clipPath = clip;
    input.style.webkitClipPath = clip;
}

export function configureNativeTextInputs(onChanged, onKeyPressed, onFocusChanged, onCompletionEligibility, onSettled, onImagesPasted) {
    nativeTextInputChanged = onChanged;
    nativeTextInputKeyPressed = onKeyPressed;
    nativeTextInputFocusChanged = onFocusChanged;
    nativeCompletionEligibilityChanged = onCompletionEligibility;
    nativeInputSettled = onSettled;
    nativeImagesPasted = onImagesPasted;
}

export async function readPastedImage(file) {
    return { bytes: new Uint8Array(await file.arrayBuffer()) };
}

function createNativeTextInput(id, multiline, browserRevision) {
    const input = document.createElement(multiline ? 'textarea' : 'input');
    const state = { value: '', crlfText: '', revision: browserRevision, forwardEnterKey: false, completionReady: false };
    nativeEditState.set(input, state);
    input.className = 'lumi-native-text-input-overlay';
    if (!multiline)
        input.type = 'text';
    input.addEventListener('paste', event => {
        if (!state.acceptsImages || !nativeImagesPasted || browserRecoveryActive || input.disabled
            || document.activeElement !== input || !event.clipboardData)
            return;
        const { files, items } = event.clipboardData;
        const images = files?.length
            ? Array.from(files).filter(file => file.type.startsWith('image/'))
            : Array.from(items ?? []).filter(item => item.kind === 'file' && item.type.startsWith('image/'))
                .map(item => item.getAsFile()).filter(Boolean);
        // Office can include a PNG preview of editable text, such as copied spreadsheet cells.
        if (!images.length || event.clipboardData.getData('text/plain').trim())
            return;
        event.preventDefault();
        // Capture the draft before reading any bytes: Send and navigation can follow immediately.
        publishNativeTextInput(id, input);
        nativeImagesPasted(id, images);
    });
    input.addEventListener('selectionchange', () => publishCompletionEligibility(id, input));
    input.addEventListener('beforeinput', event => {
        if (event.isComposing || event.inputType === 'insertCompositionText')
            composingNativeTextInputs.add(id);
        publishCompletionEligibility(id, input);
    });
    input.addEventListener('input', event => {
        if (event.isComposing)
            composingNativeTextInputs.add(id);
        publishNativeTextInput(id, input);
        publishCompletionEligibility(id, input);
    });
    input.addEventListener('compositionstart', () => {
        composingNativeTextInputs.add(id);
        publishCompletionEligibility(id, input);
    });
    input.addEventListener('compositionend', () => {
        composingNativeTextInputs.delete(id);
        publishNativeTextInput(id, input);
        publishCompletionEligibility(id, input);
    });
    input.addEventListener('keydown', event => {
        if (browserRecoveryActive) {
            event.preventDefault();
            return;
        }
        if (event.isComposing
            || event.keyCode === 229
            || (event.key === 'Enter' && multiline && (!state.forwardEnterKey || event.shiftKey))
            || event.key !== 'Enter' && event.key !== 'Escape')
            return;
        publishNativeTextInput(id, input);
        const handled = nativeTextInputKeyPressed?.(
            id,
            event.key,
            event.ctrlKey,
            event.altKey,
            event.shiftKey,
            event.metaKey);
        if (handled === true) {
            event.preventDefault();
        } else if (typeof handled?.then === 'function') {
            // The DOM must cancel the default while the .NET UI decides whether it owns Enter.
            const { value, selectionStart, selectionEnd } = input;
            event.preventDefault();
            const delivery = handled.then(consumed => {
                if (consumed || !multiline || event.key !== 'Enter' || browserRecoveryActive
                    || document.activeElement !== input || composingNativeTextInputs.has(id))
                    return;
                const unchanged = input.value === value;
                const sameCaret = input.selectionStart === selectionStart && input.selectionEnd === selectionEnd;
                if (unchanged) {
                    input.setRangeText('\n', selectionStart, selectionEnd, sameCaret ? 'end' : 'preserve');
                } else if (input.value.startsWith(value.slice(0, selectionStart))
                    && input.value.endsWith(value.slice(selectionEnd))) {
                    // The user typed into this range while the command was in flight. Keep that
                    // input and put the newline before it, where the original Enter was pressed.
                    input.setRangeText('\n', selectionStart, selectionStart, 'preserve');
                } else {
                    return;
                }
                publishNativeTextInput(id, input);
            });
            void delivery.catch(error => console.error('[Lumi PWA] Native key handling failed.', error));
            trackNativeEdit(id, delivery);
        }
    });
    input.addEventListener('focus', () => {
        if (browserRecoveryActive)
            return;
        activeNativeTextInputId = id;
        input.classList.add('focused');
        nativeTextInputFocusChanged?.(id, true);
        publishCompletionEligibility(id, input);
    });
    input.addEventListener('blur', () => {
        composingNativeTextInputs.delete(id);
        publishNativeTextInput(id, input);
        if (activeNativeTextInputId === id)
            activeNativeTextInputId = undefined;
        input.classList.remove('focused');
        if (!browserRecoveryActive)
            nativeTextInputFocusChanged?.(id, false);
        publishCompletionEligibility(id, input);
    });
    document.body.appendChild(input);
    nativeTextInputs.set(id, input);
    return input;
}

export function showNativeTextInput(
    id,
    x,
    y,
    width,
    height,
    clipX,
    clipY,
    clipWidth,
    clipHeight,
    value,
    placeholder,
    multiline,
    maxLength,
    inputMode,
    enterKeyHint,
    sensitive,
    autoCapitalization,
    showSuggestions,
    enabled,
    fontFamily,
    fontSize,
    fontWeight,
    fontStyle,
    lineHeight,
    letterSpacing,
    paddingTop,
    paddingRight,
    paddingBottom,
    paddingLeft,
    textAlignment,
    direction,
    dark,
    browserRevision = 0,
    forwardEnterKey = false,
    drawUnfocusedText = false,
    accessibleName = '',
    acceptsImages = false) {
    if (browserRecoveryActive)
        return;
    let input = nativeTextInputs.get(id);
    if (input && (input.tagName === 'TEXTAREA') !== multiline) {
        browserRevision = Math.max(browserRevision, nativeEditState.get(input).revision);
        destroyNativeTextInput(id);
        input = undefined;
    }
    input ??= createNativeTextInput(id, multiline, browserRevision);
    nativeEditState.get(input).acceptsImages = acceptsImages;

    input.style.display = 'block';
    input.style.left = `${x}px`;
    input.style.top = `${y}px`;
    input.style.width = `${width}px`;
    input.style.height = `${height}px`;
    applyInputClip(
        input,
        x,
        y,
        width,
        height,
        clipX,
        clipY,
        clipWidth,
        clipHeight);
    input.placeholder = placeholder || '';
    input.inputMode = inputMode || 'text';
    input.enterKeyHint = enterKeyHint || 'enter';
    input.maxLength = maxLength > 0 ? maxLength : 524288;
    input.autocomplete = sensitive ? 'off' : inputMode === 'search' ? 'off' : 'on';
    input.autocapitalize = autoCapitalization ? 'sentences' : 'none';
    input.spellcheck = !!showSuggestions;
    input.disabled = !enabled;
    input.style.fontFamily = `"${fontFamily}", system-ui, -apple-system, BlinkMacSystemFont, sans-serif`;
    // Safari zooms and pans the page when focusing an editor smaller than 16 CSS pixels.
    input.style.fontSize = `${Math.max(16, fontSize)}px`;
    input.style.fontWeight = `${fontWeight}`;
    input.style.fontStyle = fontStyle || 'normal';
    input.style.lineHeight = lineHeight > 0 ? `${lineHeight}px` : 'normal';
    input.style.letterSpacing = `${letterSpacing}px`;
    input.style.padding = `${paddingTop}px ${paddingRight}px ${paddingBottom}px ${paddingLeft}px`;
    input.style.textAlign = textAlignment || 'start';
    input.dir = direction || 'ltr';
    input.classList.toggle('dark', dark);
    input.classList.toggle('draw-unfocused-text', drawUnfocusedText);
    if (!multiline)
        input.type = sensitive ? 'password' : 'text';
    input.setAttribute('aria-label', accessibleName || placeholder || uiText('TextInput', 'Text input'));

    // Layout can carry older text. A managed change made after seeing this edit (e.g. Send
    // clearing the field) must still be applied, even if its acknowledgement is in flight.
    const state = nativeEditState.get(input);
    state.forwardEnterKey = forwardEnterKey;
    if (!composingNativeTextInputs.has(id) && browserRevision >= state.revision) {
        const text = multiline ? textareaValue(value) : value;
        // A textarea exposes CRLF as LF. Keep the original only to translate managed caret offsets.
        state.crlfText = multiline && value.includes('\r\n') ? value : '';
        if (input.value !== text) {
            const caret = input.selectionStart ?? text.length;
            state.value = text;
            input.value = text;
            const clamped = Math.min(caret, text.length);
            input.setSelectionRange(clamped, clamped);
        }
    }
}

export function hideNativeTextInput(id) {
    const input = nativeTextInputs.get(id);
    if (!input)
        return;
    if (document.activeElement === input)
        input.blur();
    input.style.display = 'none';
}

export function blurNativeTextInput(id) {
    const input = nativeTextInputs.get(id);
    if (input && document.activeElement === input)
        input.blur();
}

export function destroyNativeTextInput(id) {
    const input = nativeTextInputs.get(id);
    if (!input)
        return;
    if (activeNativeTextInputId === id)
        activeNativeTextInputId = undefined;
    composingNativeTextInputs.delete(id);
    pendingNativeEdits.delete(id);
    nativeTextInputs.delete(id);
    input.remove();
}

export function getNativeTextInputSelection(id) {
    const input = nativeTextInputs.get(id);
    if (!input)
        return [0, 0];
    let start = input.selectionStart ?? 0;
    let end = input.selectionEnd ?? start;
    const crlfText = nativeEditState.get(input).crlfText;
    if (crlfText) {
        for (let i = crlfText.indexOf('\r\n'); i >= 0 && i < end; i = crlfText.indexOf('\r\n', i + 2)) {
            if (i < start)
                start++;
            end++;
        }
    }
    return [start, end];
}

export function focusNativeTextInput(id, caretIndex) {
    selectNativeTextInput(id, caretIndex, caretIndex);
}

export function selectNativeTextInput(id, start, end) {
    if (browserRecoveryActive)
        return;
    const input = nativeTextInputs.get(id);
    if (!input
        || input.disabled
        || input.style.display === 'none'
        || composingNativeTextInputs.has(id))
    {
        return;
    }
    activeNativeTextInputId = id;
    input.focus({ preventScroll: true });
    const crlfText = nativeEditState.get(input).crlfText;
    if (crlfText) {
        start = textareaValue(crlfText.slice(0, Math.max(0, start))).length;
        end = textareaValue(crlfText.slice(0, Math.max(0, end))).length;
    }
    const from = Math.max(0, Math.min(start, input.value.length));
    const to = Math.max(from, Math.min(end, input.value.length));
    input.setSelectionRange(from, to);
}

export function downloadUrl(url, fileName) {
    const anchor = document.createElement('a');
    anchor.href = url;
    anchor.download = fileName;
    anchor.rel = 'noopener';
    document.body.appendChild(anchor);
    anchor.click();
    anchor.remove();
    if (url.startsWith('blob:'))
        setTimeout(() => URL.revokeObjectURL(url), 60000);
}

const shareTypes = {
    png: 'image/png', jpg: 'image/jpeg', jpeg: 'image/jpeg', gif: 'image/gif', webp: 'image/webp', bmp: 'image/bmp',
    pdf: 'application/pdf', txt: 'text/plain', md: 'text/markdown', csv: 'text/csv', json: 'application/json',
    html: 'text/html', htm: 'text/html',
    mp3: 'audio/mpeg', m4a: 'audio/mp4', aac: 'audio/aac', wav: 'audio/wav', flac: 'audio/flac', ogg: 'audio/ogg',
    opus: 'audio/ogg', wma: 'audio/x-ms-wma',
    mp4: 'video/mp4', m4v: 'video/mp4', mov: 'video/quicktime', webm: 'video/webm', mkv: 'video/x-matroska',
    avi: 'video/x-msvideo', wmv: 'video/x-ms-wmv'
};

export function downloadFile(bytes, fileName) {
    downloadUrl(createObjectUrl(bytes, shareTypeOf(fileName)), fileName);
}

function shareTypeOf(fileName) {
    const extension = fileName.split('.').pop()?.toLowerCase() ?? '';
    return shareTypes[extension] ?? 'application/octet-stream';
}

export function canShareFiles() {
    return canShareFile('lumi.png');
}

export function canShareFile(fileName) {
    try {
        return typeof navigator.share === 'function'
            && typeof navigator.canShare === 'function'
            && navigator.canShare({ files: [new File([new Uint8Array(1)], fileName, { type: shareTypeOf(fileName) })] });
    } catch {
        return false;
    }
}

// Hands a file to the share sheet: "shared", "cancelled" when the user closed the sheet, "unsupported"
// when the browser won't share this kind of file, or "failed".
export async function shareFile(url, fileName) {
    try {
        const blob = await (await fetch(url)).blob();
        return await shareBlob(blob, fileName);
    } catch (error) {
        return error?.name === 'AbortError' ? 'cancelled' : 'failed';
    }
}

export function shareBytes(bytes, fileName) {
    return shareBlob(new Blob([bytes], { type: shareTypeOf(fileName) }), fileName);
}

async function shareBlob(blob, fileName) {
    try {
        const type = blob.type && blob.type !== 'application/octet-stream' ? blob.type : shareTypeOf(fileName);
        const file = new File([blob], fileName, { type });
        if (!navigator.canShare?.({ files: [file] }))
            return 'unsupported';
        await navigator.share({ files: [file] });
        return 'shared';
    } catch (error) {
        return error?.name === 'AbortError' ? 'cancelled' : 'failed';
    }
}

export function publishViewportInsets(callback) {
    const style = getComputedStyle(safeAreaProbe);
    const top = parseFloat(style.paddingTop) || 0;
    const right = parseFloat(style.paddingRight) || 0;
    const bottom = parseFloat(style.paddingBottom) || 0;
    const left = parseFloat(style.paddingLeft) || 0;
    const bounds = document.getElementById('out').getBoundingClientRect();
    const viewport = window.visualViewport;
    const active = document.activeElement;
    const editing = active?.isContentEditable
        || active && !active.readOnly && !active.disabled
        && (active.tagName === 'INPUT' || active.tagName === 'TEXTAREA');
    const editingAtDefaultScale = editing && viewport && Math.abs(viewport.scale - 1) < 0.01;
    let keyboardInset = 0;
    if (isIPhone) {
        // The fixed canvas doesn't shrink with the keyboard, but its rect moves with WebKit's pan.
        // Put it and the native editors back at the visible top. The viewport height already
        // ends above the keyboard toolbar; a safe-area-only height change is not an IME.
        const heightLoss = editingAtDefaultScale ? bounds.height - viewport.height : 0;
        if (heightLoss > top + bottom + 1)
            keyboardInset = heightLoss;
        const pan = keyboardInset ? `${Math.max(0, viewport.offsetTop)}px` : '';
        const rootStyle = document.documentElement.style;
        if (rootStyle.getPropertyValue('--lumi-keyboard-pan') !== pan)
            rootStyle.setProperty('--lumi-keyboard-pan', pan);
    } else if (editingAtDefaultScale) {
        // The dynamic-height canvas can already exclude browser chrome or a resized keyboard.
        const overlap = bounds.bottom - viewport.height - viewport.offsetTop;
        if (overlap > bottom + 1)
            keyboardInset = overlap;
    }
    callback(top, right, bottom, left, keyboardInset, bounds.height);
}

export function configureViewportInsets(callback) {
    let pendingFrame;
    const publish = () => publishViewportInsets(callback);
    const schedule = () => {
        if (document.hidden || pendingFrame !== undefined)
            return;
        pendingFrame = window.requestAnimationFrame(() => {
            pendingFrame = undefined;
            publish();
        });
    };

    window.addEventListener('resize', schedule);
    window.addEventListener('orientationchange', schedule);
    window.addEventListener('pageshow', schedule);
    window.visualViewport?.addEventListener('resize', schedule);
    window.visualViewport?.addEventListener('scroll', schedule);
    document.addEventListener('focusin', schedule);
    document.addEventListener('focusout', schedule);
    document.addEventListener('visibilitychange', schedule);
    if (typeof ResizeObserver === 'function')
        new ResizeObserver(schedule).observe(document.getElementById('out'));
    publish();
}
export function getPerformanceTime() { return performance.now(); }

// ── Dictation ────────────────────────────────────────────────────────────────────────────────────
// The composer's microphone records 16 kHz mono 16-bit PCM, what the PC's speech model hears. Browsers offer the
// microphone only on a secure (HTTPS) address, and ask for it the first time it opens.

const voiceSampleRate = 16000;
const microphones = new Map();
let microphoneAudio = null;

export function configureMicrophone(onAudio) {
    microphoneAudio = onAudio;
}

export function getMicrophoneSupport() {
    if (typeof window === 'undefined')
        return 'unsupported';
    if (!window.isSecureContext)
        return 'insecure';
    return navigator.mediaDevices?.getUserMedia && typeof AudioWorkletNode === 'function'
        ? 'supported'
        : 'unsupported';
}

// "granted", "denied", "prompt", or "unknown" where the browser can't say before the microphone opens.
export async function getMicrophonePermission() {
    try {
        return (await navigator.permissions.query({ name: 'microphone' })).state;
    } catch {
        return 'unknown';
    }
}

// Opens and closes the microphone once, so the browser asks for it now rather than while the user talks.
export async function requestMicrophone() {
    try {
        const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
        for (const track of stream.getTracks())
            track.stop();
        return 'granted';
    } catch (error) {
        return error?.name === 'NotAllowedError' || error?.name === 'SecurityError' ? 'denied' : 'error';
    }
}

// Opens the microphone for recording `id`: "" once it records, or the reason it couldn't.
export async function startMicrophone(id) {
    let stream;
    try {
        stream = await navigator.mediaDevices.getUserMedia({
            audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: true }
        });
    } catch (error) {
        return error?.name || 'Error';
    }

    const context = new AudioContext();
    const recording = {
        stream,
        context,
        node: null,
        // Each 16 kHz sample is the mean of the input samples it covers, which keeps the higher sounds of speech
        // from folding down into the words.
        step: context.sampleRate / voiceSampleRate,
        consumed: 0,
        boundary: context.sampleRate / voiceSampleRate,
        sum: 0,
        count: 0,
        flushed: null
    };
    try {
        await context.audioWorklet.addModule(new URL('./voiceCapture.js', import.meta.url));
        const source = context.createMediaStreamSource(stream);
        const node = new AudioWorkletNode(context, 'lumi-voice-capture', {
            numberOfInputs: 1,
            numberOfOutputs: 1,
            outputChannelCount: [1]
        });
        node.port.onmessage = event => {
            if (event.data === 'flushed')
                recording.flushed?.();
            else
                deliverMicrophoneAudio(id, recording, event.data);
        };
        source.connect(node);
        // Silent: the capture writes nothing, but some browsers only run a node the speakers pull.
        node.connect(context.destination);
        recording.node = node;
        if (context.state === 'suspended')
            await context.resume();
    } catch (error) {
        closeMicrophone(recording);
        return error?.name || 'Error';
    }

    microphones.set(id, recording);
    return '';
}

function deliverMicrophoneAudio(id, recording, samples) {
    const pcm = new Int16Array(Math.ceil(samples.length / recording.step) + 1);
    let written = 0;
    for (let i = 0; i < samples.length; i++) {
        recording.sum += samples[i];
        recording.count++;
        recording.consumed++;
        if (recording.consumed >= recording.boundary) {
            const value = Math.max(-1, Math.min(1, recording.sum / recording.count));
            pcm[written++] = value < 0 ? value * 0x8000 : value * 0x7fff;
            recording.sum = 0;
            recording.count = 0;
            recording.boundary += recording.step;
        }
    }
    if (written > 0)
        microphoneAudio?.(id, new Uint8Array(pcm.buffer, 0, written * 2));
}

// Closes recording `id` once everything it heard has reached the app.
export async function stopMicrophone(id) {
    const recording = microphones.get(id);
    if (!recording)
        return;
    microphones.delete(id);
    if (recording.node) {
        await new Promise(resolve => {
            const timeout = setTimeout(resolve, 500);
            recording.flushed = () => {
                clearTimeout(timeout);
                resolve();
            };
            recording.node.port.postMessage('flush');
        });
    }
    closeMicrophone(recording);
}

function closeMicrophone(recording) {
    for (const track of recording.stream.getTracks())
        track.stop();
    try {
        recording.node?.disconnect();
    } catch {
    }
    void recording.context.close().catch(() => { });
}

export function vibrate(milliseconds) {
    try {
        navigator.vibrate?.(milliseconds);
    } catch {
    }
}
