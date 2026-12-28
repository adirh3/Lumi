// Keep PDF.js and its worker out of application startup. Lumi hands over the file's
// bytes, not an authenticated URL, and continues to own scrolling and page lifetime.
const maxPagePixels = 2048 * 4096;

export async function openPdf(data, limit) {
    const pdf = await import('/app/documents/pdf/pdf.min.mjs');
    const assets = new URL('/app/documents/pdf/', location.href).href;
    pdf.GlobalWorkerOptions.workerSrc = assets + 'pdf.worker.min.mjs';
    const worker = new pdf.PDFWorker();
    const task = pdf.getDocument({
        data, worker, isEvalSupported: false, enableXfa: false,
        // Downsample 600 dpi letter/A4 scans. Above the input ceiling, fail the page
        // rather than letting PDF.js silently discard its only image.
        canvasMaxAreaInBytes: 4 * maxPagePixels, maxImageSize: 40 * 1024 * 1024, stopAtErrors: true,
        cMapUrl: assets + 'cmaps/', cMapPacked: true, wasmUrl: assets + 'wasm/',
        standardFontDataUrl: assets + 'standard_fonts/', iccUrl: assets + 'iccs/'
    });
    async function close() {
        try { await task.destroy(); }
        finally { worker.destroy(); }
    }
    try {
        const document = await task.promise;
        const ratios = [];
        for (let i = 1; i <= Math.min(limit, document.numPages); i++) {
            const page = await document.getPage(i);
            const { width, height } = page.getViewport({ scale: 1 });
            ratios.push(height / width);
        }
        return { document, port: worker.port, close, count: document.numPages, ratios };
    } catch (error) {
        await close();
        throw error;
    }
}

export const ratios = pdf => pdf.ratios;

export async function drawPage(pdf, index, pixels) {
    const page = await pdf.document.getPage(index + 1);
    const size = page.getViewport({ scale: 1 });
    const scale = Math.min(pixels / size.width, Math.sqrt(maxPagePixels / (size.width * size.height)));
    const viewport = page.getViewport({ scale });
    const canvas = document.createElement('canvas');
    canvas.width = Math.ceil(viewport.width);
    canvas.height = Math.ceil(viewport.height);
    // PDF.js 6.5 can resolve render() after its operator stream failed. Only one page
    // renders at a time on this document's worker; don't return a blank or partial PNG.
    let streamError;
    const onMessage = ({ data }) => {
        if (data.streamId && data.reason) streamError = data.reason;
    };
    pdf.port.addEventListener('message', onMessage);
    try {
        await page.render({ canvas, viewport, background: 'white' }).promise;
        if (streamError) throw new Error(streamError.message);
        const png = await new Promise(resolve => canvas.toBlob(resolve));
        return { bytes: new Uint8Array(await png.arrayBuffer()) };
    } finally {
        pdf.port.removeEventListener('message', onMessage);
        canvas.width = canvas.height = 0;
        page.cleanup();
    }
}

export function closePdf(pdf) {
    pdf.close().catch(error => console.warn('[Preview] Could not close PDF', error.name));
}
