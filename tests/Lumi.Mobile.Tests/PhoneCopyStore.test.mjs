import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Lumi.Mobile.Browser/wwwroot/phoneCopyStore.js', import.meta.url), 'utf8')
    .replace(/^export /gm, '');
const host = readFileSync(new URL('../../src/Lumi.Mobile.Browser/wwwroot/browserHost.js', import.meta.url), 'utf8');

/** One browser: its tabs share localStorage and IndexedDB, whose transactions run one after another in the order they were made. */
function browser() {
    const storage = new Map(), stores = new Map(), databases = [], waits = [];
    let running = Promise.resolve(), opened = 0, persisted = 0, answers = true;
    const id = key => JSON.stringify(key);

    function transaction() {
        const requests = [];
        const tx = {
            objectStore(name) {
                const records = stores.get(name);
                const request = work => { const r = { work }; requests.push(r); return r; };
                const inRange = (key, range) => !range || key[0] === range.lower[0];
                const list = (range, pick) => [...records.values()].filter(r => inRange(r.key, range))
                    .sort((a, b) => id(a.key) < id(b.key) ? -1 : 1).map(pick);
                return {
                    get: key => request(() => records.get(id(key))?.value),
                    put: (value, key) => request(() => { records.set(id(key), { key, value }); }),
                    delete: key => request(() => { records.delete(id(key)); }),
                    clear: () => request(() => { records.clear(); }),
                    getAll: range => request(() => list(range, r => r.value)),
                    getAllKeys: range => request(() => list(range, r => r.key))
                };
            }
        };
        running = running.then(async () => {
            while (requests.length) {
                const next = requests.shift();
                next.result = next.work();
                next.onsuccess?.();
                await null;
            }
            tx.oncomplete();
        });
        return tx;
    }

    const indexedDB = {
        open() {
            const request = {};
            queueMicrotask(() => {
                opened++;
                if (!answers)
                    return;
                const database = { transaction, close() { }, createObjectStore: name => stores.set(name, new Map()) };
                request.result = database;
                databases.push(database);
                if (!stores.size)
                    request.onupgradeneeded();
                request.onsuccess();
            });
            return request;
        }
    };

    return {
        storage, databases,
        answer(value) { answers = value; },
        /** The time limit of whatever is waiting for storage runs out. */
        timeOut() { waits.splice(0).forEach(expire => expire()); },
        get waiting() { return waits.length; },
        get opened() { return opened; },
        get persisted() { return persisted; },
        names: () => [...(stores.get('entries')?.values() ?? [])].map(r => r.key.join('/')),
        bodies: () => stores.get('bodies')?.size ?? 0,
        tab() {
            const ctx = vm.createContext({
                console, Date, Uint8Array, JSON, indexedDB,
                setTimeout: expire => { waits.push(expire); return expire; },
                clearTimeout: expire => { if (waits.includes(expire)) waits.splice(waits.indexOf(expire), 1); },
                IDBKeyRange: { bound: (lower, upper) => ({ lower, upper }) },
                localStorage: { getItem: k => storage.get(k) ?? null, setItem: (k, v) => storage.set(k, v), removeItem: k => storage.delete(k) },
                navigator: { storage: { async persist() { persisted++; return true; } } }
            });
            vm.runInContext(source, ctx);
            return ctx;
        }
    };
}

test('an entry comes back with its tag, and listing never loads what it describes', async () => {
    const site = browser(), tab = site.tab();
    assert.deepEqual(JSON.parse(await tab.openPhoneCopy('v1-a')), []);
    assert.equal(await tab.writePhoneCopy('v1-a', 'chat.1', 'stamp', new Uint8Array([7, 8])), true);

    const [entry] = JSON.parse(await site.tab().openPhoneCopy('v1-a'));
    assert.deepEqual({ name: entry.name, tag: entry.tag, size: entry.size }, { name: 'chat.1', tag: 'stamp', size: 2 });
    assert.ok(Date.now() - Date.parse(entry.writtenAt) < 60_000);
    const read = await tab.readPhoneCopy('v1-a', 'chat.1');
    assert.equal(read.tag, 'stamp');
    assert.deepEqual([...read.bytes], [7, 8]);
    assert.equal((await tab.readPhoneCopy('v1-a', 'chat.2')).bytes, undefined);
    assert.equal(site.opened, 2, 'each tab opens the database once');
    assert.equal(site.persisted, 1, 'lasting storage is asked for when keeping chats begins, not on every start');

    await tab.deletePhoneCopy('v1-a', ['chat.1']);
    assert.deepEqual(site.names(), []);
    assert.equal(site.bodies(), 0);
});

test('a tab that has not heard the pairing ended cannot put its chats back', async () => {
    const site = browser(), unpaired = site.tab(), forgotten = site.tab();
    await unpaired.openPhoneCopy('v1-a');
    await forgotten.writePhoneCopy('v1-a', 'chat.1', '', new Uint8Array([1]));
    // Made before the removal, so it is removed too, although nothing awaited it.
    const racing = forgotten.writePhoneCopy('v1-a', 'chat.2', '', new Uint8Array([2]));
    await unpaired.keepOnlyPhoneCopy('');
    await racing;
    assert.deepEqual(site.names(), []);
    assert.equal(await forgotten.writePhoneCopy('v1-a', 'chat.3', '', new Uint8Array([3])), false);
    assert.deepEqual(site.names(), []);

    // Paired again: the old pairing's tab still can't write, and what it left goes.
    await unpaired.openPhoneCopy('v1-b');
    assert.equal(await forgotten.writePhoneCopy('v1-a', 'chat.4', '', new Uint8Array([4])), false);
    assert.equal(await unpaired.writePhoneCopy('v1-b', 'chat.5', '', new Uint8Array([5])), true);
    await unpaired.keepOnlyPhoneCopy('v1-b');
    assert.deepEqual(site.names(), ['v1-b/chat.5']);
});

test('opening one pairing removes what another left behind', async () => {
    const site = browser(), tab = site.tab();
    await tab.openPhoneCopy('v1-a');
    await tab.writePhoneCopy('v1-a', 'chat.1', '', new Uint8Array([1]));
    await tab.openPhoneCopy('v1-b');
    await tab.writePhoneCopy('v1-b', 'chat.1', '', new Uint8Array([2]));
    await tab.keepOnlyPhoneCopy('v1-b');
    assert.deepEqual(site.names(), ['v1-b/chat.1']);
    assert.equal(site.bodies(), 1);
});

test('the copy starts afresh after the browser clears the site or another tab replaces its database', async () => {
    const site = browser(), tab = site.tab();
    await tab.openPhoneCopy('v1-a');
    site.databases[0].onclose();
    await tab.writePhoneCopy('v1-a', 'chat.1', '', new Uint8Array([1]));
    assert.equal(site.opened, 2);
    site.databases[1].onversionchange();
    assert.deepEqual([...(await tab.readPhoneCopy('v1-a', 'chat.1')).bytes], [1]);
    assert.equal(site.opened, 3);
});

test('a connection the phone dropped while the app was suspended is made again', async () => {
    const site = browser(), tab = site.tab();
    await tab.openPhoneCopy('v1-a');
    site.databases[0].transaction = () => { throw new Error('Connection to Indexed Database server lost.'); };
    assert.equal(await tab.writePhoneCopy('v1-a', 'chat.1', 'stamp', new Uint8Array([1])), true);
    assert.equal(site.opened, 2);
    assert.deepEqual([...(await tab.readPhoneCopy('v1-a', 'chat.1')).bytes], [1]);
    assert.equal(site.waiting, 0);
});

test('storage that never answers fails instead of holding up the app', async () => {
    const site = browser(), tab = site.tab();
    site.answer(false);
    let failure;
    const opening = tab.openPhoneCopy('v1-a').catch(error => { failure = error; });
    for (let attempts = 1; attempts <= 2; attempts++) {
        await new Promise(resolve => setImmediate(resolve));
        assert.equal(site.opened, attempts);
        assert.equal(failure, undefined);
        site.timeOut();
    }
    await opening;
    assert.match(failure.message, /did not answer/);
    assert.equal(site.waiting, 0);
});

test('a removal that storage cut short is finished at the next start, which otherwise leaves storage alone', async () => {
    const site = browser(), tab = site.tab(), closing = site.tab();
    await tab.keepOnlyPhoneCopy('');
    assert.equal(site.opened, 0, 'nothing was ever kept');
    await tab.openPhoneCopy('v1-a');
    await tab.writePhoneCopy('v1-a', 'chat.1', '', new Uint8Array([1]));

    site.answer(false);
    const removal = closing.keepOnlyPhoneCopy('').catch(() => 'failed');
    for (let attempt = 0; attempt < 2; attempt++) {
        await new Promise(resolve => setImmediate(resolve));
        site.timeOut();
    }
    assert.equal(await removal, 'failed');
    assert.deepEqual(site.names(), ['v1-a/chat.1']);
    assert.equal(await tab.writePhoneCopy('v1-a', 'chat.2', '', new Uint8Array([2])), false, 'nothing is added meanwhile');

    site.answer(true);
    await site.tab().keepOnlyPhoneCopy('');
    assert.deepEqual(site.names(), []);
    assert.equal(site.bodies(), 0);
    const opened = site.opened;
    await site.tab().keepOnlyPhoneCopy('');
    assert.equal(site.opened, opened);
});

test('ending a pairing closes its copy in every tab at once, and leaves the mark that it is to be removed', async () => {
    const [, key] = /const phoneCopyScopeKey = '([^']+)'/.exec(host);
    const site = browser(), tab = site.tab();
    await tab.openPhoneCopy('v1-a');
    assert.equal(site.storage.get(key), 'v1-a');
    const [changed] = /if \(changed\) \{[\s\S]*?\n        \}/.exec(host);
    vm.runInNewContext(changed, {
        changed: true, phoneCopyScopeKey: key, resumeStorageKey: 'resume',
        localStorage: { getItem: k => site.storage.get(k) ?? null, setItem: (k, v) => site.storage.set(k, v), removeItem: k => site.storage.delete(k) }
    });
    assert.equal(site.storage.get(key), '');
    assert.equal(await tab.writePhoneCopy('v1-a', 'chat.1', '', new Uint8Array([1])), false);
    await tab.keepOnlyPhoneCopy('');
    assert.equal(site.storage.has(key), false);
});
