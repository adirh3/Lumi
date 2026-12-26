// The web app's side of the phone's copy (IPhoneCopyStore in Lumi.Mobile): bytes and their tag in IndexedDB, by pairing
// scope and name. What is kept, what it means and how long it stays is decided in C#, the same as in the Android app.

const databaseName = 'lumi.phone-copy.v1';
const entriesStore = 'entries'; // [scope, name] -> { tag, size, at }, listed without loading what they describe
const bodiesStore = 'bodies';   // [scope, name] -> Uint8Array

// The one scope that may be written. Every tab shares it, so once a pairing ends, or the user stops keeping chats, a tab
// that hasn't heard can't put them back. Empty while everything is being removed, and gone when nothing is stored.
export const scopeKey = 'lumi.mobile.phone-copy.v1';

// Storage that doesn't answer has failed: the app starts, and a chat opens, without the copy instead of waiting for it.
const answerLimit = 2000;

let opening;

function open() {
    return opening ??= new Promise((resolve, reject) => {
        const request = indexedDB.open(databaseName, 1);
        request.onupgradeneeded = () => {
            request.result.createObjectStore(entriesStore);
            request.result.createObjectStore(bodiesStore);
        };
        request.onsuccess = () => {
            const database = request.result;
            const forget = () => { opening = undefined; };
            // The browser can clear a site's storage while the app is open; the next use starts it afresh.
            database.onclose = forget;
            database.onversionchange = () => { database.close(); forget(); };
            resolve(database);
        };
        request.onerror = () => reject(request.error);
    }).catch(error => {
        opening = undefined;
        throw error;
    });
}

// Every action can run again: it reads, or puts and deletes whole entries.
async function transact(mode, action) {
    try {
        return await attempt(mode, action);
    } catch {
        // iOS drops the connection of an app it suspended, without an event. A new one works.
        opening = undefined;
        return await attempt(mode, action);
    }
}

async function attempt(mode, action) {
    let timer;
    const limit = new Promise((_, reject) => {
        timer = setTimeout(() => reject(new Error('Browser storage did not answer.')), answerLimit);
    });
    try {
        return await Promise.race([run(mode, action), limit]);
    } finally {
        clearTimeout(timer);
    }
}

async function run(mode, action) {
    const database = await open();
    return await new Promise((resolve, reject) => {
        const transaction = database.transaction([entriesStore, bodiesStore], mode);
        let result;
        transaction.oncomplete = () => resolve(result?.());
        transaction.onabort = () => reject(transaction.error ?? new Error('The phone copy transaction was aborted.'));
        result = action(transaction.objectStore(entriesStore), transaction.objectStore(bodiesStore));
    });
}

// An array sorts after every string, so this spans all names of a scope.
const namesOf = scope => IDBKeyRange.bound([scope], [scope, []]);

export async function openPhoneCopy(scope) {
    if (localStorage.getItem(scopeKey) !== scope) {
        localStorage.setItem(scopeKey, scope);
        // The user just chose to keep their chats: ask the browser not to clear them when it runs out of space.
        void navigator.storage?.persist?.().catch(() => { });
    }
    return await transact('readonly', entries => {
        const keys = entries.getAllKeys(namesOf(scope));
        const values = entries.getAll(namesOf(scope));
        return () => JSON.stringify(keys.result.map(([, name], index) => ({
            name,
            tag: values.result[index].tag,
            size: values.result[index].size,
            writtenAt: new Date(values.result[index].at).toISOString()
        })));
    });
}

// An entry that isn't there comes back without bytes.
export async function readPhoneCopy(scope, name) {
    return await transact('readonly', (entries, bodies) => {
        const entry = entries.get([scope, name]);
        const body = bodies.get([scope, name]);
        return () => ({ tag: entry.result?.tag, bytes: entry.result ? body.result : undefined });
    });
}

export async function writePhoneCopy(scope, name, tag, bytes) {
    return await transact('readwrite', (entries, bodies) => {
        // Checked as the transaction starts: transactions run in the order they are made, so a write that passes here
        // is always before the removal that follows the change of scope.
        if (localStorage.getItem(scopeKey) !== scope)
            return () => false;
        entries.put({ tag, size: bytes.length, at: Date.now() }, [scope, name]);
        bodies.put(bytes, [scope, name]);
        return () => true;
    });
}

export async function deletePhoneCopy(scope, names) {
    await transact('readwrite', (entries, bodies) => {
        for (const name of names) {
            entries.delete([scope, name]);
            bodies.delete([scope, name]);
        }
    });
}

export async function keepOnlyPhoneCopy(scope) {
    if (!scope) {
        if (localStorage.getItem(scopeKey) === null)
            return;
        localStorage.setItem(scopeKey, '');
        await transact('readwrite', (entries, bodies) => {
            entries.clear();
            bodies.clear();
        });
        // A removal cut short is asked for again at the next start. Another tab may have opened a scope meanwhile.
        if (localStorage.getItem(scopeKey) === '')
            localStorage.removeItem(scopeKey);
        return;
    }
    await transact('readwrite', (entries, bodies) => {
        const keys = entries.getAllKeys();
        keys.onsuccess = () => {
            for (const key of keys.result) {
                if (key[0] !== scope) {
                    entries.delete(key);
                    bodies.delete(key);
                }
            }
        };
    });
}
