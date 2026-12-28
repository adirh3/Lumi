using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;

namespace Lumi.Mobile.Views;

/// <summary>The packaged viewer draws the file. Its controls, selections and drafts belong to Lumi.</summary>
internal abstract class DocumentPreview(FilePreviewViewModel preview) : NativeControlHost
{
    protected FilePreviewViewModel Preview => preview;
    internal abstract void RequestReader();
    internal abstract void Zoom(int step);

    protected void Report(string kind, string value)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (this.IsAttachedToVisualTree() && !preview.IsClosed && preview.ShowDocument)
                preview.DocumentEvent(kind, value);
        });
    }
}
