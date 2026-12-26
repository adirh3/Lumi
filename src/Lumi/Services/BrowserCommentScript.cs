using System.Text.Json;
using System.Text.Json.Serialization;
using Lumi.Models;

namespace Lumi.Services;

internal sealed record BrowserCommentMark(int Number, string? Selector, double X, double Y, double Width, double Height,
    BrowserCommentAnchor? Target);
internal sealed record BrowserCommentLayer(string Channel, string Url, bool Picking, BrowserCommentMark[] Pins,
    string EditLabel, string Accent, BrowserCommentMark? Reveal);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BrowserCommentSelection))]
[JsonSerializable(typeof(BrowserCommentLayer))]
[JsonSerializable(typeof(BrowserCommentSource))]
internal partial class BrowserCommentJson : JsonSerializerContext;

/// <summary>The page owns hit testing and geometry, never the editor, comment text or images.</summary>
internal static class BrowserCommentScript
{
    internal const string Prefix = "lumi-comment:";
    internal const string Remove = "window.__lumiComments?.remove()";

    internal static BrowserCommentMark Mark(BrowserCommentSource source, int number)
        => new(number, source.Selector, source.X, source.Y, source.Width, source.Height, source.Anchor);

    internal static string Install(string token, string url, bool picking, BrowserCommentMark[] pins,
        string editLabel, string accent, BrowserCommentSource? reveal)
        => Script + "(" + JsonSerializer.Serialize(new BrowserCommentLayer(Prefix + token + ":", url, picking,
            pins, editLabel, accent, reveal is null ? null : Mark(reveal, 0)), BrowserCommentJson.Default.BrowserCommentLayer) + ")";

    private const string Selector = """
          function selector(el) {
            const path = [];
            while (el) {
              if (el.id && document.getElementById(el.id) === el) {
                path.unshift('#' + CSS.escape(el.id)); break;
              }
              let n = 1;
              for (let p=el.previousElementSibling; p; p=p.previousElementSibling)
                if (p.localName === el.localName) n++;
              path.unshift(CSS.escape(el.localName) + `:nth-of-type(${n})`);
              el = el.parentElement;
            }
            return path.join(' > ');
          }
        """;

    // The phone draws the marquee locally. Hit-test once in the original document, without installing
    // another picker over the desktop's pins or dispatching a click to the website.
    internal static string Pick(double x, double y, double width, double height) => FormattableString.Invariant($$"""
        (() => {
          {{Selector}}
          const point = {x:{{x}}*innerWidth,y:{{y}}*innerHeight}, w = {{width}}*innerWidth, h = {{height}}*innerHeight;
          const viewport = {scrollX,scrollY,viewportWidth:innerWidth,viewportHeight:innerHeight,number:0};
          if (w>=4 && h>=4) return {...viewport,action:'region',...point,width:w,height:h};
          const el = document.elementFromPoint(point.x,point.y);
          if (!el) return null;
          const r = el.getBoundingClientRect();
          const label = el.getAttribute('aria-label') || el.getAttribute('alt') ||
            (el.matches('input,textarea,select') ? el.getAttribute('placeholder') : el.innerText);
          return {...viewport,action:'element',x:r.x,y:r.y,width:r.width,height:r.height,
            selector:selector(el).slice(0,2000),quote:`<${el.localName}> ${(label||'').trim().slice(0,1000)}`.trim()};
        })()
        """);

    private const string Script = """
        (({channel, url, picking, pins, editLabel, accent, reveal}) => {
          window.__lumiComments?.remove();
          if (location.href !== url || !document.documentElement) return false;
          const send = window.chrome?.webview
            ? s => window.chrome.webview.postMessage(s)
            : s => window.invokeCSharpAction(s);
          const host = document.createElement('div');
          host.style.cssText = 'all:initial!important;position:fixed!important;inset:0!important;z-index:2147483647!important;pointer-events:none!important';
          const root = host.attachShadow({mode:'closed'});
          const make = (tag, css) => {
            const el = document.createElement(tag);
            el.style.cssText = 'position:absolute;box-sizing:border-box;' + css;
            root.append(el);
            return el;
          };
          const pad = make('div', 'inset:0;cursor:crosshair;touch-action:none;user-select:none;pointer-events:' + (picking ? 'auto' : 'none'));
          const outline = make('div', `display:none;pointer-events:none;border:2px solid ${accent};background:${accent}20;border-radius:5px;box-shadow:0 0 0 1px #ffffffa0`);
          // A modal makes the rest of the document inert, regardless of z-index.
          function mount() {
            const modal = document.elementFromPoint(0, 0)?.closest('dialog:modal');
            const parent = modal ?? document.documentElement;
            if (host.parentElement === parent) return;
            parent.append(host);
            if (modal && host.showPopover) {
              host.popover = 'manual';
              host.showPopover();
            } else host.removeAttribute('popover');
          }
          mount();

          function highlight(r) {
            if (!r) { outline.style.display = 'none'; return; }
            Object.assign(outline.style, {display:'block', left:r.x+'px', top:r.y+'px',
              width:r.width+'px', height:r.height+'px'});
          }
          // The layer is rebuilt as notes change. Keep weak references on the document so
          // a reordered row doesn't inherit the comment of its old neighbour.
          const refs = document[Symbol.for('lumi.commentTargets')] ??= {ids:new WeakMap(), nodes:new Map()};
          function target(el, x = 0, y = 0) {
            let id = refs.ids.get(el);
            if (!id) {
              id = `${performance.timeOrigin}:${refs.nodes.size}`;
              refs.ids.set(el, id);
              refs.nodes.set(id, new WeakRef(el));
            }
            return {id, x, y};
          }
          function panelTarget(r) {
            let el = document.elementsFromPoint(r.x + r.width/2, r.y + r.height/2).find(node => node !== host);
            for (; el && el !== document.scrollingElement; el = el.parentElement) {
              const style = getComputedStyle(el);
              if (!(el.scrollHeight > el.clientHeight && /auto|scroll/.test(style.overflowY)) &&
                  !(el.scrollWidth > el.clientWidth && /auto|scroll/.test(style.overflowX))) continue;
              const b = el.getBoundingClientRect();
              if (r.left >= b.left && r.right <= b.right && r.top >= b.top && r.bottom <= b.bottom)
                return target(el, r.x - b.x - el.clientLeft + el.scrollLeft, r.y - b.y - el.clientTop + el.scrollTop);
            }
          }
          function find(mark) {
            const ref = refs.nodes.get(mark.target?.id);
            if (ref) {
              const el = ref.deref();
              return el?.isConnected ? el : null;
            }
            if (!mark.selector) return null;
            try { return document.querySelector(mark.selector); } catch { return null; }
          }
          function bounds(mark, el = find(mark)) {
            if (!el) return new DOMRect(mark.x - scrollX, mark.y - scrollY, mark.width, mark.height);
            const b = el.getBoundingClientRect();
            if (mark.selector) return b;
            return new DOMRect(b.x + el.clientLeft + mark.target.x - el.scrollLeft,
              b.y + el.clientTop + mark.target.y - el.scrollTop, mark.width, mark.height);
          }
          function report(action, r, detail = {}) {
            if (location.href !== url) return;
            send(channel + JSON.stringify({action, x:r.x, y:r.y, width:r.width, height:r.height,
              scrollX, scrollY, viewportWidth:innerWidth, viewportHeight:innerHeight, ...detail}));
          }

          let frame, timer, observer, selected, leaf, start, capture, editing = false;
          function remove() {
            cancelAnimationFrame(frame);
            clearTimeout(timer);
            observer?.disconnect();
            window.removeEventListener('scroll', schedule, true);
            window.removeEventListener('resize', schedule);
            window.removeEventListener('keydown', key, true);
            window.removeEventListener('pagehide', remove);
            host.remove();
            delete window.__lumiComments;
          }
          function key(e) {
            if (picking && e.key === 'Escape') {
              e.preventDefault(); e.stopImmediatePropagation();
              send(channel + '{"action":"exit"}');
            }
          }
          function show(mark) {
            editing = true;
            pad.style.cursor = 'crosshair';
            for (const {pin} of markers) pin.style.visibility = '';
            capture?.remove();
            highlight(bounds(mark));
            return true;
          }
          window.__lumiComments = {remove, show};
          window.addEventListener('pagehide', remove);
          window.addEventListener('keydown', key, true);

          const markers = pins.map(mark => {
            const pin = make('button', `left:0;top:0;pointer-events:auto;cursor:pointer;min-width:24px;height:24px;padding:0 4px;border-radius:13px 13px 13px 3px;border:2px solid white;color:white;background:${accent};font:600 12px system-ui;box-shadow:0 2px 6px #0005`);
            pin.textContent = String(mark.number);
            pin.setAttribute('aria-label', editLabel + ' ' + mark.number);
            pin.onpointerenter = () => { if (!editing) highlight(bounds(mark)); };
            pin.onpointerleave = () => { if (!editing) highlight(null); };
            pin.onclick = e => {
              e.stopPropagation();
              if (!e.isTrusted) return;
              show(mark);
              report('edit', bounds(mark), {number:mark.number});
            };
            return {mark, pin};
          });
          function position() {
            frame = 0;
            const placed = [];
            for (const {mark, pin} of markers) {
              const el = find(mark), r = bounds(mark, el);
              const clip = !mark.selector && el?.getBoundingClientRect();
              pin.hidden = location.href !== url || r.bottom < 0 || r.right < 0 || r.top > innerHeight || r.left > innerWidth
                || (!el && refs.nodes.has(mark.target?.id))
                || !!clip && (r.bottom <= clip.top || r.right <= clip.left || r.top >= clip.bottom || r.left >= clip.right);
              if (pin.hidden) continue;
              let x = Math.max(2, Math.min(innerWidth-28, r.right-10));
              let y = Math.max(2, Math.min(innerHeight-28, r.top-14));
              while (placed.some(p => Math.abs(p.x-x)<25 && Math.abs(p.y-y)<25)) {
                x -= 26;
                if (x < 0) { x = innerWidth-28; y += 26; }
              }
              placed.push({x,y});
              pin.style.transform = `translate(${x}px,${y}px)`;
            }
            if (!editing && selected) highlight(selected.getBoundingClientRect());
          }
          function schedule() { if (!frame) frame = requestAnimationFrame(position); }
          observer = new MutationObserver(changes => {
            if (!host.isConnected || changes.some(c => c.attributeName === 'open')) mount();
            if (pins.length) schedule();
          });
          observer.observe(document.documentElement, {childList:true, attributes:true, subtree:true,
            attributeFilter:pins.length ? undefined : ['open']});
          if (pins.length) {
            window.addEventListener('scroll', schedule, true);
            window.addEventListener('resize', schedule);
            position();
          }
          if (reveal) {
            const el = find(reveal);
            if (el) {
              el.scrollIntoView({block:'center',inline:'nearest',behavior:'instant'});
              if (!reveal.selector) el.scrollTo({left:reveal.target.x + (reveal.width-el.clientWidth)/2,
                top:reveal.target.y + (reveal.height-el.clientHeight)/2,behavior:'instant'});
            }
            else window.scrollTo({left:reveal.x+(reveal.width-innerWidth)/2,
              top:reveal.y+(reveal.height-innerHeight)/2,behavior:'instant'});
            position();
            highlight(bounds(reveal));
            timer = setTimeout(() => {
              if (!picking && !pins.length) remove();
              else if (!editing && !selected) highlight(null);
            }, 1600);
          }
          if (!picking) return true;

          function hit(e) {
            const target = document.elementsFromPoint(e.clientX,e.clientY).find(el => el !== host);
            if (target !== leaf) selected = leaf = target;
            return selected;
          }
          function parentBox(el) {
            for (let p = el.parentElement; p; p = p.parentElement) {
              const r = p.getBoundingClientRect();
              if (r.width && r.height && r.right > 0 && r.bottom > 0 && r.top < innerHeight && r.left < innerWidth)
                return p;
            }
          }
        """ + Selector + """

          function region(e) {
            const x = Math.max(0, Math.min(innerWidth, e.clientX));
            const y = Math.max(0, Math.min(innerHeight, e.clientY));
            return new DOMRect(Math.min(x,start.x), Math.min(y,start.y), Math.abs(x-start.x), Math.abs(y-start.y));
          }
          pad.onpointermove = e => {
            if (editing) return;
            const r = start && region(e);
            highlight(r && r.width >= 4 && r.height >= 4 ? r : hit(e)?.getBoundingClientRect());
          };
          pad.onpointerleave = () => { if (!start && !editing) highlight(null); };
          pad.onwheel = e => {
            e.preventDefault(); e.stopPropagation();
            if (start || editing || !hit(e)) return;
            if (e.deltaY < 0) selected = parentBox(selected) ?? selected;
            else if (selected !== leaf) {
              let child = leaf;
              for (let p = parentBox(child); p && p !== selected; p = parentBox(child)) child = p;
              selected = child;
            }
            highlight(selected.getBoundingClientRect());
          };
          pad.onpointerdown = e => {
            if (e.button !== 0 || !e.isPrimary || editing) return;
            e.preventDefault(); e.stopPropagation();
            hit(e);
            start = {x:e.clientX, y:e.clientY};
            pad.setPointerCapture(e.pointerId);
          };
          pad.onpointercancel = () => { start = null; highlight(null); };
          pad.onclick = e => { e.preventDefault(); e.stopPropagation(); };
          pad.onpointerup = e => {
            if (!e.isTrusted || !start || !e.isPrimary || e.button !== 0) return;
            e.preventDefault(); e.stopPropagation();
            const r = region(e);
            start = null;
            if (r.width >= 4 && r.height >= 4) {
              editing = true;
              const panel = panelTarget(r);
              // Keep the selection visible while capturing, but paint only OUTSIDE the crop.
              highlight(null);
              pad.style.cursor = 'progress';
              for (const {pin} of markers) pin.style.visibility = 'hidden';
              capture = make('div', `pointer-events:none;left:${r.x-4}px;top:${r.y-4}px;width:${r.width+8}px;height:${r.height+8}px;border:2px solid ${accent};box-shadow:0 0 0 100vmax #0002`);
              requestAnimationFrame(() => requestAnimationFrame(() => report('region', r, {target:panel})));
            } else if (selected) {
              const el = selected, rect = el.getBoundingClientRect();
              if (!rect.width || !rect.height) { highlight(null); return; }
              editing = true;
              highlight(rect);
              const label = el.getAttribute('aria-label') || el.getAttribute('alt') ||
                (el.matches('input,textarea,select') ? el.getAttribute('placeholder') : el.innerText);
              report('element', rect, {selector:selector(el),target:target(el),
                quote:`<${el.localName}> ${(label || '').trim().slice(0,1000)}`.trim()});
            }
          };
          return true;
        })
        """;
}
