// The WebView and the PWA load these same modules. The input is always bytes, never a URL
// or HTML supplied by a document. Only the selected format's parser and WASM are loaded.
const MiB = 1024 * 1024;
const maxSelectionText = 2000;
const limits = {
    maxArchiveEntryBytes: 24 * MiB,
    maxTotalInflatedBytes: 64 * MiB,
    maxArchiveEntries: 2048
};

// The sheet API returns one-based row and column numbers, unlike its sheet index.
function columnLabel(column) {
    let letters = '';
    for (let n = column; n > 0; n = Math.floor((n - 1) / 26))
        letters = String.fromCharCode(65 + (n - 1) % 26) + letters;
    return letters;
}

const address = (row, column) => columnLabel(column) + row;

// A range label describes the entire selection. Never pair it with a partial list of values.
export function selectionText(context) {
    if (context?.truncated) return null;
    let where = '', text = '';
    if (context?.kind === 'text') {
        const pages = context.pageIndexes ?? context.slideIndexes;
        where = pages.map(index => index + 1).join(', ');
        text = context.text;
    } else if (context?.kind === 'range') {
        const areas = context.selection.areas.map(area => {
            if (area.kind === 'rows') return `${area.firstRow}:${area.lastRow}`;
            if (area.kind === 'columns') return `${columnLabel(area.firstColumn)}:${columnLabel(area.lastColumn)}`;
            if (area.kind !== 'cells') return '*';
            const start = address(area.top, area.left), end = address(area.bottom, area.right);
            return start === end ? start : `${start}:${end}`;
        });
        text = context.cells.map(cell =>
            `${address(cell.address.row, cell.address.col)}: ${cell.displayText}`).join('\n');
        where = `${context.sheetName}!${areas.join(',')}`;
    }
    return where.length > 180 || text.length > maxSelectionText ? null : `${where}\n${text}`;
}

export function mount(root, format, bytes, notify, saved) {
    let viewer, model, blob, resize, moved, disposed = false, ready = false;
    const position = saved ? JSON.parse(saved) : {};
    const send = (kind, value = '') => { if (!disposed) notify(kind, value); };
    const failed = error => {
        console.warn('[Preview] Could not display document', error?.code ?? error?.name);
        send('failed', error?.code ?? '');
    };
    const changed = patch => {
        if (!ready) return;
        Object.assign(position, patch);
        send('position', JSON.stringify(position));
    };
    const options = {
        resourceLimits: limits, imageResources: { decodedByteBudget: 24 * MiB, resolution: 'display' },
        fonts: [], enableHyperlinks: false, enableMediaPlayback: false, enableTextSelection: true,
        overscan: 1, progressiveLayout: true, refitOnResize: true, showZoomSlider: false,
        onError: failed,
        onVisiblePageChange: index => changed({ index }),
        onVisibleSlideChange: index => changed({ index }),
        onSheetChange: index => changed({ index, offset: null, selection: null }),
        onViewportChange(offset) {
            clearTimeout(moved);
            moved = setTimeout(() => changed({ offset }), 160);
        },
        onScaleChange: scale => changed({ scale }),
        onSelectionContextChange() {
            if (ready && format === 'xlsx')
                changed({ offset: viewer.getViewportOffset(), selection: viewer.selectionState });
            const value = selectionText(viewer?.getSelectionContext({ maxCells: 64, maxTextCharacters: maxSelectionText }));
            if (value === null) send('selectionLimit');
            else send('selection', value);
        }
    };

    async function open() {
        root.dir = 'ltr';
        root.style.cssText = 'width:100%;height:100%;overflow:auto;overscroll-behavior:contain;position:relative;user-select:text';
        if (format === 'docx' || format === 'pptx') {
            const word = format === 'docx';
            const api = word ? await import('./office/docx.mjs') : await import('./office/pptx.mjs');
            if (disposed) return;
            const doc = await (word ? api.DocxDocument : api.PptxPresentation).load(bytes, options);
            if (disposed) { doc.destroy(); return; }
            model = doc;
            viewer = word ? api.DocxScrollViewer.fromDocument(root, doc, options)
                : api.PptxScrollViewer.fromPresentation(root, doc, options);
            viewer.fitWidth();
            if (position.index > 0) {
                await viewer.waitUntilLayoutComplete();
                if (disposed) return;
                if (word) viewer.scrollToPage(Math.min(position.index, viewer.pageCount - 1));
                else viewer.scrollToSlide(Math.min(position.index, viewer.slideCount - 1));
            }
        } else if (format === 'xlsx') {
            const { XlsxViewer } = await import('./office/xlsx.mjs');
            if (disposed) return;
            viewer = new XlsxViewer(root, options);
            await viewer.load(bytes);
            if (disposed) return;
            if (position.index > 0 && position.index < viewer.sheetCount)
                await viewer.goToSheet(position.index);
            if (position.offset) await viewer.setViewportOffset(position.offset);
            if (position.selection) viewer.setSelection(position.selection);
        } else {
            await picture();
        }
        if (disposed) return;
        if (viewer) {
            if (position.scale > 0) await viewer.setScale(position.scale);
            resize = new ResizeObserver(() => {
                if (!disposed) Promise.resolve(viewer.relayout()).catch(failed);
            });
            resize.observe(root);
        }
        ready = true;
        send('ready');
    }

    async function picture() {
        if (format === 'tif' || format === 'tiff') {
            const { tiff } = await import('./office/tiff.mjs');
            const image = await tiff.render(new Uint8Array(bytes), { maxRetainedPixels: 6 * 1024 * 1024 });
            if (!image) throw new Error('Unsupported TIFF');
            const canvas = document.createElement('canvas');
            canvas.width = image.width;
            canvas.height = image.height;
            canvas.getContext('2d').drawImage(image, 0, 0);
            image.close();
            canvas.style.cssText = 'width:100%;height:100%;object-fit:contain';
            if (!disposed) root.append(canvas);
        } else {
            // SVG in an image is inert: no scripts, interactive links or external subresources.
            const image = new Image();
            const type = format === 'svg' ? 'image/svg+xml' : `image/${format}`;
            blob = URL.createObjectURL(new Blob([bytes], { type }));
            image.src = blob;
            image.style.cssText = 'width:100%;height:100%;object-fit:contain';
            await image.decode();
            if (!disposed) root.append(image);
        }
    }

    open().catch(failed);
    return {
        async read() {
            try {
                const text = await model.toMarkdown();
                send('reader', text.slice(0, 100001));
            } catch (error) { failed(error); }
        },
        zoom(step) {
            if (!ready || !viewer) return;
            if (step === 0) viewer.fitWidth();
            else if (step > 0) viewer.zoomIn();
            else viewer.zoomOut();
        },
        destroy() {
            if (disposed) return;
            clearTimeout(moved);
            disposed = true;
            resize?.disconnect();
            viewer?.destroy();
            model?.destroy();
            if (blob) URL.revokeObjectURL(blob);
            root.replaceChildren();
        }
    };
}
