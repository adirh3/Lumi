import assert from 'node:assert/strict';
import { webcrypto } from 'node:crypto';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Lumi.Mobile.Browser/wwwroot/tunnelReconnect.js', import.meta.url), 'utf8')
    .replace(/^import .*;$/gm, '').replace(/^export /gm, '');

function browser() {
    const records = new Map(), requests = [], session = new Map(), navigations = [], timers = new Map();
    let timerId = 0;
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
        setTimeout(fn, ms) { timers.set(++timerId, { fn, ms }); return timerId; }, clearTimeout: id => timers.delete(id),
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
                if (!app.gate)
                    return { status: 0, type: 'opaqueredirect', headers: new Headers() };
                if (app.issueStatus)
                    return new Response(null, { status: app.issueStatus, headers: { 'X-Lumi-Response':'remote' } });
                if (app.brokenIssueBody)
                    return { ok: true, status: 200, headers: new Headers({ 'X-Lumi-Response':'remote' }),
                        async json() { throw new TypeError('Connection closed while reading body'); } };
                return Response.json({ token: 'fixture-connect', expiresAt: new Date(app.expires).toISOString() },
                    { headers: { 'X-Lumi-Response':'remote' } });
            }
            assert.equal(url, '/lumi/hello');
            if (options.headers['X-Tunnel-Authorization'] && app.restoreTimeout)
                throw new DOMException('Timed out', 'TimeoutError');
            if (options.headers['X-Tunnel-Authorization'] === 'tunnel fixture-connect' && !app.refuseCredential) app.gate = true;
            return app.gate ? new Response(null, { status: app.status, headers: {'X-Lumi-Response':'remote'} })
                : app.html ? new Response('<html>Continue</html>', {headers: {'content-type':'text/html; charset=utf-8'}})
                : { status: 0, type: 'opaqueredirect', headers: new Headers() };
        }
    });
    vm.runInContext(source, ctx);
    return { app, records, requests, navigations, ctx, timers, async fireTimer() {
        assert.equal(timers.size, 1);
        const [[id, { fn }]] = timers;
        timers.delete(id);
        await fn();
    } };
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
    const issue = requests.find(r => r.url === '/lumi/tunnel-access');
    assert.deepEqual([issue.mode, issue.referrerPolicy, issue.referrer], ['same-origin', 'strict-origin', '']);
    const authorized = requests.filter(r => r.headers['X-Tunnel-Authorization']);
    assert.equal(authorized.length, 1);
    assert.deepEqual([authorized[0].url, authorized[0].redirect, authorized[0].credentials, authorized[0].mode],
        ['/lumi/hello','manual','include','same-origin']);
    assert.equal(authorized[0].headers['X-Lumi-Device-Token'], undefined);
});

test('HTML instead of a JSON hello tries the remembered credential before showing an interstitial', async () => {
    for (const refused of [false, true]) {
        const { app, ctx, requests, navigations, records } = browser();
        await ctx.maintainTunnelAccess();
        Object.assign(app, { gate: false, html: true, refuseCredential: refused });
        await ctx.prepareTunnelLaunch();
        assert.equal(requests.filter(r => r.headers['X-Tunnel-Authorization']).length, 1);
        assert.equal(navigations.length, refused ? 1 : 0);
        assert.equal(records.size, refused ? 0 : 1);
    }
});

test('after an offline launch, connection reads share one non-navigating recovery', async () => {
    const { app, ctx, requests, navigations } = browser();
    await ctx.maintainTunnelAccess();
    app.status = 503;
    await ctx.prepareTunnelLaunch();
    Object.assign(app, { status: 200, gate: false });
    const outcomes = await Promise.all([ctx.restoreTunnelSession(), ctx.restoreTunnelSession()]);
    assert.deepEqual(outcomes, ['connected', 'connected']);
    assert.equal(requests.filter(r => r.headers['X-Tunnel-Authorization']).length, 1);
    app.refuseCredential = true;
    app.gate = false;
    assert.equal(await ctx.restoreTunnelSession(), 'sign-in');
    assert.deepEqual(navigations, []);
});

test('a failed transport exchange stays retryable and never discards the stored grant', async () => {
    const { app, ctx, records, navigations } = browser();
    await ctx.maintainTunnelAccess();
    app.status = 503;
    assert.equal(await ctx.restoreTunnelSession(), 'unavailable');
    app.restoreTimeout = true;
    assert.equal(await ctx.restoreTunnelSession(), 'unavailable');
    assert.equal(records.size, 1);
    assert.deepEqual(navigations, []);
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

test('an app that opened without waiting for the gateway is not sent away to sign in', async () => {
    const { app, ctx, navigations } = browser();
    app.gate = false;
    const opened = new AbortController();
    const launch = ctx.prepareTunnelLaunch(opened.signal);
    opened.abort();
    assert.equal(await launch, undefined);
    assert.deepEqual(navigations, []);
    assert.equal(await ctx.prepareTunnelLaunch(new AbortController().signal), 'navigating', 'the next launch still does');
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

test('a temporary outage during foreground renewal keeps the current grant and rearms maintenance', async () => {
    const { app, ctx, records, timers, fireTimer } = browser();
    app.expires = Date.now() + 60_000;
    await ctx.maintainTunnelAccess();
    app.issueStatus = 503;
    await fireTimer();
    assert.equal([...records.values()][0].expiresAt, app.expires);
    assert.equal(timers.size, 1);
    assert.ok([...timers.values()][0].ms >= 60_000);
    app.issueStatus = undefined;
    app.brokenIssueBody = true;
    await fireTimer();
    assert.equal(timers.size, 1);
    app.brokenIssueBody = false;
    app.expires = Date.now() + 86_400_000;
    await fireTimer();
    assert.equal([...records.values()][0].expiresAt, app.expires);
    for (const status of [401, 403, 404]) {
        const old = browser();
        old.app.issueStatus = status;
        await old.ctx.maintainTunnelAccess();
        assert.equal(old.timers.size, 0, `Do not poll a revoked, denied or unsupported issuer (${status})`);
    }
});

test('renewal behind a closed gateway restores the current grant, without navigating or looping', async () => {
    const { app, ctx, records, requests, timers, navigations, fireTimer } = browser();
    app.expires = Date.now() + 3_600_000;
    await ctx.maintainTunnelAccess();
    Object.assign(app, { gate: false, restoreTimeout: true, expires: Date.now() + 86_400_000 });
    await fireTimer();
    assert.equal(timers.size, 1, 'A failed recovery read stays scheduled');
    assert.equal(records.size, 1);
    app.restoreTimeout = false;
    await fireTimer();
    assert.deepEqual(requests.slice(-3).map(r => r.url), ['/lumi/tunnel-access', '/lumi/hello', '/lumi/tunnel-access']);
    assert.equal([...records.values()][0].expiresAt, app.expires);
    assert.deepEqual(navigations, []);
    // The PC rejecting the pairing is not a gateway rejection and must not start an exchange.
    [...records.values()][0].expiresAt = Date.now() + 60_000;
    app.issueStatus = 401;
    const count = requests.length;
    await fireTimer();
    assert.equal(requests.length, count + 1);
    assert.equal(timers.size, 0);
});
