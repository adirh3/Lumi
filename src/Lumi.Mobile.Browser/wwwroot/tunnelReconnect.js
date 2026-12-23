import { isPrivateDevTunnel, savedPairingToken } from './browserHost.js';
import { signInToGateway } from './pwaHost.js';

const renewBefore = 8 * 60 * 60 * 1000;
const retryRenewalAfter = 5 * 60 * 1000;
const signInAttempt = 'lumi.pwa.gateway-sign-in-attempt.v1';
const storeName = 'access';
let pending, renewalTimer, restoration;

async function store(mode, action) {
    const db = await new Promise((resolve, reject) => {
        const open = indexedDB.open('lumi.tunnel-reconnect.v1', 1);
        open.onupgradeneeded = () => open.result.createObjectStore(storeName);
        open.onsuccess = () => resolve(open.result);
        open.onerror = () => reject(open.error);
    });
    try {
        return await new Promise((resolve, reject) => {
            const tx = db.transaction(storeName, mode);
            const request = action(tx.objectStore(storeName));
            tx.oncomplete = () => resolve(request.result);
            tx.onabort = () => reject(tx.error ?? new Error('Credential storage transaction aborted'));
        });
    } finally {
        db.close();
    }
}

async function pairingKey(pairing) {
    const bytes = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(pairing));
    return Array.from(new Uint8Array(bytes), b => b.toString(16).padStart(2, '0')).join('');
}

export async function forgetPairing(pairing) {
    const key = await pairingKey(pairing);
    await store('readwrite', s => s.delete(key));
}

const readRecord = key => store('readonly', s => s.get(key));

async function rememberedAccess() {
    try {
        const pairing = savedPairingToken();
        if (!pairing) return;
        const record = await readRecord(await pairingKey(pairing));
        if (record?.expiresAt > Date.now()) {
            const value = await crypto.subtle.decrypt({ name: 'AES-GCM', iv: record.iv }, record.key, record.ciphertext);
            if (savedPairingToken() === pairing)
                return { pairing, token: new TextDecoder().decode(value) };
        }
    } catch (error) {
        console.warn('[Lumi PWA] Remembered tunnel access could not be read.', error.name);
    }
}

function scheduleMaintenance(delay) {
    clearTimeout(renewalTimer);
    if (!document.hidden)
        renewalTimer = setTimeout(maintainTunnelAccess, Math.max(60_000, delay));
}

const transientFetchError = error => ['TypeError', 'NetworkError', 'TimeoutError', 'AbortError'].includes(error.name);

function gatewayChallenge(response) {
    if (response.headers.get('X-Lumi-Response') === 'remote')
        return false;
    return response.type === 'opaqueredirect' || [401, 403].includes(response.status)
        || response.status === 200 && /^text\/html(?:\s*;|$)/i.test(response.headers.get('Content-Type') ?? '');
}

function requestGrant(pairing) {
    return fetch('/lumi/tunnel-access', {
        method: 'POST', mode: 'same-origin', redirect: 'manual', credentials: 'include', cache: 'no-store',
        // Supply the Origin required by the issuer without sending the current page URL.
        referrerPolicy: 'strict-origin', referrer: '',
        headers: { 'X-Lumi-Device-Token': pairing }, signal: AbortSignal.timeout(20_000)
    });
}

async function maintain(pairing) {
    const owner = await pairingKey(pairing);
    const previous = await readRecord(owner);
    if (previous?.expiresAt > Date.now() + renewBefore) {
        scheduleMaintenance(previous.expiresAt - Date.now() - renewBefore);
        return;
    }
    let response, grant;
    try {
        response = await requestGrant(pairing);
        if (previous?.expiresAt > Date.now() && gatewayChallenge(response)) {
            await response.body?.cancel();
            const state = await restoreTunnelSession();
            if (savedPairingToken() !== pairing)
                return;
            if (state === 'connected')
                response = await requestGrant(pairing);
            else if (state === 'unavailable') {
                scheduleMaintenance(retryRenewalAfter);
                throw new Error('The PC is unavailable for tunnel credential renewal');
            }
        }
        if (!response.ok || response.headers.get('X-Lumi-Response') !== 'remote')
            throw new Error(`Tunnel credential unavailable (HTTP ${response.status})`);
        grant = await response.json();
    } catch (error) {
        // A PC/issuer outage must not disarm a foreground browser's renewal timer.
        const transient = transientFetchError(error) || response?.status === 408 || response?.status === 429 || response?.status >= 500;
        if (transient && savedPairingToken() === pairing)
            scheduleMaintenance(retryRenewalAfter);
        throw error;
    }
    const { token } = grant;
    const expiresAt = Date.parse(grant.expiresAt);
    if (typeof token !== 'string' || !token.length || !Number.isFinite(expiresAt) || expiresAt <= Date.now())
        throw new Error('Invalid tunnel credential response');
    const key = await crypto.subtle.generateKey({ name: 'AES-GCM', length: 256 }, false, ['encrypt', 'decrypt']);
    const iv = crypto.getRandomValues(new Uint8Array(12));
    const ciphertext = await crypto.subtle.encrypt({ name: 'AES-GCM', iv }, key, new TextEncoder().encode(token));
    if (savedPairingToken() !== pairing)
        return;
    await store('readwrite', s => s.put({ key, iv, ciphertext, expiresAt }, owner));
    if (savedPairingToken() !== pairing)
        await forgetPairing(pairing);
    else
        scheduleMaintenance(expiresAt - Date.now() - renewBefore);
}

export async function maintainTunnelAccess() {
    if (!isPrivateDevTunnel())
        return;
    let pairing;
    try { pairing = savedPairingToken(); }
    catch (error) {
        console.warn('[Lumi PWA] Browser pairing storage is unavailable.', error.name);
        return;
    }
    if (!pairing) return;
    if (pending?.pairing === pairing)
        return pending.task;
    const work = { pairing, task: maintain(pairing).catch(error => {
        console.warn('[Lumi PWA] Could not remember tunnel access; normal sign-in is still available.', error.name);
    }) };
    pending = work;
    try { await work.task; }
    finally { if (pending === work) pending = undefined; }
}

// Never replay an app operation. A single harmless, same-origin read lets Microsoft's gateway
// recognize the browser again before WASM needs its runtime files or starts the paired event stream.
async function hello(token) {
    try {
        const response = await fetch('/lumi/hello', {
            mode: 'same-origin', redirect: 'manual', credentials: 'include', cache: 'no-store',
            headers: token ? { 'X-Tunnel-Authorization': `tunnel ${token}` } : {},
            signal: AbortSignal.timeout(4000)
        });
        await response.body?.cancel();
        if (gatewayChallenge(response))
            return 'sign-in';
        return response.status === 200 && response.headers.get('X-Lumi-Response') === 'remote'
            ? 'connected' : 'unavailable';
    } catch (error) {
        if (!transientFetchError(error)) throw error;
        return 'unavailable';
    }
}

async function restore() {
    const access = await rememberedAccess();
    if (!access)
        return 'sign-in';
    const state = await hello(access.token);
    if (state === 'sign-in')
        await forgetPairing(access.pairing);
    return state;
}

// The page bootstrap and a recovering live connection share one exchange. This path never navigates.
export function restoreTunnelSession() {
    return restoration ??= restore().finally(() => { restoration = undefined; });
}

// Signs in again before the app opens. An app that opened meanwhile (`opened` is aborted) stays on screen: it restores
// the session on its first challenged read, or offers to sign in.
export async function prepareTunnelLaunch(opened) {
    if (!isPrivateDevTunnel())
        return;
    const initial = await hello();
    const state = initial === 'sign-in' ? await restoreTunnelSession() : initial;
    if (state === 'connected') {
        sessionStorage.removeItem(signInAttempt);
    } else if (state === 'sign-in' && !opened?.aborted && !new URLSearchParams(location.search).has('lumi-signin')
        && !sessionStorage.getItem(signInAttempt)) {
        sessionStorage.setItem(signInAttempt, '1');
        if (signInToGateway())
            return 'navigating';
    }
}

document.addEventListener('visibilitychange', () => {
    if (document.hidden)
        clearTimeout(renewalTimer);
    else
        void maintainTunnelAccess();
});
