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
        class AmbiguousTarget extends AutomationError {}
        const norm = s => String(s || '').replace(/\s+/g, ' ').trim();
        const selector = 'a[href],button,input,select,textarea,summary,[role="button"],[role="link"],[role="tab"],[role="menuitem"],[role="radio"],[role="checkbox"],[role="switch"],[role="combobox"],[role="option"],[role="gridcell"],[role="spinbutton"],[role="slider"],[onclick],[tabindex],[contenteditable],[data-tooltip]';
        const clickSelector = 'a[href],button,summary,input[type="button"],input[type="submit"],input[type="reset"],input[type="image"],input[type="checkbox"],input[type="radio"],[role="button"],[role="link"],[role="tab"],[role="menuitem"],[role="radio"],[role="checkbox"],[role="switch"],[role="option"]';
        const dialogSelector = 'dialog[open],[role="dialog"],[aria-modal="true"]';
        const fieldSelector = 'input,select,textarea,[contenteditable="true"],[role="textbox"],[role="combobox"]';
        const optionSelector = '[role="option"],[role="menuitem"],[role="listitem"],li[data-value],li[class*="option"],div[class*="option"],div[class*="Option"],span[class*="option"]';
        // The boxes measured here, so a look that orders elements by where they are does not measure each one again.
        const boxes = new Map();
        const visible = el => {
            if (!el || !el.isConnected || el.ownerDocument !== document || el.closest('[hidden],[inert]')) return false;
            const box = el.getBoundingClientRect();
            boxes.set(el, box);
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
        const rememberSecrets = (root = document) => {
            for (const el of root.querySelectorAll('input[type="password"]')) {
                if (el.value) registry.secrets.add(el.value);
            }
        };
        // The document's query cannot see a password typed in a shadow root, so before a call first redacts any text,
        // it also remembers the passwords of every open root, and they are redacted wherever they show. A call that
        // redacts nothing, such as a wait still polling for its target, skips the walk.
        let shadowSecrets = false;
        const secrets = () => {
            if (!shadowSecrets) {
                shadowSecrets = true;
                const trees = [document];
                while (trees.length) for (const el of trees.pop().querySelectorAll('*'))
                    if (el.shadowRoot) { rememberSecrets(el.shadowRoot); trees.push(el.shadowRoot); }
            }
            return registry.secrets;
        };
        const redact = (text, prepare = String) => {
            let result = prepare(text ?? '');
            for (const secret of [...secrets()].map(prepare).sort((a,b) => b.length-a.length))
                if (secret) result = result.split(secret).join('[redacted]');
            return result;
        };
        // Normalizing the text and the secrets alike finds a secret the page splits with line breaks or no-break
        // spaces whole, in one pass, so a shorter value stored while it was typed cannot break it up first.
        const safe = text => redact(text, norm);
        // The numbers an ambiguous target lists hold no page text, and redacting a numeric password could garble them.
        const errorText = error => error instanceof AmbiguousTarget ? error.message :
            error instanceof AutomationError ? redact(error.message) : 'The page action failed; it was not retried.';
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
        // innerText stops at shadow roots, and inside one it skips what a slot shows, so text a component renders
        // there (GitHub's relative-time writes "1h ago" in its shadow root) would be lost. Elements that host or hold
        // one are read in flat-tree order, each plain subtree still by innerText; the second value is the same walk's
        // DOM text, hidden text included. Past 512 nested walks an element is read as a plain one, so a page built
        // that deep cannot exhaust the stack.
        // Look and find read each row of a list again after its container, and resolving a target compares each
        // candidate in up to four passes, so answers are kept: which elements hold a shadow root for the whole call,
        // their text only while looking, finding or resolving a target, since an action may then change it.
        const holdsShadow = new Map();
        const shadowy = node => {
            if (!holdsShadow.has(node)) {
                const nodes = [node, ...node.getElementsByTagName('*')];
                for (const el of nodes) holdsShadow.set(el, holdsShadow.get(el) || !!el.shadowRoot || el instanceof HTMLSlotElement);
                for (let i = nodes.length - 1; i > 0; i--) if (holdsShadow.get(nodes[i])) holdsShadow.set(nodes[i].parentElement, true);
            }
            return holdsShadow.get(node);
        };
        let textCache, depth = 0;
        const plain = node => depth > 512 || !shadowy(node);
        const rendered = el => {
            let result = textCache?.get(el);
            if (result) return result;
            if (plain(el)) result = [el.innerText ?? '', el.textContent];
            else {
                let text = '', dom = '';
                const walk = (node, live) => {
                    depth++;
                    const shown = live && getComputedStyle(node).visibility === 'visible';
                    const assigned = node instanceof HTMLSlotElement ? node.assignedNodes({flatten:true}) : [];
                    for (const child of assigned.length ? assigned : (node.shadowRoot || node).childNodes) {
                        if (child.nodeType === 3) { dom += child.data; if (shown) text += child.data; }
                        else if (child.nodeType === 1 && child.localName !== 'style' && child.localName !== 'script') {
                            const display = live ? getComputedStyle(child).display : 'none';
                            if (display === 'none') { if (!plain(child)) walk(child, false); else dom += child.textContent; continue; }
                            const gap = child.localName === 'br' || !/^(inline|contents)/.test(display) ? '\n' : '';
                            const [inner, all] = rendered(child);
                            text += gap + inner + gap; dom += all;
                        }
                    }
                    depth--;
                };
                walk(el, true);
                result = [text, dom];
            }
            textCache?.set(el, result);
            return result;
        };
        const searchable = el => [el.tagName, el.type, el.name, el.id, el.placeholder,
            el.getAttribute('aria-label'), el.getAttribute('role'), el.getAttribute('data-tooltip'),
            el.title, el.href, label(el), ...(el.type === 'password' ? [] : [rendered(el)[0], el.textContent])].map(norm);
        // In a copied target ' … ' stands for the words clip cut: its parts appear in order, and an exact match
        // starts with the first and ends with the last. Text and query are lowercase.
        const matchesText = (text, query, exact) => {
            const parts = query.split(' … ');
            if (parts.length === 1) return exact ? text === query : text.includes(query);
            let at = 0;
            for (const part of parts) {
                const found = text.indexOf(part, at);
                if (found < 0) return false;
                at = found + part.length;
            }
            return !exact || text.startsWith(parts[0]) && text.endsWith(parts[parts.length - 1]);
        };
        // A target is first matched as written, so a label the page itself writes with ' … ' finds its own element;
        // only when no element shows it does ' … ' stand for cut words. Unrelated elements can share a shortened
        // text, so then none is picked and their numbers are listed instead; an element and those inside it that
        // show the same text count as one. Each reader returns an element's texts.
        const pick = (candidates, readers, query, ambiguous) => {
            const memo = readers.map(() => new Map());
            const texts = (el, i) => {
                let result = memo[i].get(el);
                if (!result) memo[i].set(el, result = readers[i](el).map(s => s.toLowerCase()));
                return result;
            };
            for (let i = 0; i < readers.length; i++) for (const exact of [true, false]) {
                const found = candidates.find(el => texts(el, i).some(s => exact ? s === query : s.includes(query)));
                if (found) return found;
            }
            if (!query.includes(' … ')) return null;
            // ' … ' then stands for the words clip cut from a value an element's line shows, so the target has to be
            // that whole value. Sharing the words around ' … ' is not enough, nor is holding the target: a longer
            // label can start and end with those words or show the target inside its own text, and a wait for a label
            // the page writes with ' … ' would settle on it. A line is read only for an element whose texts hold the
            // target's words in order, so a wait that finds none redacts nothing.
            const lines = new Map();
            const shows = el => {
                let values = lines.get(el);
                if (!values) lines.set(el, values = shownValues(el).map(([, value]) => value.toLowerCase()));
                return values.includes(query);
            };
            for (let i = 0; i < readers.length; i++) for (const exact of [true, false]) {
                const found = candidates.filter(el => texts(el, i).some(s => matchesText(s, query, exact)) && shows(el));
                if (!found.length) continue;
                const inside = new Set();
                for (const el of found) for (let up = el.parentElement; up && !inside.has(up); up = up.parentElement) inside.add(up);
                const leaves = found.filter(el => !inside.has(el));
                if (leaves.length === 1) return found[0];
                throw new AmbiguousTarget(ambiguous(leaves.slice(0, 5).map(el => '[' + id(el) + ']').join(', ') +
                    (leaves.length > 5 ? ', …' : '')));
            }
            return null;
        };
        // The look filter follows the same order: when elements show the filter as written, only they are listed, so
        // a label the page writes with ' … ' doesn't bring in longer ones; otherwise ' … ' stands for cut words. A
        // filter only narrows a list, so it keeps every element whose texts hold those words in order, where an
        // action needs its line to show the target as a whole value.
        const withText = (elements, filter) => {
            if (!filter) return elements;
            const query = filter.toLowerCase(), texts = elements.map(el => searchable(el).join(' ').toLowerCase());
            const shown = elements.filter((el, i) => texts[i].includes(query));
            return shown.length ? shown : elements.filter((el, i) => matchesText(texts[i], query, false));
        };
        // Long text keeps its start and its end, cut at word boundaries and joined by an ellipsis, so the
        // status, date or price that ends a row stays visible. The result is never longer than max.
        const clip = (text, max) => {
            if (text.length <= max) return text;
            const tail = Math.round((max - 3) * 0.4), head = max - 3 - tail;
            let end = head, start = text.length - tail;
            const space = text.lastIndexOf(' ', end);
            if (space > head * 0.6) end = space;
            // Half an emoji would show as U+FFFD, which a copied target cannot match, so no cut splits one.
            else if (/[\uD800-\uDBFF]/.test(text[end - 1])) end--;
            // A start ending with the page's own ' …' would read as the cut and break the copied target.
            while (end > 1 && text.endsWith(' …', end)) end -= 2;
            // The kept end starts on a whole word, using the room the start gave up or skipping a fragment.
            if (text[start - 1] !== ' ') {
                const before = text.lastIndexOf(' ', start - 1), after = text.indexOf(' ', start);
                if (before >= 0 && start - 1 - before <= head - end) start = before + 1;
                else if (after >= 0 && after < start + tail * 0.4) start = after + 1;
                else if (/[\uDC00-\uDFFF]/.test(text[start])) start++;
            }
            return text.slice(0, end) + ' … ' + text.slice(start);
        };
        // An element's line shows its text, its name and the attributes that add to them, each cut by clip. A copied
        // target is compared with these values, so the line and the target read them from here.
        const shownValues = el => {
            // Rendered text keeps the word breaks that textContent glues together ("Issues26"), leaves hidden
            // text out and includes what components render in shadow roots. Elements that render none (a
            // textarea, SVG) keep their DOM text, and so does an element whose DOM text holds a typed password
            // more often than its rendered text: rendering split, hid or restyled it past redaction.
            const [view, raw] = rendered(el).map(norm);
            const text = el.type === 'password' ? '' : clip([...secrets()].map(norm).some(secret =>
                secret && raw.split(secret).length > view.split(secret).length) ? safe(raw) : safe(view) || safe(raw), 100);
            const name = el.name || el.id || el.placeholder, values = [];
            if (text) values.push(['text', text]);
            if (name) values.push(['name', clip(safe(name), 80)]);
            // An attribute that only repeats what the line already shows costs tokens and says nothing new.
            const shown = [text.toLowerCase()];
            for (const [key, value] of [['aria', el.getAttribute('aria-label')], ['label', label(el)],
                ['tooltip', el.getAttribute('data-tooltip') || el.title]]) {
                const clean = safe(value);
                if (!clean || shown.some(part => part.includes(clean.toLowerCase()))) continue;
                const clipped = clip(clean, 80);
                shown.push(clipped.toLowerCase());
                values.push([key, clipped]);
            }
            return values;
        };
        const describe = el => {
            const type = el.tagName === 'INPUT' ? 'input[' + el.type + ']' :
                el.getAttribute('role') || (el.tagName === 'A' ? 'link' : el.tagName.toLowerCase());
            let line = '[' + id(el) + '] ' + type;
            for (const [key, value] of shownValues(el)) line += ' ' + key + '="' + value + '"';
            if (el.href) line += ' -> ' + redact(el.href).slice(0,200);
            if (el.closest(dialogSelector)) line += ' [dialog]';
            return line;
        };
        const resolveTarget = (query, fieldsOnly = false, forClick = false) => {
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
            const clickText = el => [el.getAttribute('aria-label'), el.getAttribute('data-tooltip'),
                el.title, label(el), rendered(el)[0], el.textContent,
                ['button','submit','reset'].includes(el.type) ? el.value : ''].map(norm);
            const found = pick(candidates, forClick ? [clickText, searchable] : [searchable], query.toLowerCase(),
                refs => 'More than one element shows this shortened text, so none was used: ' + refs + '. Target the one you mean by its number.');
            if (!found) throw new AutomationError('No matching visible element found.');
            return found;
        };
        const resolve = (...args) => {
            textCache = new Map();
            try { return resolveTarget(...args); } finally { textCache = undefined; }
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
        // The viewport, and per element the part of it where its content can be seen: overflow clips content to the
        // client area, and the clips around the box an element is placed in clip the element too.
        const view = {left:0, top:0, right:innerWidth, bottom:innerHeight};
        const area = clip => Math.max(0, clip.right - clip.left) * Math.max(0, clip.bottom - clip.top);
        const meets = (box, clip) => Math.min(box.right, clip.right) - Math.max(box.left, clip.left) > 0.5 &&
            Math.min(box.bottom, clip.bottom) - Math.max(box.top, clip.top) > 0.5;
        const clips = new Map();
        const clipIn = node => {
            if (!node || node.nodeType !== 1 || node === html || node === document.body) return view;
            let clip = clips.get(node);
            if (clip) return clip;
            const style = getComputedStyle(node);
            clip = outerClip(node, style);
            // An inline box does not clip, and the client area of an element inside an <svg> does not describe what the
            // drawing clips, so neither narrows the clip.
            if ((style.overflowX !== 'visible' || style.overflowY !== 'visible') && style.display !== 'inline' &&
                style.display !== 'contents' && !node.ownerSVGElement) {
                const box = boxes.get(node) || node.getBoundingClientRect();
                const left = box.left + node.clientLeft, top = box.top + node.clientTop;
                clip = {left:clip.left, top:clip.top, right:clip.right, bottom:clip.bottom};
                if (style.overflowX !== 'visible') {
                    clip.left = Math.max(clip.left, left);
                    clip.right = Math.min(clip.right, left + node.clientWidth);
                }
                if (style.overflowY !== 'visible') {
                    clip.top = Math.max(clip.top, top);
                    clip.bottom = Math.min(clip.bottom, top + node.clientHeight);
                }
            }
            clips.set(node, clip);
            return clip;
        };
        // The box an element is placed in, which also takes the wheel it does not use. A fixed one, such as a modal dialog,
        // is placed only in the viewport, so nothing on the page holds it. An absolute one is placed in the nearest ancestor
        // that contains it (positioned, transformed or contained), across shadow roots, which offsetParent does not follow.
        const transforms = ['transform','translate','rotate','scale','perspective','offsetPath','filter','backdropFilter'];
        const hinted = /(^|, )(transform|translate|rotate|scale|perspective|(backdrop-)?filter|position|contain|offset-path)(,|$)/;
        const holdsAbsolute = style => style.display !== 'contents' && (style.position !== 'static' ||
            transforms.some(key => (style[key] || 'none') !== 'none') || style.transformStyle === 'preserve-3d' ||
            hinted.test(style.willChange) || /layout|paint|strict|content/.test(style.contain || '') ||
            (style.contentVisibility || 'visible') !== 'visible');
        const containerOf = (el, style = getComputedStyle(el)) => {
            if (style.position === 'fixed') return null;
            if (style.position !== 'absolute') return flatParent(el);
            let node = flatParent(el);
            while (node && node !== html && !holdsAbsolute(getComputedStyle(node))) node = flatParent(node);
            return node === html ? null : node;
        };
        // Where an element itself can be seen: what the clips around the box it is placed in leave of the viewport.
        const outerClip = (el, style) => clipIn(containerOf(el, style));
        const hitAt = (x, y) => {
            let hit = null;
            try {
                hit = document.elementFromPoint(x, y);
                while (hit?.shadowRoot) {
                    const inner = hit.shadowRoot.elementFromPoint(x, y);
                    if (!inner || inner === hit) break;
                    hit = inner;
                }
            } catch {}
            return hit;
        };
        const centerChain = () => {
            const chain = [];
            for (let node = hitAt(innerWidth / 2, innerHeight / 2); node; node = containerOf(node))
                if (node.nodeType === 1) chain.push(node);
            return chain;
        };
        // How much of a panel can be seen and reached: what the clips around it leave of its client area, less the share
        // that something else covers at a few points of it.
        const reachableArea = el => {
            const clip = clipIn(el), width = clip.right - clip.left, height = clip.bottom - clip.top;
            if (width <= 0 || height <= 0) return 0;
            let hits = 0;
            for (const [x, y] of [[.5,.5], [.2,.2], [.8,.2], [.2,.8], [.8,.8]]) {
                for (let node = hitAt(clip.left + width * x, clip.top + height * y); node; node = containerOf(node))
                    if (node === el) { hits++; break; }
            }
            return width * height * hits / 5;
        };
        // An overscroll-behavior of contain or none on a box that clips its overflow, even one with nothing to scroll, keeps
        // the wheel from passing on to the panels and the page around it.
        const contains = el => {
            if (!(el instanceof HTMLElement) || el === html || el === page || el === document.body && propagates()) return false;
            const style = getComputedStyle(el), clipped = side => !['visible','clip'].includes(side);
            return /contain|none/.test(style.overscrollBehaviorY || '') && style.display !== 'inline' &&
                style.display !== 'contents' && (clipped(style.overflowX) || clipped(style.overflowY));
        };
        // Innermost substantial scroller under the center first, then outward, then smaller ones under it. When the center is
        // in a box fixed to the view, such as a modal dialog, which is in front of the page and of any panel behind it, the
        // panels in that box are weighed only against each other and all come before the page, as the wheel scrolls them first.
        // Nothing past the first box around the center that contains overscroll is scrolled, as the wheel does not reach it.
        const scrollTargets = () => {
            const areas = new Map(), held = [], chain = centerChain(), outer = chain[chain.length - 1];
            let box = outer && getComputedStyle(outer).position === 'fixed' ? outer : null, backdrop = false;
            if (box) {
                // The wheel does not scroll the box from outside the inner edge of its border, so from its border or its
                // backdrop, such as that of a modal dialog, but goes to the page, so the page comes first. The hit there is
                // the box itself, or content the box clips under its border, which runs on under a border the box scrolls
                // past. Its scrollbar, inside that edge, does scroll it.
                const edge = box.getBoundingClientRect(), x = innerWidth / 2, y = innerHeight / 2;
                const style = getComputedStyle(box), border = side => parseFloat(style['border' + side + 'Width']) || 0;
                const inside = x >= edge.left + border('Left') && x < edge.right - border('Right') &&
                    y >= edge.top + border('Top') && y < edge.bottom - border('Bottom');
                const clips = style.overflowX !== 'visible' || style.overflowY !== 'visible';
                if (!inside && (chain[0] === box || clips)) { box = null; backdrop = true; }
            }
            // From a backdrop the wheel goes to the page, past the box.
            const bound = backdrop ? null : chain.find(contains), reach = bound ? chain.indexOf(bound) : chain.length;
            chain.forEach((el, i) => { if (isScroller(el)) i <= reach ? areas.set(el, area(clipIn(el))) : held.push(el); });
            const inBox = el => { for (let node = el; node; node = flatParent(node)) if (node === box) return true; return false; };
            if (page && viewportScrolls() && page.scrollHeight - page.clientHeight > 1) {
                if (bound) held.push(page); else areas.set(page, area(view));
            }
            // The center can sit on an overlay or a gap; then fall back to the largest panel that can be seen and reached,
            // inside the box that contains overscroll if there is one, as scrolling such a panel does not cross that box.
            if (Math.max(0, ...areas.values()) < area(view) / 4) {
                let best = null, bestArea = 0;
                for (const el of document.querySelectorAll('*')) {
                    if (el.scrollHeight - el.clientHeight <= 1 || areas.has(el) || !isScroller(el) ||
                        bound && !within(el, bound) || area(clipIn(el)) <= bestArea || !visible(el)) continue;
                    const size = reachableArea(el);
                    if (size > bestArea) { best = el; bestArea = size; }
                }
                if (best) areas.set(best, bestArea);
            }
            // A panel that is clipped out of view is left alone, so either something on screen moves or nothing does.
            const candidates = [...areas.keys()].filter(el => areas.get(el) > 0);
            const front = box ? candidates.filter(inBox) : backdrop && candidates.includes(page) ? [page] : [];
            const pool = front.length ? front : candidates;
            const largest = Math.max(0, ...pool.map(el => areas.get(el)));
            const first = Math.max(0, pool.findIndex(el => areas.get(el) >= largest / 2));
            const order = pool.slice(first).concat(pool.slice(0, first).reverse(), candidates.filter(el => !pool.includes(el)));
            return {order, bound, held};
        };
        // Whether a box on screen is found, level by level, so the panels of a layout come before the long lists in them. A
        // box off screen is not entered, unless it is above the view and what runs on past it without being clipped, such as
        // the content of a body as tall as the view that the document scrolled past, reaches into the view; one with no
        // size, such as a wrapper of positioned content, is unless it is not displayed. Past the budget, the panels under the
        // center of the view are checked, and, when the center is in a box fixed to the view, such as a veil, those near the
        // middle of each edge of the view too, where a drawer is docked.
        const panelOnScreen = found => {
            const queue = document.body ? [document.body] : [], limit = 2000;
            const add = children => { for (const child of children) { if (queue.length > limit) return; queue.push(child); } };
            for (let i = 0; i < queue.length; i++) {
                if (i === limit) {
                    const chain = centerChain(), outer = chain[chain.length - 1], seen = new Set(chain);
                    if (chain.some(found)) return true;
                    if (!outer || getComputedStyle(outer).position !== 'fixed') return false;
                    const x = innerWidth / 2, y = innerHeight / 2;
                    return [[innerWidth - 48, y], [48, y], [x, innerHeight - 48], [x, 48]].some(([left, top]) => {
                        for (let node = hitAt(left, top); node && !seen.has(node); node = containerOf(node)) {
                            seen.add(node);
                            if (found(node)) return true;
                        }
                        return false;
                    });
                }
                const el = queue[i], box = boxes.get(el) || el.getBoundingClientRect();
                if (box.width > 0 && box.height > 0) {
                    if (!meets(box, view)) {
                        if (box.bottom > 0.5 || !el.firstElementChild && !el.shadowRoot ||
                            !meets({left:box.left, top:box.top, right:box.right, bottom:box.top + el.scrollHeight}, view) ||
                            getComputedStyle(el).overflowY !== 'visible') continue;
                    } else if (found(el)) return true;
                } else if (!el.firstElementChild && !el.shadowRoot || getComputedStyle(el).display === 'none') continue;
                add(el.children);
                if (el.shadowRoot) add(el.shadowRoot.children);
            }
            return false;
        };
        // Whether what is on screen is scrolled: the page, the panel scrolled last, any panel around a control on screen, or
        // any other panel on screen, such as a text-only one that the page scrolled itself. The panel found is kept.
        let moved = null;
        const scrolledNow = all => {
            if (Math.abs(scrollY) > 0.5) return true;
            const scrolled = el => {
                if (Math.abs(el.scrollTop) <= 0.5 || area(clipIn(el)) <= 0) return false;
                moved = el;
                return true;
            };
            const last = registry.scroller?.deref();
            if (last?.isConnected && scrolled(last)) return true;
            const seen = new Set();
            for (const el of all) {
                if (!meets(boxes.get(el) || el.getBoundingClientRect(), view)) continue;
                for (let node = el; node?.nodeType === 1 && node !== html && !seen.has(node); node = flatParent(node)) {
                    seen.add(node);
                    if (scrolled(node)) return true;
                }
            }
            return panelOnScreen(scrolled);
        };
        // 0 when an element is on screen, 1 when it is below or beside the view, 2 when it is scrolled out above it.
        const screenRank = el => {
            const box = boxes.get(el) || el.getBoundingClientRect();
            if (box.bottom <= 0.5) return 2;
            if (!meets(box, view)) return 1;
            const clip = outerClip(el);
            return meets(box, clip) ? 0 : box.bottom <= clip.top + 0.5 ? 2 : 1;
        };
        // Something in front, such as a modal dialog or a drawer over a veil, can cover what is on screen; what it covers
        // comes last. It is looked for only where something is likely in front: a modal dialog is open, a panel that moved
        // is in front (see frontOf), the panel scrolled last is in a box fixed over part of the view, or the first control
        // on screen outside a dialog is covered. What is in such a dialog or panel counts as shown, unless that covered
        // control is in it, and what holds it is not covered as a whole. Elsewhere an element is covered when what is hit
        // at the center of the part of it that can be seen, and at its corners, is neither in it nor around it, and lies
        // in a layer of its own: positioned, below what holds them both. A modal dialog, or a box that holds all of that
        // part, covers it from its center alone. A corner where nothing is hit, as happens within half a pixel of the
        // edge of the view, is passed over. Where it is looked for only because a panel that moved is in front, what
        // does not meet that panel is not covered, and is not hit, unless something veils the view around it (see
        // veiled) or the first control on screen outside it is covered. Past a budget of hits, an element is left
        // unchecked: it counts as shown, after what was found shown, and so does the text it holds.
        let cover = null;
        const within = (node, outer) => {
            for (; node; node = flatParent(node)) if (node === outer) return true;
            return false;
        };
        const isModal = el => { try { return el.matches(':modal'); } catch { return false; } };
        const covered = el => {
            if (!cover || cover.front && (!cover.partly && within(el, cover.front) || within(cover.front, el))) return false;
            let result = cover.seen.get(el);
            if (result !== undefined) return result;
            const box = boxes.get(el) || el.getBoundingClientRect();
            if (cover.edge && !meets(box, cover.edge)) { cover.seen.set(el, false); return false; }
            const clip = outerClip(el);
            const left = Math.max(box.left, clip.left), top = Math.max(box.top, clip.top);
            const right = Math.min(box.right, clip.right), bottom = Math.min(box.bottom, clip.bottom);
            result = right - left > 0.5 && bottom - top > 0.5 && getComputedStyle(el).pointerEvents !== 'none';
            const around = new Set();
            for (let node = el; result && node; node = flatParent(node)) around.add(node);
            const layered = hit => {
                for (let node = hit; node && !around.has(node); node = flatParent(node))
                    if (node.nodeType === 1 && getComputedStyle(node).position !== 'static') return true;
                return false;
            };
            for (const [x, y] of [[.5,.5], [.1,.1], [.9,.1], [.1,.9], [.9,.9]]) {
                if (!result) break;
                if (cover.hits-- <= 0) { cover.unchecked.add(el); return false; }
                const hit = hitAt(left + (right - left) * x, top + (bottom - top) * y);
                if (!hit && x !== .5) continue;
                result = !!hit && !around.has(hit) && !within(hit, el) && layered(hit);
                if (!result || x !== .5) continue;
                const over = hit.getBoundingClientRect();
                if (isModal(hit) || over.left <= left && over.top <= top && over.right >= right && over.bottom >= bottom) break;
            }
            cover.unchecked.delete(el);
            cover.seen.set(el, result);
            return result;
        };
        // A panel that moved is in front when the box it is placed in is fixed to the view and the center of the part of it
        // that can be seen shows it. What is in front is then its own layer: the nearest box around it, itself included,
        // that is absolute or fixed, or stacked by a z-index, so a drawer placed in a region that also holds what is behind
        // it is in front, and not the region, and so is all of a drawer whose body scrolls between its header and footer in
        // a box that is only relative, transformed or contained. Where that layer covers nine tenths of the view, like a
        // wrapper that spans it, the box inside it that covers less, or the panel itself, is in front.
        const frontOf = panel => {
            if (!panel?.isConnected) return null;
            const chain = [];
            for (let node = panel; node; node = containerOf(node)) chain.push(node);
            if (getComputedStyle(chain[chain.length - 1]).position !== 'fixed') return null;
            const clip = clipIn(panel);
            if (area(clip) <= 0) return null;
            if (!within(hitAt((clip.left + clip.right) / 2, (clip.top + clip.bottom) / 2), panel)) return null;
            const layered = style => style.display !== 'contents' && (/^(absolute|fixed)$/.test(style.position) ||
                style.zIndex !== 'auto');
            let i = 0;
            while (i < chain.length - 1 && !layered(getComputedStyle(chain[i]))) i++;
            for (; i > 0; i--) if (area(inView(chain[i].getBoundingClientRect())) < area(view) * 0.9) break;
            return chain[i];
        };
        const inView = box => ({left:Math.max(box.left, 0), top:Math.max(box.top, 0), right:Math.min(box.right, innerWidth),
            bottom:Math.min(box.bottom, innerHeight)});
        // Whether something veils the view around a layer in front, as the backdrop of a drawer does: at the middle of a band
        // of the view that the layer leaves, what is hit is held in a positioned box that covers a quarter of the view or more
        // and lies over something it does not hold or, when it holds nothing with a box but the layer, over nothing. What is
        // hit is looked for inside shadow roots, as in hitAt, so a veil a web component holds is found.
        const veiled = layer => {
            const {left, top, right, bottom} = inView(layer.getBoundingClientRect()), wide = innerWidth, high = innerHeight;
            const spots = [[left, left / 2, high / 2], [wide - right, (right + wide) / 2, high / 2],
                [top, wide / 2, top / 2], [high - bottom, wide / 2, (bottom + high) / 2]];
            const big = node => getComputedStyle(node).position !== 'static' &&
                area(inView(node.getBoundingClientRect())) >= area(view) / 4;
            const bare = node => [...node.children].every(child =>
                within(layer, child) || area(child.getBoundingClientRect()) <= 0);
            return spots.some(([band, x, y]) => {
                if (band < 1) return false;
                let stack = [];
                try {
                    stack = document.elementsFromPoint(x, y);
                    while (stack[0]?.shadowRoot) {
                        const inner = stack[0].shadowRoot.elementsFromPoint(x, y);
                        if (!inner.length || inner[0] === stack[0]) break;
                        stack = inner;
                    }
                } catch {}
                if (!stack.length || within(stack[0], layer)) return false;
                const below = stack.find(el => !within(stack[0], el));
                for (let node = stack[0]; node?.nodeType === 1 && node !== html && node !== document.body &&
                    !(below && within(below, node)); node = flatParent(node))
                    if (big(node) && (below || bare(node))) return true;
                return false;
            });
        };
        // The panels that moved are the one scrolled last, the one found scrolled, then any scrolled around a control on
        // screen, whether the tool or the page scrolled them, then any other on screen, such as a drawer of plain text. Past
        // a budget of boxes, those around a control are checked only under the center, and any other as in panelOnScreen.
        // The first control on screen outside a dialog is checked before any of them is in front.
        const inFront = onScreen => {
            for (const el of document.querySelectorAll('dialog[open],[aria-modal="true"]'))
                if ((el.getAttribute('aria-modal') === 'true' || isModal(el)) && visible(el)) cover.front = el;
            if (cover.front) return true;
            const first = onScreen.find(el => !el.closest(dialogSelector)), hidden = !!first && covered(first);
            const last = registry.scroller?.deref();
            let box = null;
            for (let node = last?.isConnected ? last : null; node; node = containerOf(node)) box = node;
            const sure = hidden || !!box && getComputedStyle(box).position === 'fixed' &&
                area(inView(box.getBoundingClientRect())) < area(view) * 0.9;
            const tried = new Set(), seen = new Set();
            const front = panel => {
                if (!panel || tried.has(panel)) return false;
                tried.add(panel);
                if (!(cover.front = frontOf(panel))) return false;
                cover.partly = hidden && within(first, cover.front);
                if (sure || veiled(cover.front)) return true;
                const next = onScreen.find(el => !el.closest(dialogSelector) && !within(el, cover.front) &&
                    !within(cover.front, el));
                if (!next || !covered(next)) cover.edge = cover.front.getBoundingClientRect();
                return true;
            };
            if (front(last) || front(moved)) return true;
            let left = 2000;
            walk: for (const el of onScreen)
                for (let node = flatParent(el); node && node !== html && !seen.has(node); node = flatParent(node)) {
                    if (left-- <= 0) {
                        if (centerChain().some(node => Math.abs(node.scrollTop) > 0.5 && front(node))) return true;
                        break walk;
                    }
                    seen.add(node);
                    if (Math.abs(node.scrollTop) > 0.5 && front(node)) return true;
                }
            // scrolledNow did not look for a panel with the page scrolled, and otherwise stopped at the first it found, which
            // can be behind, so any other panel on screen is looked for here, past those that are not in front.
            if (panelOnScreen(el => Math.abs(el.scrollTop) > 0.5 && front(el))) return true;
            return sure;
        };
        // On screen and shown, below or beside the view, scrolled out above it, and on screen but covered.
        const byScreen = elements => {
            const ranked = [[], [], [], []];
            for (const el of elements) ranked[screenRank(el)].push(el);
            cover = {seen:new Map(), hits:200, front:null, unchecked:new Set()};
            if (!inFront(ranked[0])) cover = null;
            else {
                const shown = ranked[0].filter(el => !covered(el)), unchecked = el => cover.unchecked.has(el);
                ranked[3] = ranked[0].filter(covered);
                ranked[0] = shown.filter(el => !unchecked(el)).concat(shown.filter(unchecked));
            }
            return ranked;
        };
        // Rendered text in document order, first what is on screen and shown, then what is on screen but was left unchecked,
        // then what is below it, then what something in front covers; what is scrolled out above its container is left
        // out. Text runs on as it renders; the end of a block or a line break separates words.
        const textFromView = onScreen => {
            if (!document.body) return '';
            const range = document.createRange(), budget = 1600;
            const shown = {text:[], length:0, gap:false}, below = {text:[], length:0, gap:false};
            const unsure = {text:[], length:0, gap:false}, behind = {text:[], length:0, gap:false};
            // How many of the elements being read are covered, whose text goes behind the rest, and how many are left
            // unchecked, whose text goes after what is shown, so what is known to be in front fills the preview first.
            let hidden = 0, doubt = 0;
            if (cover) cover.hits = Math.max(cover.hits, 0) + 100;
            const gap = () => { shown.gap = unsure.gap = below.gap = behind.gap = true; };
            // The budgets count text as the preview shows it; a long text node is cut well past what it can show.
            const keep = (list, text, from, to) => {
                if (list !== shown && list.length >= budget) return;
                const piece = text.slice(from, Math.min(to, from + 16000)).replace(/\s+/g, ' ');
                if (piece === ' ') list.gap = true;
                if (!piece.trim()) return;
                if (list.gap) { list.text.push(' '); list.length++; list.gap = false; }
                list.text.push(piece);
                list.length += piece.length;
            };
            // Collapsed whitespace has no box; the next character that has one stands in for it.
            const glyphBox = (node, i, step = 1) => {
                for (let n = 0; n < 64 && i >= 0 && i < node.length; n++, i += step) {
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
            // Where the caret lands at an edge finds the crossing of a long text node much sooner, when it lands in it.
            const caretIn = (node, x, ys) => {
                for (const y of ys) {
                    let hit = null, offset = 0;
                    try {
                        if (document.caretPositionFromPoint) {
                            const caret = document.caretPositionFromPoint(x, y);
                            hit = caret?.offsetNode; offset = caret?.offset;
                        } else {
                            const caret = document.caretRangeFromPoint?.(x, y);
                            hit = caret?.startContainer; offset = caret?.startOffset;
                        }
                    } catch {}
                    if (hit === node) return offset;
                }
                return -1;
            };
            const readText = node => {
                const text = node.nodeValue;
                if (!/\S/.test(text)) return gap();
                const holder = node.assignedSlot || node.parentElement;
                if (!holder || getComputedStyle(holder).visibility !== 'visible') return gap();
                const clip = clipIn(holder), long = text.length > 10000;
                let box;
                if (long) {
                    // Measuring all of a long text node is slow; the box that holds it bounds it, and its first and last
                    // characters bound it more closely when it shares that box.
                    box = holder.getBoundingClientRect();
                    const first = holder.childNodes.length > 1 && glyphBox(node, 0);
                    const last = first && glyphBox(node, text.length - 1, -1);
                    if (last) box = {left:box.left, right:box.right, top:first.top, bottom:last.bottom};
                } else {
                    range.selectNodeContents(node);
                    box = range.getBoundingClientRect();
                }
                if (box.right <= box.left && box.bottom <= box.top) return;
                if (box.bottom <= clip.top + 0.5 || box.right <= clip.left + 0.5 || box.left >= clip.right - 0.5) return gap();
                if (box.top >= clip.bottom - 0.5) return keep(hidden ? behind : below, text, 0, text.length);
                const height = clip.bottom - clip.top;
                let start = 0, stop = text.length;
                if (box.top < clip.top + 0.5) {
                    start = long ? caretIn(node, Math.max(box.left, clip.left) + 1,
                        [clip.top + 1, clip.top + height * .1, clip.top + height * .25, clip.top + height * .5]) : -1;
                    if (start < 0) start = firstPast(node, glyph => !glyph || glyph.bottom > clip.top + 0.5);
                }
                if (box.bottom > clip.bottom - 0.5) {
                    stop = long ? caretIn(node, Math.min(box.right, clip.right) - 1,
                        [clip.bottom - 1, clip.bottom - height * .1, clip.bottom - height * .25, clip.bottom - height * .5]) : -1;
                    if (stop < 0) stop = firstPast(node, glyph => !!glyph && glyph.top >= clip.bottom - 0.5);
                    stop = Math.max(start, stop);
                }
                keep(hidden ? behind : doubt ? unsure : shown, text, start, stop);
                keep(hidden ? behind : below, text, stop, text.length);
            };
            // Where an element is: 0 on screen, 1 below the view, 2 scrolled out above it, 3 beside it, 4 without a box.
            const place = el => {
                const box = el.getBoundingClientRect();
                if (!box.width && !box.height) return {where:4, box, clip:view};
                const clip = meets(box, view) ? outerClip(el) : view;
                return {box, clip, where: meets(box, clip) ? 0 : box.bottom <= clip.top + 0.5 ? 2 : box.top >= clip.bottom - 0.5 ? 1 : 3};
            };
            // What holds an element on screen is read even where its own box is not, so a fixed control, dialog, alert,
            // status or live region stays in the preview after the section around it scrolls away, and so does a sticky
            // table header after its row. Other text fixed in such a section is not looked for, and is left out. What holds
            // only controls left unchecked is read too, but can still be covered. So is what holds what is in front.
            const kept = new Set(), loose = new Set(), ends = new Set();
            const keepPath = el => {
                ends.add(el);
                const sure = !cover?.unchecked.has(el);
                for (let node = el; node && node !== document.body; node = node.parentElement) {
                    if (kept.has(node) && !(sure && loose.delete(node))) break;
                    kept.add(node);
                    if (!sure) loose.add(node);
                }
            };
            for (const el of onScreen) keepPath(el);
            for (const el of document.querySelectorAll('[role="alert"],[role="status"],[aria-live],thead>tr>*,' + dialogSelector))
                if (meets(el.getBoundingClientRect(), view) && !covered(el)) keepPath(el);
            if (cover?.front && document.contains(cover.front)) keepPath(cover.front);
            // A long run of siblings is passed over at once only where they are laid out in order from top to bottom: in no
            // columns, and not reordered, reversed or wrapped into columns by flex, grid or slots.
            const inOrder = parent => {
                const style = getComputedStyle(parent);
                if (parent.shadowRoot || style.writingMode !== 'horizontal-tb' || /contents|grid/.test(style.display) ||
                    style.display.endsWith('flex') && (/reverse/.test(style.flexDirection + style.flexWrap) ||
                        style.flexDirection === 'column' && style.flexWrap !== 'nowrap')) return false;
                for (let node = parent; node && node !== html; node = node.parentElement) {
                    const outer = node === parent ? style : getComputedStyle(node);
                    if (outer.columnCount !== 'auto' || outer.columnWidth !== 'auto') return false;
                }
                return true;
            };
            // The first sibling after el, and before stop, that holds something on screen; it is not passed over.
            const heldAfter = (el, stop) => {
                if (![...kept].some(held => held.parentNode === el.parentNode)) return null;
                let next = el.nextElementSibling;
                while (next && next !== stop && !kept.has(next)) next = next.nextElementSibling;
                return next === stop ? null : next;
            };
            // Past what a look checks one by one, a run laid out in order is passed over at once: above the view, as far as
            // the first sibling within reach (see passOver) or placed out of the flow, found by bisection, so one placed out
            // of the flow earlier in the run can be passed over; below it, to its end, once its last sibling is out of reach.
            // Otherwise the walk goes on one by one.
            const passFar = (last, next, where, beyond) => {
                const parent = next.parentNode;
                if (!inOrder(parent)) return;
                if (where === 1) {
                    let end = parent.lastElementChild, box;
                    while (end && (kept.has(end) || skipped.includes(end.tagName) ||
                        !(box = end.getBoundingClientRect()).width && !box.height)) end = end.previousElementSibling;
                    return end && beyond(box) ? heldAfter(last, null) : undefined;
                }
                const kids = parent.children;
                const reaches = kid => {
                    for (; kid; kid = kid.nextElementSibling) {
                        const box = kid.getBoundingClientRect();
                        if (!box.width && !box.height) continue;
                        const style = getComputedStyle(kid);
                        return !beyond(box) || !['static','relative','sticky'].includes(style.position) ||
                            style.float !== 'none' || style.order !== '0';
                    }
                    return true;
                };
                let from = 0;
                for (let kid = next.previousElementSibling; kid; kid = kid.previousElementSibling) from++;
                let low = from, high = kids.length;
                while (low < high) {
                    const middle = (low + high) >> 1;
                    if (reaches(kids[middle])) high = middle; else low = middle + 1;
                }
                if (low === from) return;
                return heldAfter(last, kids[low] || null) || kids[low - 1].nextSibling;
            };
            // In a run of siblings on one side of the view, where reading each costs the most, the rest are passed over by
            // their boxes alone. A sibling or text is within reach when it meets the view, or lies on that side no further
            // from the part of the view their parent shows than that part is high. Passing over stops at the first sibling
            // or text within reach, the first sibling that holds something on screen, the first displayed with content but
            // no box of its own and the first text too long to measure cheaply; the walk reads on after the last sibling
            // passed over. So what the run places on screen is read wherever it is in the run, as long as the look has
            // checked fewer than 4096 siblings and texts so (past that, see passFar); only what a sibling passed over draws
            // outside its own box, by overflow or a positioned descendant, is left out.
            let checks = 4096;
            const passOver = (el, where) => {
                const clip = clipIn(el.parentNode), reach = clip.bottom - clip.top;
                const beyond = box => !meets(box, view) &&
                    (where === 2 ? box.bottom <= clip.top - reach : box.top >= clip.bottom + reach);
                let last = el, far = true;
                for (let next = el.nextSibling; next; next = next.nextSibling) {
                    if (next.nodeType !== 1) {
                        if (next.nodeType !== 3 || !/\S/.test(next.nodeValue)) continue;
                        if (next.length > 10000) break;
                        checks--;
                        range.selectNodeContents(next);
                        const box = range.getBoundingClientRect();
                        if ((box.width || box.height) && !beyond(box)) break;
                        continue;
                    }
                    if (kept.has(next)) break;
                    if (skipped.includes(next.tagName)) continue;
                    if (--checks < 0 && far) {
                        far = false;
                        const to = passFar(last, next, where, beyond);
                        if (to !== undefined) return to;
                    }
                    const box = next.getBoundingClientRect();
                    if (!box.width && !box.height) {
                        if (next.firstChild && getComputedStyle(next).display !== 'none') break;
                        continue;
                    }
                    if (!beyond(box)) break;
                    last = next;
                }
                return last.nextSibling;
            };
            const skipped = ['SCRIPT','STYLE','NOSCRIPT','TEMPLATE'], stack = [];
            let node = document.body.firstChild, run = 0, side = 0, whole = 0;
            while (shown.length < budget) {
                // What was left unchecked comes after what is shown, so once the two fill the budget, nothing more left
                // unchecked, below or behind can show, and a block left unchecked is left. Something is left unchecked only
                // once no hits remain, so from there the walk enters only what is kept, and reads whole what it was kept for.
                const full = shown.length + unsure.length >= budget;
                if (doubt && full) node = null;
                if (!node) {
                    const done = stack.pop();
                    if (!done) break;
                    if (done.block) gap();
                    if (done.hides) hidden--;
                    if (done.shows) hidden = done.shows;
                    if (done.doubts) doubt--;
                    if (done.end) whole--;
                    node = done.el.nextSibling;
                    if (!done.boxless) run = 0;
                    continue;
                }
                const el = node;
                node = el.nextSibling;
                if (el.nodeType === 1 && !whole && full && !kept.has(el)) { gap(); continue; }
                if (el.nodeType === 3) { readText(el); continue; }
                if (el.nodeType !== 1 || skipped.includes(el.tagName)) continue;
                if (el.tagName === 'BR') { gap(); continue; }
                let style = null, boxless = false, where = -1;
                if (!kept.has(el) || loose.has(el)) {
                    const at = place(el), {box, clip} = at;
                    where = at.where;
                    // A box that does not clip its content can lie outside the view while its content reaches into it.
                    const enter = loose.has(el) || where === 0 ||
                        where === 1 && unsure.length < budget && (hidden ? behind : below).length < budget ||
                        where === 2 && box.top + el.clientTop + el.scrollHeight > clip.top + 0.5 &&
                            (style = getComputedStyle(el)).overflowY === 'visible' ||
                        where === 3 && box.left < clip.right - 0.5 && box.left + el.scrollWidth > clip.left + 0.5 &&
                            (style = getComputedStyle(el)).overflowX === 'visible' ||
                        where === 4 && (style = getComputedStyle(el)).display !== 'none';
                    // An element without a box, such as one not displayed or an empty inline, does not break a run of siblings.
                    if (!enter) {
                        if (where === 4) continue;
                        gap();
                        run = where === side ? run + 1 : 1;
                        side = where;
                        if (run < 64 || where !== 1 && where !== 2) continue;
                        run = 0;
                        node = passOver(el, where);
                        continue;
                    }
                    boxless = where === 4;
                }
                style ||= getComputedStyle(el);
                const block = !/^(inline|contents|ruby)/.test(style.display);
                if (block) gap();
                // What a covered element holds is covered with it, except a positioned part of it, which can lie in front of
                // what covers the rest, such as a drawer held in the panel behind a veil: while hits remain, it is looked at on
                // its own, unless clicks pass through it. What an element left unchecked holds is unchecked with it, unless
                // it is found covered.
                const hides = !hidden && block && where === 0 && covered(el);
                const shows = hidden && block && where === 0 && style.position !== 'static' && style.pointerEvents !== 'none' &&
                    cover.hits > 0 && !covered(el) ? hidden : 0;
                const doubts = !hidden && !doubt && block && where === 0 && !hides && !!cover?.unchecked.has(el);
                if (hides) hidden++;
                if (shows) hidden = 0;
                if (doubts) doubt++;
                const end = ends.has(el);
                if (end) whole++;
                stack.push({el, block, boxless, hides, shows, doubts, end});
                node = el.firstChild;
                if (!boxless) run = 0;
            }
            return [shown, unsure, below, behind].map(list => list.text.join('')).join(' ');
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
                const option = pick(options, [el => [rendered(el)[0], el.textContent, el.getAttribute('data-value')].map(norm)],
                    value.toLowerCase(), refs => 'More than one option shows this shortened text, so none was selected: ' + refs +
                    '. The list is still open; click the number of the one you mean.');
                if (!option) return pending('Waiting for the requested option.');
                editable(option);
                const description = describe(option);
                delete registry.dropdown;
                option.click();
                return ok('Selected ' + description);
            }
            if (operation === 'scroll') {
                // A distance of 0 moves nothing; only a missing or unreadable one means the default.
                const down = target !== 'up', distance = Math.abs(parseInt(value, 10));
                const amount = Number.isNaN(distance) ? 500 : distance;
                if (!amount) return ok('Nothing scrolled: the requested distance was 0 px.');
                const {order, bound, held} = scrollTargets();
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
                // Say what the box that contains overscroll kept from scrolling, so the result is not taken for the end.
                const behind = held.find(el => room(el, down) > 1), primary = order[0];
                const why = bound && behind ? ' ' + (!primary || primary === bound ? 'Its overscroll-behavior'
                    : 'The overscroll-behavior of ' + scrollName(bound)) + ' keeps ' + scrollName(behind) +
                    ' behind it from scrolling, as it does for a mouse wheel there.' : '';
                if (bound && !primary) return ok('Nothing scrolled: ' + scrollName(bound) +
                    ' under the center of the view cannot scroll ' + (down ? 'down.' : 'up.') + why);
                if (!primary) return ok('Nothing scrolled: ' + (page && page.scrollHeight - page.clientHeight > 1
                    ? 'the page has scrolling turned off and no visible panel can scroll.'
                    : 'neither the page nor a visible panel is scrollable.'));
                return ok('Nothing scrolled: ' + scrollName(primary) + (room(primary, down) > 1 ? ' did not move'
                    : ' is already at the ' + (down ? 'bottom' : 'top')) + ' (' + span(primary) + ').' + why);
            }
            if (operation === 'look' || operation === 'find') {
                textCache = new Map();
                const all = collect();
                // Once scrolled, what is on screen comes first, then what is below it, then what is scrolled out above,
                // and the preview starts at the current position.
                const scrolled = operation === 'look' && scrolledNow(all);
                const ranked = scrolled ? byScreen(all) : null;
                const ordered = ranked ? ranked.flat() : all;
                let matching;
                if (operation === 'look') {
                    matching = withText(ordered, target).slice(0,limit);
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
                    const fromView = scrolled ? redact(norm(textFromView(ranked[0]))).slice(0,1500) : '';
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
                // Waiting cannot settle which of several elements a shortened text means.
                if (['wait','probe'].includes(operation) && error instanceof AutomationError &&
                    !(error instanceof AmbiguousTarget) && !/^#?\d+$/.test(target.trim()))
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
