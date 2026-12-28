using System.Runtime.InteropServices.JavaScript;
using Avalonia;
using Avalonia.Media.Imaging;
using Lumi.Mobile.Services;

namespace Lumi.Mobile.Browser;

internal sealed partial class BrowserPdfPreviewRenderer : IPdfPreviewRenderer
{
    private const string Module = "./pdfPreview.js";

    public bool IsAvailable => true;

    public async Task<IPdfPreviewDocument> OpenAsync(string path, CancellationToken cancellationToken)
    {
        await JSHost.ImportAsync(Module, "/app/pdfPreview.js", cancellationToken);
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        var handle = await OpenPdf(bytes, PdfPreviewLimits.MaxPages);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new Document(handle, Ratios(handle));
        }
        catch
        {
            ClosePdf(handle);
            handle.Dispose();
            throw;
        }
    }

    private sealed class Document(JSObject handle, double[] ratios) : IPdfPreviewDocument
    {
        private readonly SemaphoreSlim _render = new(1);
        public int PageCount => ratios.Length;
        public int TotalPageCount { get; } = handle.GetPropertyAsInt32("count");
        public Size GetPageSize(int pageIndex) => new(1, ratios[pageIndex]);

        public async Task<Bitmap> RenderPageAsync(int pageIndex, int pixelWidth, CancellationToken cancellationToken)
        {
            await _render.WaitAsync(cancellationToken);
            try
            {
                using var page = await DrawPage(handle, pageIndex, pixelWidth);
                cancellationToken.ThrowIfCancellationRequested();
                using var data = new MemoryStream(page.GetPropertyAsByteArray("bytes") ?? throw new InvalidDataException());
                return new Bitmap(data);
            }
            finally
            {
                _render.Release();
            }
        }

        public void Dispose()
        {
            ClosePdf(handle);
            handle.Dispose();
        }
    }

    [JSImport("openPdf", Module)]
    [return: JSMarshalAs<JSType.Promise<JSType.Object>>]
    private static partial Task<JSObject> OpenPdf(byte[] data, int limit);

    [JSImport("ratios", Module)]
    [return: JSMarshalAs<JSType.Array<JSType.Number>>]
    private static partial double[] Ratios(JSObject pdf);

    [JSImport("drawPage", Module)]
    [return: JSMarshalAs<JSType.Promise<JSType.Object>>]
    private static partial Task<JSObject> DrawPage(JSObject pdf, int index, int width);

    [JSImport("closePdf", Module)]
    private static partial void ClosePdf(JSObject pdf);
}
