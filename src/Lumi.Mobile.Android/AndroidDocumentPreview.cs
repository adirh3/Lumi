using System.Text.Json;
using System.Text;
using Android.Webkit;
using AndroidX.WebKit;
using Avalonia.Android;
using Avalonia.Platform;
using Java.Interop;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using WebView = Android.Webkit.WebView;

namespace Lumi.Mobile.Android;

/// <summary>A private app-assets origin for module workers. Unlike an HTML attachment, this page
/// runs only packaged code; the document is a single read-only byte stream.</summary>
internal sealed class AndroidDocumentPreview(FilePreviewViewModel preview) : DocumentPreview(preview)
{
    private const string Origin = "https://appassets.androidplatform.net/";
    private AndroidHtmlPreview.PreviewContainer? _container;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var context = ((AndroidViewControlHandle)parent).View.Context!;
        var web = new WebView(context);
        _container = new AndroidHtmlPreview.PreviewContainer(context)
        {
            WebView = web, ContentDescription = Preview.FileName
        };
        _container.AddView(web, new global::Android.Widget.FrameLayout.LayoutParams(-1, -1));
        var settings = web.Settings!;
        settings.JavaScriptEnabled = true;
        settings.AllowFileAccess = false;
        settings.AllowContentAccess = false;
        settings.DomStorageEnabled = false;
        settings.MixedContentMode = MixedContentHandling.NeverAllow;
        var loader = new WebViewAssetLoader.Builder()
            .AddPathHandler("/assets/", new WebViewAssetLoader.AssetsPathHandler(context))!.Build()!;
        web.AddJavascriptInterface(new Events(Report), "LumiDocument");
        var position = JsonEncodedText.Encode(Preview.DocumentPosition ?? "").ToString();
        var page = $$"""
            <!doctype html><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; connect-src 'self' blob:;
            script-src 'self' 'wasm-unsafe-eval' 'unsafe-inline'; worker-src 'self' blob:;
            style-src 'unsafe-inline'; font-src 'self' data: blob:; img-src data: blob:">
            <body style="margin:0;height:100vh"><main></main>
            <script type="module">
            try {
                const { mount } = await import('/assets/documents/viewer.mjs');
                const file = await fetch('/file');
                if (!file.ok) throw new Error('file');
                window.viewer = mount(document.querySelector('main'), '{{Preview.DocumentFormat}}',
                    await file.arrayBuffer(), (kind, value) => LumiDocument.report(kind, value), "{{position}}");
            } catch (e) { console.warn('Document preview', e.name); LumiDocument.report('failed', ''); }
            </script>
            """;
        web.SetWebViewClient(new LocalViewer(loader, Preview.LocalPath!, Encoding.UTF8.GetBytes(page)));
        // A regular HTTPS document is required for module workers. A loadData document
        // starts as data: even with a base URL, before interception on some WebViews.
        web.LoadUrl(Origin + "viewer");
        return new AndroidViewControlHandle(_container);
    }

    internal override void RequestReader() => _container?.WebView?.EvaluateJavascript("window.viewer?.read()", null);

    internal override void Zoom(int step) =>
        _container?.WebView?.EvaluateJavascript(FormattableString.Invariant($"window.viewer?.zoom({step})"), null);

    private sealed class Events(Action<string, string> report) : Java.Lang.Object
    {
        [JavascriptInterface, Export("report")]
        public void Report(string kind, string value) => report(kind, value);
    }

    private sealed class LocalViewer(WebViewAssetLoader loader, string file, byte[] page) : WebViewClient
    {
        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request) =>
            request?.Url?.ToString() != Origin + "viewer";

        public override WebResourceResponse ShouldInterceptRequest(WebView? view, IWebResourceRequest? request)
        {
            var uri = request?.Url;
            if (uri?.ToString() == Origin + "viewer")
                return new WebResourceResponse("text/html", "utf-8", new MemoryStream(page, writable: false));
            if (uri?.ToString() == Origin + "file")
            {
                try
                {
                    return new WebResourceResponse("application/octet-stream", null, File.OpenRead(file));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning($"[Preview] Document read failed: {ex.Message}");
                }
            }
            else if (uri?.ToString()?.StartsWith(Origin + "assets/documents/", StringComparison.Ordinal) == true
                     && loader.ShouldInterceptRequest(uri) is { } resource)
            {
                // Older system WebViews don't know the MIME types required for ES modules and WASM.
                if (uri.Path?.EndsWith(".mjs", StringComparison.Ordinal) == true)
                    resource.MimeType = "text/javascript";
                else if (uri.Path?.EndsWith(".wasm", StringComparison.Ordinal) == true)
                    resource.MimeType = "application/wasm";
                return resource;
            }
            return new WebResourceResponse("text/plain", "utf-8", 404, "Not found", null, Stream.Null);
        }
    }
}
