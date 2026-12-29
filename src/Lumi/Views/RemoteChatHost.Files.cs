using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Views;

/// <summary>
/// Files of this computer for the other one's chat, dropped on it or pasted into its composer as into this computer's own
/// chats. They are read here and sent to the computer that has the chat.
/// </summary>
public partial class RemoteChatHost
{
    private Control CreateFilePreview(FilePreviewViewModel file)
    {
        var path = file.LocalPath ?? throw new InvalidOperationException("The download is not ready.");
        var shell = (MobileShellViewModel)DataContext!;
        var resources = new PreviewResources(token => shell.ReadPreviewAssetsAsync(file, token));
        var view = new FilePreviewView { PrepareMarkdown = resources.PrepareMarkdownAsync };
        view.DetachedFromVisualTree += (_, _) => resources.Dispose();
        view.Loaded += async (_, _) =>
        {
            if (file.IsClosed)
                return;
            await FilePreviewView.PresentAsync(path, () => ShowHtmlAsync(view, file, path, resources), error =>
            {
                if (file.IsClosed || !view.IsAttachedToVisualTree())
                    return Task.CompletedTask;
                if (error is null)
                    return view.ShowFileAsync(path);
                view.ShowUnavailable(path, error);
                return Task.CompletedTask;
            });
        };
        return view;
    }

    private async Task ShowHtmlAsync(FilePreviewView view, FilePreviewViewModel file, string path, PreviewResources resources)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is not MainViewModel main)
            throw new InvalidOperationException("There is no desktop window for the preview.");

        string isolatedPath;
        try
        {
            isolatedPath = await resources.PrepareHtmlAsync(path);
        }
        catch (OperationCanceledException) when (file.IsClosed || !view.IsAttachedToVisualTree())
        {
            return;
        }
        if (file.IsClosed || !view.IsAttachedToVisualTree())
            return;

        // Never navigate a signed-in chat browser to a file from a different computer.
        var browserView = new BrowserView { ShowBrowserChrome = false };
        var browser = new BrowserService(Path.Combine(DataStore.AppDirectory, "preview-browser-data"));
        browserView.DetachedFromVisualTree += async (_, _) =>
        {
            browserView.ClearBrowserService();
            await browser.DisposeAsync();
        };
        view.ShowBrowser(browserView);
        browser.SetTheme(ActualThemeVariant == ThemeVariant.Dark);
        browserView.SetBrowserService(browser, main.DataStore);
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
        if (file.IsClosed || !browserView.IsAttachedToVisualTree())
            return;
        browserView.RefreshBounds();
        browserView.ShowCurrentController();
        await browser.NavigateAsync(new Uri(isolatedPath).AbsoluteUri);
    }

    private void TakeFiles()
    {
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(StrataChatComposer.ClipboardImagePasteRequestedEvent, OnPasteRequested);
    }

    // An edit keeps the files its message was sent with.
    private MobileChatViewModel? Receiver => (DataContext as MobileShellViewModel)?.Chat is { IsComposerEditing: false } chat ? chat : null;

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var takes = Receiver is not null && DroppedFileMaterializer.HasDroppableFiles(e.DataTransfer);
        e.DragEffects = takes ? DragDropEffects.Copy : DragDropEffects.None;
        if (Receiver is { } chat)
            chat.IsFileOver = takes;
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => EndDrag();

    private void EndDrag()
    {
        if (DataContext is MobileShellViewModel { Chat: { } chat })
            chat.IsFileOver = false;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        EndDrag();
        e.Handled = true;
        if (Receiver is not { } chat)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var dropped = DroppedFileMaterializer.CollectDrop(e.DataTransfer);
        e.DragEffects = dropped.HasAnyWork ? DragDropEffects.Copy : DragDropEffects.None;
        if (dropped.HasAnyWork)
            _ = chat.AttachHere().AddAsync(CollectFilesAsync(dropped));
    }

    private async Task<IEnumerable<AttachmentSource>> CollectFilesAsync(DroppedFileMaterializer.CollectedDrop dropped)
    {
        var materialized = DroppedFileMaterializer.MaterializeStorageFilesAsync(dropped.VirtualFiles);
        // OLE needs the drop to return to the source app before we ask for the files it promised.
        await Dispatcher.UIThread.InvokeAsync(FocusComposer, DispatcherPriority.Background);
        var paths = dropped.LocalPaths;
        paths.AddRange(await materialized);
        if (dropped.AsyncFallback is { } fetch)
            paths.AddRange(await fetch());
        return paths.Select(AttachmentSource.FromPath);
    }

    private async void OnPasteRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not StrataChatComposer composer || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        var draft = Receiver?.AttachHere();
        try
        {
            using var pasted = await clipboard.TryGetDataAsync();
            if (pasted is null)
                return;
            if (await DroppedFileMaterializer.CollectPasteAsync(pasted) is { Count: > 0 } files)
            {
                await (draft?.AddAsync(files) ?? Task.CompletedTask);
            }
            // Office also copies a picture of rich text; keep the editable content, not that picture.
            else if (await ChatClipboardText.ReadAsync(pasted, await clipboard.TryGetTextAsync()) is { Length: > 0 } text)
            {
                composer.InsertTextAtSelection(text);
            }
            else if (draft is not null
                     && await ClipboardImage.TryGetImageAsync(pasted, OperatingSystem.IsMacOS() ? MacOsNative.TryConvertImageToPng : null)
                         is { } picture)
            {
                using (picture)
                using (var png = new MemoryStream())
                {
                    picture.Save(png, PngBitmapEncoderOptions.Default);
                    await draft.AddAsync($"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}.png", png.ToArray());
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Devices] The clipboard couldn't be read: {ex.Message}");
        }
    }
}