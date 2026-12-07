import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Lumi.Mobile.Browser/wwwroot/browserHost.js', import.meta.url), 'utf8');

function host({ canShare = true, shareError, canPlay = () => 'maybe', capture = true } = {}) {
    const blobs = new Map();
    const revoked = [];
    const clicked = [];
    const shared = [];
    const timers = [];
    const calls = [];
    const body = {
        children: [],
        appendChild(child) { this.children.push(child); child.parentNode = this; return child; }
    };
    const document = {
        documentElement: { appendChild() {} },
        body,
        addEventListener() {},
        createElement(tag) {
            const element = {
                tagName: tag, style: {}, attributes: {}, children: [],
                isConnected: true,
                contentWindow: { postMessage(data, origin) { this.message = { data, origin }; } },
                addEventListener(name, callback, options) { this[name] = callback; this[`${name}Options`] = options; },
                removeEventListener(name, callback) {
                    if (this[name] === callback)
                        delete this[name];
                },
                setAttribute(name, value) { this.attributes[name] = value; },
                appendChild(child) { this.children.push(child); child.parentNode = this; return child; },
                click() {
                    clicked.push({ tag, href: this.href, download: this.download, attached: body.children.includes(this) });
                },
                remove() {
                    calls.push(`${tag}.remove`);
                    this.parentNode?.children.splice(this.parentNode.children.indexOf(this), 1);
                    this.removed = true;
                    this.isConnected = false;
                }
            };
            if (tag === 'video' || tag === 'audio')
                Object.assign(element, {
                    canPlayType: type => canPlay(type, tag),
                    pause() { calls.push(`${tag}.pause`); },
                    load() { calls.push(`${tag}.load`); }
                });
            return element;
        }
    };
    // Only mobile browsers define the property that reflects a file input's `capture`.
    const HTMLInputElement = capture
        ? class { get capture() { return ''; } }
        : class {};
    const context = vm.createContext({
        document, Blob, File, Uint8Array, HTMLInputElement,
        URL: {
            createObjectURL(blob) {
                const url = `blob:lumi/${blobs.size}`;
                blobs.set(url, blob);
                return url;
            },
            revokeObjectURL(url) { revoked.push(url); }
        },
        navigator: {
            canShare: ({ files }) => typeof canShare === 'function' ? canShare(files[0]) : canShare,
            share({ files }) {
                shared.push(files[0]);
                return shareError ? Promise.reject(shareError) : Promise.resolve();
            }
        },
        setTimeout(callback) { timers.push(callback); },
        fetch() { throw new Error('Local file actions must not fetch after the tap.'); }
    });
    vm.runInContext(source.replace(/^export /gm, ''), context);
    return { context, document, blobs, revoked, clicked, shared, timers, calls };
}

const playerOf = preview => preview.children[0].children[0];

const bytes = new TextEncoder().encode('<!doctype html><meta charset="utf-8"><h1>Report \u05e9\u05dc\u05d5\u05dd</h1>');

test('the renderer accepts one byte payload from its parent, never messages from other frames', () => {
    const shell = readFileSync(new URL('../../src/Lumi.Mobile.Browser/wwwroot/html-preview.html', import.meta.url), 'utf8');
    let receive;
    let removed = false;
    let rendered;
    const parent = {};
    const context = vm.createContext({
        parent, Uint8Array, TextDecoder,
        addEventListener(name, callback) { assert.equal(name, 'message'); receive = callback; },
        removeEventListener(name, callback) { assert.equal(callback, receive); removed = true; },
        document: { open() {}, write(html) { rendered = html; }, close() {} }
    });
    vm.runInContext(shell.match(/<script>([\s\S]*?)<\/script>/)[1], context);
    receive({ source: {}, data: bytes });
    receive({ source: parent, data: 'not bytes' });
    assert.equal(rendered, undefined);
    assert.equal(removed, false);
    receive({ source: parent, data: bytes });
    assert.equal(rendered, new TextDecoder().decode(bytes));
    assert.equal(removed, true);
});

test('HTML reaches only the isolated renderer after it loads and is removed on close', () => {
    const h = host();
    const frame = h.context.createHtmlPreview(bytes, 'report.html');
    assert.equal(frame.tagName, 'iframe');
    assert.equal(frame.attributes.sandbox, 'allow-scripts allow-downloads');
    assert.equal(frame.referrerPolicy, 'no-referrer');
    assert.equal(frame.title, 'report.html');
    assert.equal(frame.style.width, '100%');
    assert.equal(frame.style.height, '100%');
    assert.equal(frame.src, '/app/html-preview.html');
    assert.equal(frame.contentWindow.message, undefined);
    assert.equal(frame.loadOptions.once, true);
    frame.load();
    assert.equal(frame.contentWindow.message.data, bytes);
    assert.equal(frame.contentWindow.message.origin, '*', 'the sandbox has an opaque origin');
    h.context.destroyHtmlPreview(frame);
    assert.equal(frame.src, 'about:blank');
    assert.equal(frame.removed, true);
    const unopened = h.context.createHtmlPreview(bytes, 'other.html');
    h.context.destroyHtmlPreview(unopened);
    unopened.load();
    assert.equal(unopened.contentWindow.message, undefined);
    assert.equal(h.blobs.size, 0);
});

test('a playable file opens an inline player over a typed blob of its exact bytes', async () => {
    const h = host();
    const preview = h.context.createMediaPreview(7, bytes, 'standup.M4A');
    assert.equal(preview.style.pointerEvents, 'none', 'touches beside the player still reach the pane');
    const audio = playerOf(preview);
    assert.equal(audio.tagName, 'audio');
    assert.equal(audio.controls, true);
    assert.equal(audio.preload, 'metadata');
    assert.equal(audio.attributes.playsinline, '', 'an iPhone must not jump to its full-screen player');
    assert.equal(audio.attributes['aria-label'], 'standup.M4A');
    assert.equal(audio.style.pointerEvents, 'auto');
    assert.equal(audio.src, undefined, 'some iOS releases will not play a blob assigned to src');
    const [source] = audio.children;
    assert.equal(source.tagName, 'source');
    assert.equal(source.type, 'audio/mp4');
    const blob = h.blobs.get(source.src);
    assert.equal(blob.type, 'audio/mp4');
    assert.deepEqual(new Uint8Array(await blob.arrayBuffer()), bytes);
    assert.equal(playerOf(h.context.createMediaPreview(8, bytes, 'demo.mp4')).tagName, 'video');
});

test('only a format the browser says it can play is previewed', () => {
    const asked = [];
    const h = host({ canPlay: (type, tag) => (asked.push(`${tag} ${type}`), type === 'video/mp4' ? 'maybe' : '') });
    assert.equal(h.context.canPlayMedia('demo.MP4'), true);
    assert.equal(h.context.canPlayMedia('clip.mkv'), false);
    assert.equal(h.context.canPlayMedia('standup.flac'), false);
    assert.equal(h.context.canPlayMedia('notes.txt'), false);
    assert.equal(h.context.canPlayMedia('LICENSE'), false);
    assert.deepEqual(asked, ['video video/mp4', 'video video/x-matroska', 'audio audio/flac']);
});

test('a .mov the browser reads only as MP4 plays from an untyped source, keeping its QuickTime type', async () => {
    // Edge claims no QuickTime type yet plays an H.264 .mov; a typed source would be refused unread.
    const asked = [];
    const h = host({ canPlay: (type, tag) => (asked.push(`${tag} ${type}`), type === 'video/mp4' ? 'maybe' : '') });
    assert.equal(h.context.canPlayMedia('clip.MOV'), true);
    assert.deepEqual(asked, ['video video/quicktime', 'video video/mp4']);
    const [source] = playerOf(h.context.createMediaPreview(9, bytes, 'clip.MOV')).children;
    assert.equal(source.type, undefined, 'the browser judges the bytes rather than the type');
    const blob = h.blobs.get(source.src);
    assert.equal(blob.type, 'video/quicktime');
    assert.deepEqual(new Uint8Array(await blob.arrayBuffer()), bytes);
    h.context.downloadFile(bytes, 'clip.MOV');
    assert.equal(h.blobs.get(h.clicked[0].href).type, 'video/quicktime');
    assert.equal(await h.context.shareBytes(bytes, 'clip.MOV'), 'shared');
    assert.equal(h.shared[0].type, 'video/quicktime');

    const safari = host({ canPlay: type => type === 'video/quicktime' ? 'maybe' : '' });
    assert.equal(safari.context.canPlayMedia('clip.mov'), true);
    assert.equal(playerOf(safari.context.createMediaPreview(10, bytes, 'clip.mov')).children[0].type, 'video/quicktime');
    assert.equal(host({ canPlay: () => '' }).context.canPlayMedia('clip.mov'), false);
});

test('a .mov read as MP4 is offered to another app once it fails or shows no picture', () => {
    const h = host({ canPlay: type => type === 'video/mp4' ? 'maybe' : '' });
    const failed = [];
    h.context.configureMediaPreviews(id => failed.push(id));
    const h264 = playerOf(h.context.createMediaPreview(11, bytes, 'clip.mov'));
    h264.videoWidth = 960;
    h264.loadeddata();
    // Without a decoder for its picture, an HEVC .mov would play its sound alone.
    const hevc = playerOf(h.context.createMediaPreview(12, bytes, 'iphone.mov'));
    hevc.videoWidth = 0;
    hevc.loadeddata();
    hevc.error();
    const damaged = playerOf(h.context.createMediaPreview(13, bytes, 'damaged.mov'));
    damaged.children[0].error();
    const audioOnly = playerOf(h.context.createMediaPreview(14, bytes, 'podcast.mp4'));
    audioOnly.videoWidth = 0;
    audioOnly.loadeddata?.();
    assert.deepEqual(failed, [12, 13], 'a typed file without a picture still plays its sound');
});

test('a player that fails is reported once by its id, and never after it closes', () => {
    const h = host();
    const failed = [];
    h.context.configureMediaPreviews(id => failed.push(id));
    const audio = playerOf(h.context.createMediaPreview(3, bytes, 'standup.m4a'));
    audio.children[0].error();
    audio.error();
    assert.deepEqual(failed, [3]);
    const closed = h.context.createMediaPreview(4, bytes, 'demo.mp4');
    const video = playerOf(closed);
    const source = video.children[0];
    h.context.destroyMediaPreview(closed);
    source.error();
    video.error();
    assert.deepEqual(failed, [3]);
});

test('closing a player silences it and releases its media and blob', () => {
    const h = host();
    const preview = h.context.createMediaPreview(5, bytes, 'demo.mp4');
    const video = playerOf(preview);
    const url = video.children[0].src;
    h.context.destroyMediaPreview(preview);
    assert.equal(preview.removed, true);
    assert.deepEqual(h.calls, ['div.remove', 'video.pause', 'source.remove', 'video.load'],
        'reloading without a source drops the decoded media');
    assert.equal(video.children.length, 0);
    assert.deepEqual(h.revoked, [url]);
    h.context.destroyMediaPreview(preview);
    assert.deepEqual(h.revoked, [url], 'a second close does nothing');
});

test('a tap or key on the player stays with it, never pressing the app beneath, but Escape and shortcuts still reach the app', () => {
    const h = host();
    const video = playerOf(h.context.createMediaPreview(6, bytes, 'demo.mp4'));
    const reachesApp = (type, init = {}) => {
        let stopped = false;
        let prevented = false;
        video[type]({
            type, ...init,
            stopPropagation() { stopped = true; },
            preventDefault() { prevented = true; }
        });
        assert.equal(prevented, false, `the player still handles its own ${type}`);
        return !stopped;
    };
    for (const type of ['pointerdown', 'pointermove', 'pointerup', 'pointercancel', 'wheel'])
        assert.equal(reachesApp(type, { pointerType: 'touch' }), false, type);
    for (const type of ['keydown', 'keyup']) {
        assert.equal(reachesApp(type, { key: ' ' }), false, `${type} Space`);
        assert.equal(reachesApp(type, { key: 'ArrowRight' }), false, `${type} ArrowRight`);
        assert.equal(reachesApp(type, { key: 'Shift' }), false, `${type} Shift`);
        assert.equal(reachesApp(type, { key: 'Escape' }), true, `${type} Escape`);
        assert.equal(reachesApp(type, { key: 'k', ctrlKey: true }), true, `${type} Ctrl+K`);
        assert.equal(reachesApp(type, { key: 'k', metaKey: true }), true, `${type} Cmd+K`);
    }
    assert.equal(reachesApp('keyup', { key: 'Control' }), true, 'the app sees Ctrl released, as it saw it pressed');
    assert.equal(reachesApp('keyup', { key: 'Meta' }), true);
});

test('download preserves exact bytes and name', async () => {
    const h = host();
    h.context.downloadFile(bytes, 'my report.HTML');
    const download = h.clicked[0];
    assert.equal(download.download, 'my report.HTML');
    const blob = h.blobs.get(download.href);
    assert.equal(blob.type, 'text/html');
    assert.deepEqual(new Uint8Array(await blob.arrayBuffer()), bytes);
    assert.equal(h.revoked.length, 0, 'the browser must have time to consume the download');
    h.timers[0]();
    assert.deepEqual(h.revoked, [download.href]);
});

test('sharing calls the native sheet synchronously, with original HTML bytes, type and name', async () => {
    const h = host();
    const result = h.context.shareBytes(bytes, 'report.htm');
    assert.equal(h.shared.length, 1, 'no fetch or await may consume the user activation first');
    assert.equal(await result, 'shared');
    assert.equal(h.shared[0].name, 'report.htm');
    assert.equal(h.shared[0].type, 'text/html');
    assert.deepEqual(new Uint8Array(await h.shared[0].arrayBuffer()), bytes);
    assert.equal(h.blobs.size, 0, 'sharing bytes needs no temporary URL');
});

test('the share button respects the browser file-type restriction, not just image support', async () => {
    const h = host({ canShare: file => file.type === 'image/png' });
    assert.equal(h.context.canShareFiles(), true);
    assert.equal(h.context.canShareFile('report.html'), false);
    assert.equal(await h.context.shareBytes(bytes, 'report.html'), 'unsupported');
    assert.equal(h.shared.length, 0);
    h.context.downloadFile(bytes, 'report.html');
    assert.equal(h.clicked.length, 1, 'Download remains available');
});

test('cancelling the share sheet is distinct from a failed handoff', async () => {
    for (const [name, result] of [['AbortError', 'cancelled'], ['NotAllowedError', 'failed']]) {
        const h = host({ shareError: { name } });
        assert.equal(await h.context.shareBytes(bytes, 'report.html'), result);
    }
});

const jpeg = new Uint8Array([0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46, 0xff, 0xd9]);

test('Take photo is offered only where the browser hands a file input to the camera', () => {
    assert.equal(host({ capture: true }).context.canTakePhoto(), true);
    assert.equal(host({ capture: false }).context.canTakePhoto(), false, 'a desktop browser would only show a file picker');
});

test('the camera opens within the tap, and its photo comes back with its bytes, named as a phone names it', async () => {
    const h = host();
    const photo = h.context.takePhoto();
    assert.equal(h.clicked.length, 1, 'no await may come before the click and consume the user activation');
    const [input] = h.document.body.children;
    assert.equal(input.tagName, 'input');
    assert.equal(input.type, 'file');
    assert.equal(input.accept, 'image/*');
    assert.equal(input.attributes.capture, 'environment', 'the rear camera, not a file picker');
    assert.equal(h.clicked[0].attached, true, 'iOS Safari reports a choice only for an attached input');
    assert.equal(input.style.position, 'fixed', 'kept off-screen rather than hidden');

    input.files = [new File([jpeg], 'image.jpg', { type: 'image/jpeg', lastModified: 1 })];
    input.change();
    const file = await photo;
    assert.match(file.name, /^IMG_\d{8}_\d{6}\.jpg$/);
    assert.equal(file.type, 'image/jpeg');
    assert.deepEqual(new Uint8Array(await file.arrayBuffer()), jpeg);
    assert.equal(input.removed, true);
    assert.equal(input.change, undefined);
    assert.equal(input.cancel, undefined);
    assert.equal(h.document.body.children.length, 0);

    // A browser that names its shot by a bare number or not at all still gets the photo's own extension.
    const numbered = host();
    const unnamed = numbered.context.takePhoto();
    numbered.document.body.children[0].files = [new File([jpeg], 'blob', { type: 'image/heic' })];
    numbered.document.body.children[0].change();
    assert.match((await unnamed).name, /^IMG_\d{8}_\d{6}\.heic$/);
});

test('backing out of the camera attaches nothing and leaves nothing behind', async () => {
    const h = host();
    const photo = h.context.takePhoto();
    const [input] = h.document.body.children;
    input.cancel();
    assert.equal(await photo, null);
    assert.equal(input.removed, true);
    assert.equal(input.change, undefined);

    // A change without a file is no photo either.
    const empty = host();
    const nothing = empty.context.takePhoto();
    empty.document.body.children[0].files = [];
    empty.document.body.children[0].change();
    assert.equal(await nothing, null);
    assert.equal(empty.document.body.children.length, 0);
});

test('a photo is read a slice at a time straight into managed memory, and each slice is released', async () => {
    const h = host();
    const view = length => ({
        length, bytes: new Uint8Array(length), disposed: false,
        set(source, offset = 0) { this.bytes.set(source, offset); },
        dispose() { this.disposed = true; }
    });
    const file = new File([jpeg], 'IMG_20261207_175238.jpg', { type: 'image/jpeg' });
    const middle = view(4);
    assert.equal(await h.context.readFileInto(file, 2, middle), 4);
    assert.deepEqual(middle.bytes, jpeg.slice(2, 6));
    assert.equal(middle.disposed, true);
    const tail = view(16);
    assert.equal(await h.context.readFileInto(file, 8, tail), jpeg.length - 8, 'the last slice is only what is left');
    assert.deepEqual(tail.bytes.slice(0, 4), jpeg.slice(8));

    const failed = view(4);
    const gone = { slice: () => ({ arrayBuffer: () => Promise.reject(new Error('The file is no longer readable.')) }) };
    await assert.rejects(h.context.readFileInto(gone, 0, failed), /no longer readable/);
    assert.equal(failed.disposed, true, 'managed memory is released even when the read fails');
});
