import assert from 'node:assert/strict';
import { beforeEach, test } from 'node:test';

let browserHost;
let recovery;
let message;
let host;
let reloadButton;
let recoveryHome;
let reload;
let errors;
let bodyChildren;
let topLayer;
let sessionMap;
let docListeners;
let splash;

beforeEach(async t => {
    bodyChildren = [];
    topLayer = [];
    sessionMap = new Map();
    docListeners = new Map();
    const element = tagName => {
        const listeners = new Map();
        const classes = new Set();
        let value = '';
        return {
            tagName: tagName.toUpperCase(), style: {}, disabled: false, open: false,
            get value() { return value; },
            set value(text) { value = this.tagName === 'TEXTAREA' ? text.replace(/\r\n?/g, '\n') : text; },
            classList: {
                add: (...names) => names.forEach(n => classes.add(n)),
                remove: (...names) => names.forEach(n => classes.delete(n)),
                toggle: (name, force) => (force === undefined ? !classes.has(name) : force) ? classes.add(name) : classes.delete(name),
                contains: name => classes.has(name)
            },
            addEventListener: t.mock.fn((name, callback) => listeners.set(name, callback)),
            dispatch(name, event = {}) { listeners.get(name)?.(event); },
            append() {}, setAttribute() {}, select() {},
            setSelectionRange(start, end) {
                this.selectionStart = start;
                this.selectionEnd = end;
            },
            setRangeText(value, start, end) {
                this.value = this.value.slice(0, start) + value + this.value.slice(end);
            },
            focus() {
                if (this.disabled)
                    return;
                document.activeElement?.blur();
                document.activeElement = this;
                this.dispatch('focus');
            },
            blur() {
                if (document.activeElement !== this)
                    return;
                document.activeElement = undefined;
                this.dispatch('blur');
            },
            showModal: t.mock.fn(function () { this.open = true; topLayer.push(this); }),
            close() { this.open = false; topLayer = topLayer.filter(item => item !== this); },
            remove() { bodyChildren = bodyChildren.filter(item => item !== this); }
        };
    };
    recovery = Object.assign(element('dialog'), { hidden: true });
    splash = element('div');
    splash.classList.add('splash-close');
    splash.querySelector = () => ({ textContent: '' });
    message = Object.assign(element('p'), { textContent: '' });
    host = { addEventListener: t.mock.fn() };
    reloadButton = element('button');
    recoveryHome = Object.assign(element('button'), { hidden: true });
    reload = t.mock.fn();
    const elements = {
        out: host,
        'lumi-recovery': recovery,
        'lumi-recovery-message': message,
        'lumi-recovery-home': recoveryHome,
        'lumi-reload': reloadButton
    };
    const document = {
        hidden: false,
        createElement: element,
        body: { appendChild: child => bodyChildren.push(child) },
        documentElement: { dataset: {}, appendChild() {} },
        addEventListener(name, cb) {
            const list = docListeners.get(name) ?? [];
            list.push(cb);
            docListeners.set(name, list);
        },
        removeEventListener(name, cb) {
            docListeners.set(name, (docListeners.get(name) ?? []).filter(item => item !== cb));
        },
        dispatch(name) {
            for (const cb of [...(docListeners.get(name) ?? [])])
                cb();
        },
        querySelector: selector => selector === '.lumi-splash' ? splash : null,
        getElementById: id => elements[id]
    };
    const sessionStorage = {
        getItem: key => sessionMap.get(key) ?? null,
        setItem: (key, value) => sessionMap.set(key, String(value)),
        removeItem: key => sessionMap.delete(key)
    };
    for (const [name, value] of Object.entries({
        document,
        navigator: { standalone: false },
        location: { reload },
        sessionStorage
    })) {
        const original = Object.getOwnPropertyDescriptor(globalThis, name);
        Object.defineProperty(globalThis, name, { configurable: true, value });
        t.after(() => {
            if (original)
                Object.defineProperty(globalThis, name, original);
            else
                delete globalThis[name];
        });
    }
    errors = t.mock.method(console, 'error', () => {});
    browserHost = await import(`../../src/Lumi.Mobile.Browser/wwwroot/browserHost.js?case=${encodeURIComponent(t.name)}`);
});

function loseContext(tagName = 'CANVAS', isAvaloniaCanvas = true) {
    const callback = host.addEventListener.mock.calls[0].arguments[1];
    callback({
        target: {
            tagName,
            classList: { contains: name => name === 'avalonia-canvas' && isAvaloniaCanvas }
        }
    });
}

test('captures non-bubbling context loss before the renderer creates its canvas', () => {
    browserHost.configureBrowserRecovery();
    const [eventName, callback, capture] = host.addEventListener.mock.calls[0].arguments;
    assert.equal(eventName, 'webglcontextlost');
    assert.equal(typeof callback, 'function');
    assert.equal(capture, true);
    assert.equal(recovery.hidden, true);
});

test('first graphics context loss reloads automatically behind the splash without showing a dialog', () => {
    browserHost.configureBrowserRecovery();
    loseContext();
    assert.equal(reload.mock.callCount(), 1);
    assert.equal(recovery.hidden, true);
    assert.equal(splash.classList.contains('splash-close'), false);
    assert.equal(errors.mock.callCount(), 1);
});

test('graphics context loss while backgrounded waits until returning before reloading', () => {
    document.hidden = true;
    browserHost.configureBrowserRecovery();
    loseContext();
    assert.equal(reload.mock.callCount(), 0);
    assert.equal(recovery.hidden, true);
    assert.equal(splash.classList.contains('splash-close'), false);

    document.hidden = false;
    document.dispatch('visibilitychange');
    assert.equal(reload.mock.callCount(), 1);
    assert.equal(recovery.hidden, true);
});

test('repeated graphics context loss within the guard window escalates to copy-free then manual recovery', t => {
    const autoReload = t.mock.fn();
    const fallback = t.mock.fn();
    browserHost.recoverFromGraphicsLoss({ canFallbackToCopyFree: true, onReload: autoReload, onFallback: fallback });
    assert.equal(autoReload.mock.callCount(), 1);
    assert.equal(fallback.mock.callCount(), 0);
    assert.equal(recovery.hidden, true);

    browserHost.recoverFromGraphicsLoss({ canFallbackToCopyFree: true, onReload: autoReload, onFallback: fallback });
    assert.equal(autoReload.mock.callCount(), 1);
    assert.equal(fallback.mock.callCount(), 1);
    assert.equal(recovery.hidden, true);

    browserHost.recoverFromGraphicsLoss({ canFallbackToCopyFree: true, onReload: autoReload, onFallback: fallback });
    assert.equal(recovery.hidden, false);
    assert.match(message.textContent, /Reload to reconnect/);
});

test('repeated canvas context loss falls back to the manual recovery dialog without looping', () => {
    sessionMap.set('lumi.pwa.graphics-recovery.v1', JSON.stringify({ at: Date.now(), count: 1 }));
    browserHost.configureBrowserRecovery();
    loseContext();
    assert.equal(recovery.hidden, false);
    assert.match(message.textContent, /Reload to reconnect/);
    assert.equal(errors.mock.callCount(), 1);
    assert.equal(reload.mock.callCount(), 0);
});

test('graphics events from unrelated elements do not interrupt the app', () => {
    browserHost.configureBrowserRecovery();
    loseContext('DIV');
    loseContext('CANVAS', false);
    assert.equal(recovery.hidden, true);
    assert.equal(errors.mock.callCount(), 0);
});

test('runtime errors remain visible independently of the renderer-hidden startup splash', () => {
    browserHost.showBrowserRecovery('Lumi could not start: <unexpected response>');
    assert.equal(recovery.hidden, false);
    assert.equal(message.textContent, 'Lumi could not start: <unexpected response>');
    assert.equal(reload.mock.callCount(), 0);
});

test('a stopped runtime supersedes pending graphics recovery and leaves the chat list action in focus', () => {
    document.hidden = true;
    browserHost.configureBrowserRecovery();
    loseContext();
    browserHost.showRuntimeRecovery();
    browserHost.showRuntimeRecovery();
    document.hidden = false;
    document.dispatch('visibilitychange');
    loseContext();
    assert.equal(recovery.showModal.mock.callCount(), 1);
    assert.equal(recoveryHome.hidden, false);
    assert.equal(document.activeElement, recoveryHome);
    assert.equal(reload.mock.callCount(), 0);
});

test('only the explicit recovery button reloads when manual recovery is shown', () => {
    sessionMap.set('lumi.pwa.graphics-recovery.v1', JSON.stringify({ at: Date.now(), count: 1 }));
    browserHost.configureBrowserRecovery();
    loseContext();
    const [eventName, callback] = reloadButton.addEventListener.mock.calls[0].arguments;
    assert.equal(eventName, 'click');
    callback();
    assert.equal(reload.mock.callCount(), 1);
});

function showEditor(id = 1, revision = 0) {
    browserHost.showNativeTextInput(id, 0, 0, 200, 40, 0, 0, 200, 40,
        '123456', 'Pairing code', false, 6, 'numeric', 'go', false, false, false,
        true, 'Inter', 16, 400, 'normal', 24, 0, 4, 4, 4, 4, 'start', 'ltr', false, revision);
}

test('multiline fields that do not forward Enter leave rapid typing and newlines to the browser', t => {
    const keyed = t.mock.fn(async () => false);
    browserHost.configureNativeTextInputs(t.mock.fn(async () => {}), keyed, t.mock.fn());
    browserHost.showNativeTextInput(1, 0, 0, 200, 80, 0, 0, 200, 80,
        'Initial', 'Skill content', true, 0, 'text', 'enter', false, false, false,
        true, 'Inter', 16, 400, 'normal', 24, 0, 4, 4, 4, 4, 'start', 'ltr', false, 0, false);
    const prevented = t.mock.fn();
    const input = bodyChildren.find(item => item.tagName === 'TEXTAREA');
    input.dispatch('keydown', { key: 'Enter', preventDefault: prevented });
    assert.equal(keyed.mock.callCount(), 0);
    assert.equal(prevented.mock.callCount(), 0);
});

test('resizing a multiline edit from Windows preserves selection and does not report a false edit', t => {
    const changed = t.mock.fn();
    browserHost.configureNativeTextInputs(changed);
    const text = 'First line\r\nSecond line\r\nThird line';
    function show(height) {
        browserHost.showNativeTextInput(1, 0, 0, 200, height, 0, 0, 200, height,
            text, '', true, 0, 'text', 'enter', false, false, false,
            true, 'Inter', 16, 400, 'normal', 24, 0, 4, 4, 4, 4, 'start', 'ltr', false);
    }
    show(140);
    const input = bodyChildren.find(item => item.tagName === 'TEXTAREA');
    input.focus();
    input.setSelectionRange(11, 24);
    show(80);
    assert.deepEqual([input.selectionStart, input.selectionEnd], [11, 24]);
    assert.deepEqual(browserHost.getNativeTextInputSelection(1), [12, 26]);
    input.blur();
    assert.equal(changed.mock.callCount(), 0);

    browserHost.selectNativeTextInput(1, 12, 26);
    assert.deepEqual([input.selectionStart, input.selectionEnd], [11, 24]);
    input.value = input.value.slice(0, 11) + 'replacement';
    input.setSelectionRange(input.value.length, input.value.length);
    input.dispatch('input');
    assert.deepEqual(changed.mock.calls[0].arguments, [1, input.value, input.value.length, 1]);
    assert.deepEqual(browserHost.getNativeTextInputSelection(1), [input.value.length, input.value.length]);
});

test('only the composer takes pasted images, before any read, without replacing the selected draft', async t => {
    const changed = t.mock.fn();
    const pasted = t.mock.fn();
    browserHost.configureNativeTextInputs(changed, undefined, undefined, undefined, undefined, pasted);
    const show = accepts => browserHost.showNativeTextInput(7, 0, 0, 200, 80, 0, 0, 200, 80,
        'Draft', '', true, 0, 'text', 'enter', false, false, false,
        true, 'Inter', 16, 400, 'normal', 24, 0, 4, 4, 4, 4, 'start', 'ltr', false, 0, false, false, '', accepts);
    show(false);
    const input = bodyChildren.find(item => item.tagName === 'TEXTAREA');
    input.focus();
    input.setSelectionRange(1, 4);
    const image = { type: 'image/png', arrayBuffer: t.mock.fn(async () => new Uint8Array([137, 80, 78, 71]).buffer) };
    const second = { type: 'image/jpeg' };
    const preventDefault = t.mock.fn();
    const paste = (files, text = '') => input.dispatch('paste', {
        clipboardData: { files, getData: type => type === 'text/plain' ? text : '' }, preventDefault
    });
    paste([image]);
    show(true);
    paste([]);
    paste([{ type: 'application/pdf' }]);
    paste([image], 'Name\tCount\nApples\t3');
    assert.equal(preventDefault.mock.callCount(), 0);
    assert.equal(pasted.mock.callCount(), 0);
    paste([image, { type: 'text/plain' }, second]);
    assert.equal(preventDefault.mock.callCount(), 1);
    assert.deepEqual(pasted.mock.calls[0].arguments, [7, [image, second]]);
    assert.equal(image.arrayBuffer.mock.callCount(), 0);
    assert.equal(changed.mock.callCount(), 0);
    assert.deepEqual([input.value, input.selectionStart, input.selectionEnd], ['Draft', 1, 4]);
    assert.deepEqual((await browserHost.readPastedImage(image)).bytes, new Uint8Array([137, 80, 78, 71]));
    input.dispatch('paste', { clipboardData: { files: [], getData: () => '', items: [
        { kind: 'file', type: image.type, getAsFile: () => image }
    ] }, preventDefault });
    assert.deepEqual(pasted.mock.calls[1].arguments, [7, [image]]);
});

test('composer forwards Enter but leaves Shift+Enter and IME composition to the browser', t => {
    const keyed = t.mock.fn(() => true);
    browserHost.configureNativeTextInputs(t.mock.fn(), keyed, t.mock.fn());
    browserHost.showNativeTextInput(1, 0, 0, 200, 80, 0, 0, 200, 80,
        'Draft', 'Message Lumi', true, 0, 'text', 'enter', false, false, false,
        true, 'Inter', 16, 400, 'normal', 24, 0, 4, 4, 4, 4, 'start', 'ltr', false, 0, true);
    const input = bodyChildren.find(item => item.tagName === 'TEXTAREA');
    const prevented = t.mock.fn();
    input.dispatch('keydown', { key: 'Enter', shiftKey: true, preventDefault: prevented });
    input.dispatch('keydown', { key: 'Enter', isComposing: true, preventDefault: prevented });
    assert.equal(keyed.mock.callCount(), 0);
    assert.equal(prevented.mock.callCount(), 0);

    input.dispatch('keydown', { key: 'Enter', preventDefault: prevented });
    assert.equal(keyed.mock.callCount(), 1);
    assert.equal(prevented.mock.callCount(), 1);
});

test('composer completion follows native selection and composition without rewriting the draft', t => {
    const changed = t.mock.fn();
    const eligibility = t.mock.fn();
    browserHost.configureNativeTextInputs(changed, undefined, undefined, eligibility);
    browserHost.showNativeTextInput(1, 0, 0, 200, 80, 0, 0, 200, 80,
        'Review', 'Message Lumi', true, 0, 'text', 'enter', false, false, false,
        true, 'Inter', 16, 400, 'normal', 24, 0, 4, 4, 4, 4, 'start', 'ltr', false, 0, true);
    const input = bodyChildren.find(item => item.tagName === 'TEXTAREA');
    input.focus();
    input.setSelectionRange(6, 6);
    input.dispatch('selectionchange');
    assert.equal(browserHost.canCompleteNativePrompt(1, 'Review'), true);

    input.setSelectionRange(2, 6);
    assert.equal(browserHost.canCompleteNativePrompt(1, 'Review'), false, 'A tap cannot use stale eligibility.');
    document.dispatch('selectionchange');
    input.setSelectionRange(6, 6);
    input.dispatch('selectionchange');
    input.dispatch('compositionstart');
    assert.equal(browserHost.canCompleteNativePrompt(1, 'Review'), false);
    input.dispatch('compositionend');
    assert.equal(browserHost.canCompleteNativePrompt(1, 'Review'), true);
    assert.equal(browserHost.canCompleteNativePrompt(1, 'Revie'), false);

    assert.deepEqual(eligibility.mock.calls.map(call => call.arguments), [[1, true], [1, false],
        [1, true], [1, false], [1, true]]);
    assert.equal(changed.mock.callCount(), 0);
});

test('a forwarded but unhandled Enter keeps text typed before the managed answer', async t => {
    let decide;
    const changed = t.mock.fn(async () => {});
    browserHost.configureNativeTextInputs(changed, () => new Promise(resolve => { decide = resolve; }), t.mock.fn());
    browserHost.showNativeTextInput(1, 0, 0, 200, 80, 0, 0, 200, 80,
        'first', 'Message Lumi', true, 0, 'text', 'enter', false, false, false,
        true, 'Inter', 16, 400, 'normal', 24, 0, 4, 4, 4, 4, 'start', 'ltr', false, 0, true);
    const input = bodyChildren.find(item => item.tagName === 'TEXTAREA');
    input.focus();
    input.setSelectionRange(5, 5);
    const prevented = t.mock.fn();
    input.dispatch('keydown', { key: 'Enter', preventDefault: prevented });
    assert.equal(prevented.mock.callCount(), 1);
    input.value = 'firstsecond';
    input.setSelectionRange(11, 11);
    input.dispatch('input');
    decide(false);
    await Promise.resolve();
    assert.equal(input.value, 'first\nsecond');
    assert.equal(changed.mock.calls.at(-1).arguments[1], 'first\nsecond');
});

test('recovery owns focus and blocks native input callbacks and later refocusing', t => {
    const changed = t.mock.fn();
    const keyed = t.mock.fn();
    const focused = t.mock.fn();
    browserHost.configureNativeTextInputs(changed, keyed, focused);
    showEditor();
    const input = bodyChildren.find(item => item.tagName === 'INPUT');
    browserHost.focusNativeTextInput(1, 0);
    assert.equal(document.activeElement, input);
    input.dispatch('keydown', { key: 'Enter', preventDefault() {} });
    assert.equal(keyed.mock.callCount(), 1);
    changed.mock.resetCalls();
    keyed.mock.resetCalls();
    focused.mock.resetCalls();

    sessionMap.set('lumi.pwa.graphics-recovery.v1', JSON.stringify({ at: Date.now(), count: 1 }));
    browserHost.configureBrowserRecovery();
    loseContext();
    assert.equal(document.activeElement, reloadButton);
    assert.equal(input.disabled, true);
    assert.equal(topLayer.at(-1), recovery);
    input.dispatch('keydown', { key: 'Enter', preventDefault() {} });
    input.dispatch('input');
    input.dispatch('compositionend');
    showEditor();
    showEditor(2);
    browserHost.focusNativeTextInput(1, 0);
    assert.equal(document.activeElement, reloadButton);
    assert.equal(input.disabled, true);
    assert.equal(bodyChildren.filter(item => item.tagName === 'INPUT').length, 1);
    assert.equal(changed.mock.callCount(), 0);
    assert.equal(keyed.mock.callCount(), 0);
    assert.equal(focused.mock.callCount(), 0);
});

test('a starter blank is selected in the native editor, and a range past the text is clamped', t => {
    browserHost.configureNativeTextInputs(t.mock.fn(), t.mock.fn(), t.mock.fn());
    showEditor();
    const input = bodyChildren.find(item => item.tagName === 'INPUT');
    input.setSelectionRange = t.mock.fn();

    browserHost.selectNativeTextInput(1, 2, 5);
    assert.equal(document.activeElement, input);
    assert.deepEqual(input.setSelectionRange.mock.calls.at(-1).arguments, [2, 5]);

    browserHost.selectNativeTextInput(1, 4, 99);
    assert.deepEqual(input.setSelectionRange.mock.calls.at(-1).arguments, [4, 6]);

    browserHost.focusNativeTextInput(1, 3);
    assert.deepEqual(input.setSelectionRange.mock.calls.at(-1).arguments, [3, 3]);
});

test('a late layout or blur cannot overwrite text still crossing to the managed editor', async t => {
    const pending = [];
    const changed = t.mock.fn(() => new Promise(resolve => pending.push(resolve)));
    browserHost.configureNativeTextInputs(changed, undefined, undefined);
    showEditor();
    const input = bodyChildren.find(item => item.tagName === 'INPUT');
    input.focus();
    input.value = '654321';
    input.dispatch('input');
    showEditor();
    assert.equal(input.value, '654321');

    input.blur();
    assert.equal(changed.mock.calls.at(-1).arguments[1], '654321');
    assert.equal(changed.mock.callCount(), 1, 'A blur must not resend text that Send could have cleared.');

    assert.equal(browserHost.hasPendingNativeInput(), true);
    // Managed code can clear or replace the text after it sees the newest edit, even before
    // the browser receives the acknowledgement for that edit.
    showEditor(1, changed.mock.calls.at(-1).arguments[3]);
    assert.equal(input.value, '123456');
    pending[0]();
    await Promise.resolve();
    assert.equal(browserHost.hasPendingNativeInput(), false);
});

test('Escape cannot dismiss recovery and repeated failures do not reopen its modal', t => {
    sessionMap.set('lumi.pwa.graphics-recovery.v1', JSON.stringify({ at: Date.now(), count: 1 }));
    browserHost.configureBrowserRecovery();
    loseContext();
    const preventDefault = t.mock.fn();
    recovery.dispatch('cancel', { preventDefault });
    assert.equal(preventDefault.mock.callCount(), 1);
    loseContext();
    assert.equal(recovery.showModal.mock.callCount(), 1);
    assert.equal(document.activeElement, reloadButton);
});

test('explicit Reload uses the existing host recovery callback when supplied', t => {
    const recover = t.mock.fn();
    sessionMap.set('lumi.pwa.graphics-recovery.v1', JSON.stringify({ at: Date.now(), count: 1 }));
    browserHost.configureBrowserRecovery(recover);
    loseContext();
    reloadButton.dispatch('click');
    assert.equal(recover.mock.callCount(), 1);
    assert.equal(reload.mock.callCount(), 0);
});
