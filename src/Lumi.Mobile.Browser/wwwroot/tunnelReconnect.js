import { isPrivateDevTunnel, savedPairingToken } from './browserHost.js';
import { signInToGateway } from './pwaHost.js';

const renewBefore = 8 * 60 * 60 * 1000;
const signInAttempt = 'lumi.pwa.gateway-sign-in-attempt.v1';
const storeName = 'access';
let pending, renewalTimer;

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

function scheduleRenewal(expiresAt) {
    clearTimeout(renewalTimer);
    if (!document.hidden)
        renewalTimer = setTimeout(() => void maintainTunnelAccess(), Math.max(60_000, expiresAt - Date.now() - renewBefore));
}

async function maintain(pairing) {
    const owner = await pairingKey(pairing);
    const previous = await readRecord(owner);
    if (previous?.expiresAt > Date.now() + renewBefore) {
        scheduleRenewal(previous.expiresAt);
        return;
    }
    // Only the paired desktop can issue the credential. No account or management token reaches this device.
    const response = await fetch('/lumi/tunnel-access', {
        method: 'POST', mode: 'same-origin', redirect: 'error', credentials: 'include', cache: 'no-store',
        headers: { 'X-Lumi-Device-Token': pairing }, signal: AbortSignal.timeout(20_000)
    });
    if (!response.ok || response.headers.get('X-Lumi-Response') !== 'remote')
        throw new Error(`Tunnel credential unavailable (HTTP ${response.status})`);
    const { token, expiresAt: expiration } = await response.json();
    const expiresAt = Date.parse(expiration);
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
        scheduleRenewal(expiresAt);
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
    const response = await fetch('/lumi/hello', {
        mode: 'same-origin', redirect: 'manual', credentials: 'include', cache: 'no-store',
        headers: token ? { 'X-Tunnel-Authorization': `tunnel ${token}` } : {},
        signal: AbortSignal.timeout(4000)
    });
    const fromPc = response.headers.get('X-Lumi-Response') === 'remote';
    const state = fromPc && response.status === 200 ? 'connected'
        : response.type === 'opaqueredirect' || !fromPc && [401, 403].includes(response.status) ? 'sign-in' : 'unavailable';
    await response.body?.cancel();
    return state;
}

export async function prepareTunnelLaunch() {
    if (!isPrivateDevTunnel())
        return;
    let state = await hello();
    if (state === 'sign-in') {
        const access = await rememberedAccess();
        if (access) {
            state = await hello(access.token);
            if (state === 'sign-in')
                await forgetPairing(access.pairing);
        }
    }
    if (state === 'connected') {
        void maintainTunnelAccess();
        sessionStorage.removeItem(signInAttempt);
    } else if (state === 'sign-in' && !new URLSearchParams(location.search).has('lumi-signin')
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
window.addEventListener('online', () => { if (!document.hidden) void maintainTunnelAccess(); });
