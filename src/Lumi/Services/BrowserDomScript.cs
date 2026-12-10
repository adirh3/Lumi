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
            if (operation === 'look' || operation === 'find') {
                textCache = new Map();
                const all = collect();
                let matching;
                if (operation === 'look') {
                    matching = withText(all, target).slice(0,limit);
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
                if (operation === 'look') output += '\n\n--- Text Preview ---\n' + redact(norm(document.body?.innerText)).slice(0,1500);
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
