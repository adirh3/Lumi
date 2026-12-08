using System;
using System.Text.Encodings.Web;
using System.Threading;

namespace Lumi.Services;

/// <summary>The same document registry and resolver are used by every numbered browser operation.</summary>
internal static class BrowserDomScript
{
    internal const long NodesPerScope = 1_000_000;
    internal const long MaxScope = 9_007_199_253 - 1;
    private static long _nextScope;

    internal static string Build(
        string operation, string? target = null, string? value = null, int limit = 50,
        bool preferDialog = true)
    {
        var scope = Interlocked.Increment(ref _nextScope);
        if (scope > MaxScope)
            throw new InvalidOperationException("Browser element reference scopes exhausted.");
        return "(() => {\n" + WellFormedFunction + "\nreturn wellFormed((() => {\nconst scope = " + scope +
            ";\nconst operation = " + Quote(operation) +
            ";\nconst target = " + Quote(target ?? "") +
            ";\nconst value = " + Quote(value ?? "") +
            ";\nconst limit = " + Math.Clamp(limit, 1, 50) +
            ";\nconst preferDialog = " + (preferDialog ? "true" : "false") + ";\n" + Body + "\n})());\n})()";
    }

    // WebView2 never answers a script (or a DevTools Runtime.evaluate) whose result holds a lone UTF-16
    // surrogate: the call stays pending forever while the page keeps running. Page text is truncated
    // with slice(), which can cut an emoji in half, so every result is made well-formed first.
    // Valid pairs are matched first so no lookbehind is needed: WebKitGTK before 2.40 can't parse one.
    internal const string WellFormedFunction = """
        const wellFormed = value => typeof value === 'string'
            ? value.replace(/[\uD800-\uDBFF][\uDC00-\uDFFF]|[\uD800-\uDFFF]/g, found => found.length === 2 ? found : '\uFFFD')
            : Array.isArray(value) ? value.map(wellFormed)
            : value && typeof value === 'object'
                ? Object.fromEntries(Object.entries(value).map(([key, item]) => [key, wellFormed(item)]))
                : value;
        """;

    private static string Quote(string value) => "\"" + JavaScriptEncoder.Default.Encode(value) + "\"";

    private const string Body = """
        const ok = message => ({ok:true, message});
        const fail = message => ({ok:false, message});
        const pending = message => ({ok:false, message, pending:true});
        class AutomationError extends Error {}
        const norm = s => String(s || '').replace(/\s+/g, ' ').trim();
        const selector = 'a[href],button,input,select,textarea,summary,[role="button"],[role="link"],[role="tab"],[role="menuitem"],[role="radio"],[role="checkbox"],[role="switch"],[role="combobox"],[role="option"],[role="gridcell"],[role="spinbutton"],[role="slider"],[onclick],[tabindex],[contenteditable],[data-tooltip]';
        const clickSelector = 'a[href],button,summary,input[type="button"],input[type="submit"],input[type="reset"],input[type="image"],input[type="checkbox"],input[type="radio"],[role="button"],[role="link"],[role="tab"],[role="menuitem"],[role="radio"],[role="checkbox"],[role="switch"],[role="option"]';
        const dialogSelector = 'dialog[open],[role="dialog"],[aria-modal="true"]';
        const fieldSelector = 'input,select,textarea,[contenteditable="true"],[role="textbox"],[role="combobox"]';
        const optionSelector = '[role="option"],[role="menuitem"],[role="listitem"],li[data-value],li[class*="option"],div[class*="option"],div[class*="Option"],span[class*="option"]';
        const visible = el => {
            if (!el || !el.isConnected || el.ownerDocument !== document || el.closest('[hidden],[inert]')) return false;
            const box = el.getBoundingClientRect();
            if (box.width <= 0 || box.height <= 0) return false;
            for (let node = el; node && node.nodeType === 1; node = node.parentElement) {
                const style = getComputedStyle(node);
                if (style.display === 'none' || style.visibility === 'hidden' || style.visibility === 'collapse' || style.opacity === '0') return false;
            }
            return true;
        };
        const slot = Symbol.for('lumi.browser.elements.v1');
        let registry = document[slot];
        if (!registry) {
            registry = {scope, next:0, ids:new WeakMap(), nodes:new Map(), secrets:new Set()};
            Object.defineProperty(document, slot, {value:registry, configurable:true});
            // A restored document gets new references, even though its JS heap survived navigation.
            const restored = event => {
                if (!event.persisted) return;
                if (document[slot] === registry) delete document[slot];
                removeEventListener('pageshow', restored);
            };
            addEventListener('pageshow', restored);
        }
        const rememberSecrets = () => {
            for (const el of document.querySelectorAll('input[type="password"]')) {
                if (el.value) registry.secrets.add(el.value);
            }
        };
        const redact = text => {
            let result = String(text ?? '');
            for (const secret of [...registry.secrets].sort((a,b) => b.length-a.length))
                if (secret) result = result.split(secret).join('[redacted]');
            return result;
        };
        const errorText = error => error instanceof AutomationError
            ? redact(error.message) : 'The page action failed; it was not retried.';
        const id = el => {
            let number = registry.ids.get(el);
            if (!number) {
                if (registry.next >= 999999) throw new AutomationError('Element reference capacity exhausted.');
                number = registry.scope * 1000000 + (++registry.next);
                registry.ids.set(el, number);
                registry.nodes.set(String(number), new WeakRef(el));
            }
            return number;
        };
        const roots = () => [...document.querySelectorAll(dialogSelector)].filter(visible).reverse().concat(document);
        const collect = (query = selector) => {
            const seen = new Set(), elements = [];
            for (const root of roots()) for (const el of root.querySelectorAll(query)) {
                if (seen.has(el) || !visible(el)) continue;
                seen.add(el); id(el); elements.push(el);
            }
            return elements;
        };
        const label = el => norm([...el.labels || []].map(l => l.innerText || l.textContent).join(' '));
        const searchable = el => [el.tagName, el.type, el.name, el.id, el.placeholder,
            el.getAttribute('aria-label'), el.getAttribute('role'), el.getAttribute('data-tooltip'),
            el.title, el.href, label(el), el.type === 'password' ? '' : el.textContent].map(norm);
        const describe = el => {
            const type = el.tagName === 'INPUT' ? 'input[' + el.type + ']' :
                el.getAttribute('role') || (el.tagName === 'A' ? 'link' : el.tagName.toLowerCase());
            const name = el.name || el.id || el.placeholder || '';
            const text = el.type === 'password' ? '' : norm(el.textContent);
            let line = '[' + id(el) + '] ' + type;
            if (text) line += ' text="' + redact(text).slice(0,80) + '"';
            if (name) line += ' name="' + redact(name).slice(0,80) + '"';
            const aria = el.getAttribute('aria-label'), tip = el.getAttribute('data-tooltip') || el.title;
            if (aria) line += ' aria="' + redact(aria).slice(0,80) + '"';
            if (label(el)) line += ' label="' + redact(label(el)).slice(0,80) + '"';
            if (tip) line += ' tooltip="' + redact(tip).slice(0,80) + '"';
            if (el.href) line += ' -> ' + redact(el.href).slice(0,200);
            if (el.closest(dialogSelector)) line += ' [dialog]';
            return line;
        };
        const resolve = (query, fieldsOnly = false, forClick = false) => {
            query = String(query).trim();
            if (/^#?\d+$/.test(query)) {
                const key = query.replace(/^#/, '');
                const el = registry.nodes.get(key)?.deref();
                if (!el || !el.isConnected || el.ownerDocument !== document)
                    throw new AutomationError('Stale or unknown element reference; observe the current tab again.');
                if (!visible(el)) throw new AutomationError('The referenced element is no longer visible.');
                return el;
            }
            if (!query) throw new AutomationError('A target is required.');
            const all = collect();
            const candidates = fieldsOnly ? all.filter(el => el.matches(fieldSelector)) :
                forClick ? all.filter(el => el.matches(clickSelector)).concat(all.filter(el => !el.matches(clickSelector))) : all;
            // A valid CSS locator still observes the same dialog/visibility ordering.
            try {
                for (const root of roots()) for (const el of root.querySelectorAll(query)) {
                    if (visible(el)) { id(el); return el; }
                }
            } catch {}
            const lower = query.toLowerCase();
            if (forClick) {
                for (const exact of [true, false]) for (const el of candidates) {
                    const text = [el.getAttribute('aria-label'), el.getAttribute('data-tooltip'),
                        el.title, label(el), el.textContent,
                        ['button','submit','reset'].includes(el.type) ? el.value : ''].map(norm);
                    if (text.some(s => exact ? s.toLowerCase() === lower : s.toLowerCase().includes(lower)))
                        return el;
                }
            }
            for (const exact of [true, false]) for (const el of candidates) {
                if (searchable(el).some(s => exact ? s.toLowerCase() === lower : s.toLowerCase().includes(lower)))
                    return el;
            }
            throw new AutomationError('No matching visible element found.');
        };
        const editable = (el, writing = false) => {
            if (!visible(el)) throw new AutomationError('The element is no longer visible.');
            if (el.disabled || el.matches(':disabled') || (writing && el.readOnly) || el.getAttribute('aria-disabled') === 'true')
                throw new AutomationError('The element is disabled or read-only.');
        };
        const invalid = el => el.getAttribute('aria-invalid') === 'true' || el.validity?.valid === false;
        const validation = el => {
            if (el.type === 'password') return invalid(el) ? 'Password field is invalid.' : '';
            let message = el.validationMessage || '';
            if (!message && el.getAttribute('aria-invalid') === 'true') {
                message = (el.getAttribute('aria-describedby') || '').split(/\s+/)
                    .map(key => document.getElementById(key)?.textContent || '').join(' ');
            }
            return redact(norm(message));
        };
        const nativeSet = (el, property, next) => {
            const prototype = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype :
                el.tagName === 'SELECT' ? HTMLSelectElement.prototype : HTMLInputElement.prototype;
            const setter = Object.getOwnPropertyDescriptor(prototype, property)?.set;
            if (!setter) throw new AutomationError('This element does not support setting a value.');
            const previous = el[property];
            setter.call(el, next);
            el._valueTracker?.setValue(String(previous));
        };
        const validateEdit = (edit, checkValidity = true) => {
            const el = edit.node.deref();
            if (!el?.isConnected || el.ownerDocument !== document) throw new AutomationError('The field was replaced during editing; observe it again.');
            if (el[edit.property] !== edit.expected) throw new AutomationError('The field did not retain the requested value.');
            if (checkValidity && edit.checkValidity && invalid(el)) throw new AutomationError(validation(el) || 'The field is invalid.');
        };
        const setValue = (el, next, checkValidity = true) => {
            editable(el, true);
            const text = String(next);
            if (el.type === 'password' && text) registry.secrets.add(text);
            if (el.type === 'file') throw new AutomationError('Use upload for file inputs.');
            el.scrollIntoView({block:'nearest',inline:'nearest',behavior:'instant'});
            el.focus({preventScroll:true});
            let property = 'value', expected = el.tagName === 'TEXTAREA' ? text.replace(/\r\n?/g, '\n') : text;
            if (el.type === 'checkbox' || el.type === 'radio') {
                if (![true,false,'true','false','on','off'].includes(next)) throw new AutomationError('Checkbox/radio value must be true or false.');
                const want = next === true || next === 'true' || next === 'on';
                property = 'checked'; expected = want;
                if (el.checked !== want) el.click();
            } else if (el.tagName === 'SELECT') {
                const options = [...el.options];
                const option = options.find(o => o.value === text || norm(o.text).toLowerCase() === text.toLowerCase())
                    || (text ? options.find(o => norm(o.text).toLowerCase().includes(text.toLowerCase())) : null);
                if (!checkValidity && text === '') {
                    nativeSet(el, 'value', '');
                } else {
                    if (!option || option.disabled || option.parentElement?.disabled) throw new AutomationError('The requested option is missing or disabled.');
                    expected = option.value;
                    nativeSet(el, 'value', option.value);
                }
            } else if (el.isContentEditable) {
                property = 'textContent';
                el.textContent = text;
            } else if (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA') {
                if (['button','submit','reset','image','hidden'].includes(el.type)) throw new AutomationError('The element is not an editable field.');
                nativeSet(el, 'value', text);
            } else throw new AutomationError('The element is not an editable field.');
            if (property !== 'checked') {
                el.dispatchEvent(new InputEvent('input', {bubbles:true, data:text, inputType:'insertText'}));
                el.dispatchEvent(new Event('change', {bubbles:true}));
            }
            let blurNotified = false;
            const onBlur = () => { blurNotified = true; };
            el.addEventListener('blur', onBlur, {capture:true, once:true});
            try { el.blur(); }
            finally { el.removeEventListener('blur', onBlur, true); }
            // An unfocused WebView can change logical focus without notifying page validation.
            if (!blurNotified) el.dispatchEvent(new FocusEvent('blur', {bubbles:true}));
            const edit = {node:new WeakRef(el), property, expected, checkValidity};
            registry.edited.push(edit);
            // Coordinated fills may be temporarily invalid until the other fields are updated.
            validateEdit(edit, operation !== 'fill');
            // Keep blur-driven validation while preserving ordinary type-then-Enter continuation.
            if (document.activeElement === document.body && visible(el)) el.focus({preventScroll:true});
        };
        // Web apps often lock the page and scroll an inner panel instead, so scrolling follows what a mouse
        // wheel at the center of the view would move, and reports what actually moved.
        const html = document.documentElement, page = document.scrollingElement;
        const flatParent = node => node.assignedSlot || node.parentElement || node.getRootNode?.().host || null;
        // While the root's overflow is visible, the body's overflow applies to the viewport instead.
        const propagates = () => {
            if (!document.body) return false;
            const style = getComputedStyle(html);
            return style.overflowX === 'visible' && style.overflowY === 'visible';
        };
        const viewportScrolls = () => !['hidden','clip'].includes(getComputedStyle(propagates() ? document.body : html).overflowY);
        const isScroller = el => !!el && el.nodeType === 1 && el !== html && el !== page &&
            !(el === document.body && propagates()) && el.scrollHeight - el.clientHeight > 1 &&
            ['auto','scroll','overlay'].includes(getComputedStyle(el).overflowY);
        // A column-reverse list starts at its bottom, where scrollTop is 0; it goes negative upward.
        const offset = el => {
            if (el === page) return el.scrollTop;
            const style = getComputedStyle(el);
            return style.display.endsWith('flex') && style.flexDirection === 'column-reverse'
                ? el.scrollTop + el.scrollHeight - el.clientHeight : el.scrollTop;
        };
        const room = (el, down) => down ? el.scrollHeight - el.clientHeight - offset(el) : offset(el);
        const span = el => 'showing ' + Math.round(offset(el)) + '-' + Math.round(offset(el) + el.clientHeight) +
            ' of ' + Math.round(el.scrollHeight) + ' px';
        const scrollName = el => {
            if (el === page) return 'the page';
            let name = el.tagName.toLowerCase();
            if (el.id) name += '#' + el.id.slice(0,40);
            else if (typeof el.className === 'string' && el.className.trim())
                name += '.' + el.className.trim().split(/\s+/)[0].slice(0,40);
            const aria = norm(el.getAttribute('aria-label')).slice(0,40);
            if (aria) name += ' "' + aria + '"';
            return 'the panel ' + redact(name);
        };
        const visibleArea = el => {
            if (el === page) return innerWidth * innerHeight;
            const box = el.getBoundingClientRect();
            return Math.max(0, Math.min(box.right, innerWidth) - Math.max(box.left, 0)) *
                Math.max(0, Math.min(box.bottom, innerHeight) - Math.max(box.top, 0));
        };
        const centerChain = () => {
            const x = innerWidth / 2, y = innerHeight / 2, chain = [];
            let hit = null;
            try {
                hit = document.elementFromPoint(x, y);
                while (hit?.shadowRoot) {
                    const inner = hit.shadowRoot.elementFromPoint(x, y);
                    if (!inner || inner === hit) break;
                    hit = inner;
                }
            } catch {}
            for (let node = hit; node; node = flatParent(node)) if (node.nodeType === 1) chain.push(node);
            return chain;
        };
        // Innermost substantial scroller under the center first, then outward, then smaller ones under it.
        const scrollTargets = () => {
            const candidates = centerChain().filter(isScroller);
            if (page && viewportScrolls() && page.scrollHeight - page.clientHeight > 1) candidates.push(page);
            // The center can sit on an overlay or a gap; then fall back to the largest visible panel.
            if (Math.max(0, ...candidates.map(visibleArea)) < innerWidth * innerHeight / 4) {
                let best = null, bestArea = 0;
                for (const el of document.querySelectorAll('*')) {
                    if (el.scrollHeight - el.clientHeight <= 1 || !isScroller(el) || !visible(el)) continue;
                    const area = visibleArea(el);
                    if (area > bestArea) { best = el; bestArea = area; }
                }
                if (best && !candidates.includes(best)) candidates.push(best);
            }
            const areas = candidates.map(visibleArea), largest = Math.max(0, ...areas);
            const first = Math.max(0, areas.findIndex(area => area >= largest / 2));
            return candidates.slice(first).concat(candidates.slice(0, first).reverse());
        };
        const scrolledNow = () => {
            if (Math.abs(scrollY) > 0.5) return true;
            const last = registry.scroller?.deref();
            if (last?.isConnected && Math.abs(last.scrollTop) > 0.5) return true;
            return centerChain().some(el => Math.abs(el.scrollTop) > 0.5);
        };
        // The bands of the viewport, [top, bottom], where the box of an element can be on screen (outer) and where its
        // content can be (inner).
        const bands = new Map();
        const bandsOf = el => {
            let edges = bands.get(el);
            if (edges) return edges;
            const style = getComputedStyle(el);
            edges = {outer: style.position === 'fixed' ? [0, innerHeight] : band(flatParent(el))};
            edges.inner = edges.outer;
            // Overflow clips the content of a box to its client area. An inline box does not clip, and the client area of
            // an element inside an <svg> does not describe what the drawing clips, so neither narrows the band.
            if (style.overflowY !== 'visible' && style.display !== 'inline' && style.display !== 'contents'
                && !el.ownerSVGElement) {
                const top = el.getBoundingClientRect().top + el.clientTop;
                edges.inner = [Math.max(edges.outer[0], top), Math.min(edges.outer[1], top + el.clientHeight)];
            }
            bands.set(el, edges);
            return edges;
        };
        // The band where the content of a node can be on screen; the content of the page can be anywhere in the viewport.
        const band = node => !node || node.nodeType !== 1 || node === html || node === document.body
            ? [0, innerHeight] : bandsOf(node).inner;
        // 0 when an element is on screen, 1 when it is below the view, 2 when it is scrolled out above it.
        const screenRank = el => {
            const box = el.getBoundingClientRect(), [top, bottom] = bandsOf(el).outer;
            return box.bottom <= top + 0.5 ? 2 : box.top >= bottom - 0.5 ? 1 : 0;
        };
        // Rendered text in document order, first what is on screen, then what is below it; what is scrolled out above
        // its container is left out.
        const textFromView = () => {
            if (!document.body) return '';
            const shown = [], below = [], range = document.createRange();
            let shownLength = 0, belowLength = 0;
            const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {acceptNode: node => {
                if (node.nodeType === 3) return NodeFilter.FILTER_ACCEPT;
                if (['SCRIPT','STYLE','NOSCRIPT','TEMPLATE'].includes(node.tagName)) return NodeFilter.FILTER_REJECT;
                const box = node.getBoundingClientRect();
                if (!box.width && !box.height)
                    return getComputedStyle(node).display === 'none' ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_SKIP;
                const [top, bottom] = bandsOf(node).outer;
                // Once enough text from below the view is kept, boxes that start below it are left out.
                if (box.top >= bottom - 0.5) return belowLength < 1600 ? NodeFilter.FILTER_SKIP : NodeFilter.FILTER_REJECT;
                if (box.height <= 0 || box.bottom > top + 0.5) return NodeFilter.FILTER_SKIP;
                // A box that does not clip its content can end above the screen while its content goes on below.
                return getComputedStyle(node).overflowY === 'visible' && box.top + node.clientTop + node.scrollHeight > top + 0.5
                    ? NodeFilter.FILTER_SKIP : NodeFilter.FILTER_REJECT;
            }});
            // Collapsed whitespace has no box; the next character that has one stands in for it.
            const glyphBox = (node, i) => {
                for (const end = Math.min(node.length, i + 64); i < end; i++) {
                    range.setStart(node, i);
                    range.setEnd(node, i + 1);
                    const box = range.getBoundingClientRect();
                    if (box.width || box.height) return box;
                }
                return null;
            };
            // One text node can hold a whole document, so where it crosses an edge is found by bisection.
            const firstPast = (node, past) => {
                let start = 0, end = node.length;
                while (start < end) {
                    const middle = (start + end) >> 1;
                    if (past(glyphBox(node, middle))) end = middle; else start = middle + 1;
                }
                return start;
            };
            // The budgets count text as the preview shows it; a long text node is cut well past what it can show.
            const keep = (list, text, from, to) => {
                const piece = norm(text.slice(from, Math.min(to, from + 16000)));
                if (piece) list.push(piece);
                return piece ? piece.length + 1 : 0;
            };
            for (let node = walker.nextNode(); node && shownLength < 1600; node = walker.nextNode()) {
                const text = node.nodeValue;
                if (!/\S/.test(text)) continue;
                if (node.parentElement && getComputedStyle(node.parentElement).visibility !== 'visible') continue;
                range.selectNodeContents(node);
                const box = range.getBoundingClientRect(), [top, bottom] = band(node.assignedSlot || node.parentElement);
                if (!box.width && !box.height || box.bottom <= top + 0.5) continue;
                if (box.top >= bottom - 0.5) {
                    if (belowLength < 1600) belowLength += keep(below, text, 0, text.length);
                    continue;
                }
                const start = box.top < top + 0.5 ? firstPast(node, glyph => !glyph || glyph.bottom > top + 0.5) : 0;
                const stop = box.bottom > bottom - 0.5
                    ? Math.max(start, firstPast(node, glyph => !!glyph && glyph.top >= bottom - 0.5)) : text.length;
                shownLength += keep(shown, text, start, stop);
                if (stop < text.length && belowLength < 1600) belowLength += keep(below, text, stop, text.length);
            }
            return shown.concat(below).join(' ');
        };
        try {
            rememberSecrets();
            if (['type','clear','select','fill'].includes(operation)) registry.edited = [];
            if (operation === 'validate_edits') {
                const edits = registry.edited || [];
                for (let i = 0; i < edits.length; i++) {
                    try { validateEdit(edits[i]); }
                    catch (error) {
                        if (value !== 'fill') throw error;
                        return fail('Fill validation failed at field ' + (i+1) + ': ' + errorText(error) +
                            '\nCompleted fields: ' + edits.length + '; unexecuted fields: 0');
                    }
                }
                return ok('Edited fields retained their values.');
            }
            if (operation === 'ready') {
                if (document.readyState === 'loading' || !document.body)
                    return pending('The document is still loading.');
                return ok('Document ready.');
            }
            if (operation === 'select_option') {
                const dropdown = registry.dropdown, opener = dropdown?.el.deref();
                if (!opener?.isConnected) return fail('The dropdown was removed or the document changed.');
                const containers = (dropdown.controlled || '').split(/\s+/).map(key => document.getElementById(key)).filter(Boolean);
                const all = collect(optionSelector);
                const options = containers.length ? all.filter(el => containers.some(root => root.contains(el))) :
                    all.filter(el => !dropdown.visibleBefore.has(el));
                const matches = el => [norm(el.textContent), norm(el.getAttribute('data-value'))].map(s => s.toLowerCase());
                const lower = value.toLowerCase();
                const option = options.find(el => matches(el).includes(lower)) || options.find(el => matches(el).some(s => s.includes(lower)));
                if (!option) return pending('Waiting for the requested option.');
                editable(option);
                const description = describe(option);
                delete registry.dropdown;
                option.click();
                return ok('Selected ' + description);
            }
            if (operation === 'scroll') {
                const down = target !== 'up', amount = Math.max(1, Math.abs(parseInt(value, 10) || 500));
                const order = scrollTargets();
                for (const el of order) {
                    if (room(el, down) <= 1) continue;
                    const before = offset(el), delta = down ? amount : -amount;
                    try { el.scrollBy({top:delta, behavior:'instant'}); }
                    catch {
                        // Without 'instant', a smooth scroll-behavior would move it only after it is measured.
                        const owner = el === page ? html : el, inline = owner.getAttribute('style');
                        owner.style.scrollBehavior = 'auto';
                        el.scrollTop += delta;
                        if (inline === null) owner.removeAttribute('style'); else owner.setAttribute('style', inline);
                    }
                    const moved = Math.abs(offset(el) - before);
                    if (moved <= 0.5) continue;
                    registry.scroller = el === page ? null : new WeakRef(el);
                    return ok('Scrolled ' + (down ? 'down ' : 'up ') + Math.round(moved) + ' px in ' + scrollName(el) +
                        '; now ' + span(el) + '.' + (room(el, down) > 1 ? '' : down ? ' Reached the bottom.' : ' Reached the top.'));
                }
                if (!order.length) return ok('Nothing scrolled: ' + (page && page.scrollHeight - page.clientHeight > 1
                    ? 'the page has scrolling turned off and no visible panel can scroll.'
                    : 'neither the page nor a visible panel is scrollable.'));
                const primary = order[0];
                return ok('Nothing scrolled: ' + scrollName(primary) + (room(primary, down) > 1 ? ' did not move'
                    : ' is already at the ' + (down ? 'bottom' : 'top')) + ' (' + span(primary) + ').');
            }
            if (operation === 'look' || operation === 'find') {
                const all = collect();
                // Once scrolled, what is on screen comes first, then what is below it, then what is scrolled out above,
                // and the preview starts at the current position.
                const scrolled = operation === 'look' && scrolledNow();
                const ranks = scrolled ? new Map(all.map(el => [el, screenRank(el)])) : null;
                const ordered = scrolled ? all.slice().sort((a, b) => ranks.get(a) - ranks.get(b)) : all;
                let matching;
                if (operation === 'look') {
                    matching = ordered.filter(el => !target || searchable(el).join(' ').toLowerCase().includes(target.toLowerCase())).slice(0,limit);
                } else {
                    const tokens = norm(target).toLowerCase().split(/\s+/).filter(Boolean);
                    matching = all.map((el, order) => {
                        const parts = searchable(el).map(s => s.toLowerCase());
                        let score = tokens.reduce((sum,t) => sum + (parts.some(p => p === t) ? 50 : parts.some(p => p.includes(t)) ? 12 : 0), 0);
                        if (score > 0 && preferDialog && el.closest(dialogSelector)) score += 2;
                        return {el, order, score};
                    }).filter(it => tokens.length === 0 || it.score > 0)
                        .sort((a,b) => b.score-a.score || a.order-b.order).slice(0,limit).map(it => it.el);
                }
                let output = 'Page: ' + redact(document.title) + '\nURL: ' + redact(location.href) +
                    '\nReadiness: ' + (document.readyState === 'loading' ? 'document loading' : 'DOM available') +
                    '; visibility: ' + document.visibilityState + (all.length ? '' : '; no interactive elements yet') +
                    '\n\n--- Elements ---\n' + (matching.map(describe).join('\n') || '(no matching elements)') +
                    '\n(' + matching.length + ' shown)';
                if (operation === 'look') {
                    const fromView = scrolled ? redact(norm(textFromView())).slice(0,1500) : '';
                    output += fromView ? '\n\n--- Text Preview (from the current scroll position) ---\n' + fromView
                        : '\n\n--- Text Preview ---\n' + redact(norm(document.body?.innerText)).slice(0,1500);
                }
                return ok(output);
            }
            if (operation === 'read_form') {
                const fields = collect().filter(el => el.matches(fieldSelector));
                const lines = fields.map(el => {
                    const value = el.type === 'password' ? '[redacted]' :
                        el.type === 'checkbox' || el.type === 'radio' ? (el.checked ? 'checked' : 'unchecked') :
                        el.tagName === 'SELECT' ? el.selectedOptions?.[0]?.text || '' :
                        el.isContentEditable ? el.textContent : el.value || '';
                    return describe(el) + ' value="' + redact(value).slice(0,120) + '"' +
                        (el.required || el.getAttribute('aria-required') === 'true' ? ' [required]' : '') +
                        (invalid(el) ? ' [invalid]' : '') + (validation(el) ? ' error="' + validation(el).slice(0,160) + '"' : '');
                });
                const errors = [...new Set(collect('[role="alert"],[class*="error"],[class*="Error"]')
                    .map(el => redact(norm(el.textContent))).filter(text => text && text.length < 200))];
                return ok('Form fields (' + fields.length + '):\n' + lines.join('\n') +
                    (errors.length ? '\n\nPage errors:\n' + errors.join('\n') : ''));
            }
            if (operation === 'fill') {
                let fields;
                try { fields = JSON.parse(value); } catch { return fail('Invalid JSON for fill.'); }
                if (!fields || Array.isArray(fields) || typeof fields !== 'object' || !Object.keys(fields).length)
                    return fail('Fill requires a nonempty object of field identifiers and values.');
                const entries = Object.entries(fields), results = [];
                for (const [key, next] of entries) {
                    try { if (resolve(key, true).type === 'password' && next) registry.secrets.add(String(next)); } catch {}
                }
                for (let i = 0; i < entries.length; i++) {
                    try {
                        const [key, next] = entries[i];
                        if (next === null || !['string','number','boolean'].includes(typeof next)) throw new AutomationError('Field values must be strings, numbers, or booleans.');
                        const el = resolve(key, true);
                        setValue(el, next);
                        results.push('Filled ' + describe(el) + (el.type === 'password' ? ' value="[redacted]"' : ''));
                    } catch (error) {
                        return fail('Fill stopped at field ' + (i+1) + ': ' + errorText(error) +
                            '\nCompleted fields: ' + results.length + '; unexecuted fields: ' + (entries.length-i-1) +
                            (results.length ? '\n' + results.join('\n') : ''));
                    }
                }
                return ok('Filled ' + results.length + ' fields.');
            }
            if (operation === 'press') {
                const el = value ? resolve(value) : document.activeElement || document.body;
                if (!el) return fail('No active element.');
                editable(el); el.focus();
                const options = {key:target, code:target, bubbles:true, cancelable:true};
                const proceed = el.dispatchEvent(new KeyboardEvent('keydown', options));
                el.dispatchEvent(new KeyboardEvent('keypress', options));
                el.dispatchEvent(new KeyboardEvent('keyup', options));
                if (proceed && target.toLowerCase() === 'enter' && el.form) el.form.requestSubmit();
                return ok('Pressed key.');
            }
            let el;
            try { el = resolve(target, ['type','clear'].includes(operation === 'probe' ? value : operation),
                operation === 'click' || operation === 'probe' && value === 'click'); }
            catch (error) {
                if (['wait','probe'].includes(operation) && error instanceof AutomationError && !/^#?\d+$/.test(target.trim()))
                    return pending('Waiting for a matching visible element.');
                throw error;
            }
            if (['probe','wait'].includes(operation) &&
                (el.disabled || el.matches(':disabled') || el.getAttribute('aria-disabled') === 'true'))
                return pending('Waiting for the target to become enabled.');
            if (operation === 'wait') return ok('Element ready: ' + describe(el));
            editable(el, operation === 'probe' && ['type','clear'].includes(value));
            if (operation === 'probe') return ok('Target ready.');
            if (operation === 'click') {
                if (el.type === 'file') return fail('Use upload to attach files without opening a native dialog.');
                const description = describe(el);
                el.focus(); el.click();
                return ok('Clicked ' + description);
            }
            if (operation === 'type' || operation === 'clear') {
                setValue(el, operation === 'clear' ? (el.type === 'checkbox' ? false : '') : value, operation !== 'clear');
                return ok((operation === 'clear' ? 'Cleared ' : 'Typed into ') + describe(el) +
                    (el.type === 'password' ? ' value="[redacted]"' : ''));
            }
            if (operation === 'select') {
                if (el.tagName === 'SELECT') { setValue(el,value); return ok('Selected option in ' + describe(el)); }
                if (el.type === 'file') return fail('Use upload for file inputs.');
                const declaresDropdown = el.getAttribute('role') === 'combobox' || el.hasAttribute('aria-haspopup');
                if (!declaresDropdown && el.form && ['submit','reset','image'].includes(el.type))
                    return fail('Target is a form action, not a dropdown; no action was executed.');
                const controlled = el.getAttribute('aria-controls') || el.getAttribute('aria-owns') || '';
                // Without an owned list, unrelated options already on the page are not this menu.
                registry.dropdown = {el:new WeakRef(el), controlled, visibleBefore:new WeakSet(collect(optionSelector))};
                el.focus(); el.click();
                return pending('Dropdown opened; waiting for the requested option.');
            }
            return fail('Unsupported DOM operation.');
        } catch (error) {
            return fail(errorText(error));
        }
        """;
}
