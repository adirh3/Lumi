using System.Runtime.InteropServices.JavaScript;
using Avalonia.Browser;
using Avalonia.Platform;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;

namespace Lumi.Mobile.Browser;

internal sealed class BrowserDocumentPreview(FilePreviewViewModel preview) : DocumentPreview(preview)
{
    private static readonly Dictionary<int, BrowserDocumentPreview> Active = [];
    private static int _nextId;
    private int _id;
    private JSObject? _host;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _id = ++_nextId;
        _host = BrowserInterop.CreateDocumentPreview(_id, File.ReadAllBytes(Preview.LocalPath!),
            Preview.DocumentFormat, Preview.FileName, Preview.DocumentPosition);
        Active.Add(_id, this);
        return new JSObjectControlHandle(_host);
    }

    internal static void Receive(int id, string kind, string value)
    {
        if (Active.TryGetValue(id, out var preview))
            preview.Report(kind, value);
    }

    internal override void RequestReader() => Send("read");
    internal override void Zoom(int step) => Send(step.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private void Send(string action)
    {
        if (_host is not null)
            BrowserInterop.DocumentPreviewAction(_host, action);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Active.Remove(_id);
        _host = null;
        if (control is JSObjectControlHandle handle)
            BrowserInterop.DestroyDocumentPreview(handle.Object);
        base.DestroyNativeControlCore(control);
    }
}

internal static partial class BrowserInterop
{
    [JSImport("createDocumentPreview", "./browserHost.js")]
    internal static partial JSObject CreateDocumentPreview(int id, byte[] data, string format, string title, string? position);

    [JSImport("documentPreviewAction", "./browserHost.js")]
    internal static partial void DocumentPreviewAction(JSObject host, string action);

    [JSImport("destroyDocumentPreview", "./browserHost.js")]
    internal static partial void DestroyDocumentPreview(JSObject host);

    [JSExport]
    internal static Task DocumentPreviewEvent(int id, string kind, string value) =>
        BrowserUiThread.InvokeAsync(() => BrowserDocumentPreview.Receive(id, kind, value));
}
