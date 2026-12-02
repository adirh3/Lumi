import assert from 'node:assert/strict';
import { webcrypto } from 'node:crypto';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Lumi.Mobile.Browser/wwwroot/tunnelReconnect.js', import.meta.url), 'utf8')
    .replace(/^import .*;$/gm, '').replace(/^export /gm, '');

function browser() {
    const records = new Map(), requests = [], session = new Map(), navigations = [];
    const app = { pairing: 'first-pair', gate: true, status: 200, expires: Date.now() + 86400000 };
    const db = {
        close() {},
        transaction() {
            const tx = { objectStore: () => ({
                get: k => ({ result: records.get(k) }), put: (v, k) => ({ result: records.set(k, v) }),
                delete: k => ({ result: records.delete(k) })
            }) };
            queueMicrotask(() => tx.oncomplete());
            return tx;
        }
    };
    const ctx = vm.createContext({
        console, TextEncoder, TextDecoder, crypto: webcrypto, AbortSignal, URLSearchParams,
        setTimeout: () => 1, clearTimeout() {}, window: { addEventListener() {} },
        document: { hidden: false, addEventListener() {} }, location: { search: '' },
        sessionStorage: { getItem: k => session.get(k), setItem: (k,v) => session.set(k,v), removeItem: k => session.delete(k) },
        indexedDB: { open() { const q = { result: db }; queueMicrotask(() => q.onsuccess()); return q; } },
        isPrivateDevTunnel: () => true, savedPairingToken: () => app.pairing,
        signInToGateway: () => { navigations.push('sign-in'); return true; },
        async fetch(url, options) {
            requests.push({ url, ...options });
            if (url === '/lumi/tunnel-access') {
                assert.equal(options.method, 'POST');
                assert.equal(options.headers['X-Lumi-Device-Token'], app.pairing);
                if (app.waitForIssuer) await app.waitForIssuer;
                return Response.json({ token: 'fixture-connect', expiresAt: new Date(app.expires).toISOString() },
                    { headers: { 'X-Lumi-Response':'remote' } });
            }
            assert.equal(url, '/lumi/hello');
            if (options.headers['X-Tunnel-Authorization'] === 'tunnel fixture-connect') app.gate = true;
            return app.gate ? new Response(null, { status: app.status, headers: {'X-Lumi-Response':'remote'} })
                : { status: 0, type: 'opaqueredirect', headers: new Headers() };
        }
    });
    vm.runInContext(source, ctx);
    return { app, records, requests, navigations, ctx };
}

test('a remembered pairing restores the gateway once on a harmless read, not on an app action', async () => {
    const { app, ctx, records, requests, navigations } = browser();
    await ctx.maintainTunnelAccess();
    assert.equal(records.size, 1);
    assert.equal([...records.values()][0].key.extractable, false);
    app.gate = false;
    await ctx.prepareTunnelLaunch();
    await ctx.maintainTunnelAccess();
    await ctx.prepareTunnelLaunch();
    assert.equal(navigations.length, 0);
    assert.equal(requests.filter(r => r.url === '/lumi/tunnel-access').length, 1);
    const authorized = requests.filter(r => r.headers['X-Tunnel-Authorization']);
    assert.equal(authorized.length, 1);
    assert.deepEqual([authorized[0].url, authorized[0].redirect, authorized[0].credentials, authorized[0].mode],
        ['/lumi/hello','manual','include','same-origin']);
    assert.equal(authorized[0].headers['X-Lumi-Device-Token'], undefined);
});

test('a different pairing cannot borrow remembered access; sign-in never loops', async () => {
    const { app, ctx, navigations, requests } = browser();
    app.expires = Date.now() + 60000;
    await ctx.maintainTunnelAccess();
    app.pairing = 'replacement-pair'; // Cannot use a different pairing's still valid record.
    app.gate = false;
    assert.equal(await ctx.prepareTunnelLaunch(), 'navigating');
    await ctx.prepareTunnelLaunch();
    assert.deepEqual(navigations, ['sign-in']);
    assert.ok(requests.every(r => !r.headers['X-Tunnel-Authorization']));
    app.gate = true; app.status = 503;
    await ctx.prepareTunnelLaunch();
    assert.deepEqual(navigations, ['sign-in']);
});

test('expired credentials are not sent, and an offline PC does not start sign-in', async () => {
    const { app, ctx, records, navigations, requests } = browser();
    await ctx.maintainTunnelAccess();
    const [record] = records.values();
    record.expiresAt = Date.now() - 1;
    app.status = 503;
    await ctx.prepareTunnelLaunch();
    assert.deepEqual(navigations, []);
    app.gate = false;
    await ctx.prepareTunnelLaunch();
    assert.deepEqual(navigations, ['sign-in']);
    assert.ok(requests.every(r => !r.headers['X-Tunnel-Authorization']));
});

test('a disconnect during issuance cannot leave a usable remembered grant', async () => {
    const { app, ctx, records, requests } = browser();
    let done;
    app.waitForIssuer = new Promise(resolve => { done = resolve; });
    const issued = ctx.maintainTunnelAccess();
    while (!requests.length) await new Promise(resolve => setImmediate(resolve));
    app.pairing = '';
    done();
    await issued;
    assert.equal(records.size, 0);
});

test('near-expiry access renews once for simultaneous callers before the tunnel session ends', async () => {
    const { app, ctx, records, requests } = browser();
    app.expires = Date.now() + 60_000;
    await ctx.maintainTunnelAccess();
    app.expires = Date.now() + 86_400_000;
    await Promise.all([ctx.maintainTunnelAccess(), ctx.maintainTunnelAccess()]);
    await ctx.maintainTunnelAccess();
    assert.equal(requests.filter(r => r.url === '/lumi/tunnel-access').length, 2);
    assert.equal([...records.values()][0].expiresAt, app.expires);
});
