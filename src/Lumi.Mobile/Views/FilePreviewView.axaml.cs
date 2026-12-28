using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Views;

/// <summary>
/// The preview pane's content: the file and its actions. The shell decides where the pane sits —
/// over the chat on one pane, beside it on two — and tells this view which.
/// </summary>
public partial class FilePreviewView : UserControl
{
    /// <summary>Beside the chat the pane closes with ✕ at its corner; over it, Back leads to the chat.</summary>
    public static readonly StyledProperty<bool> IsBesideChatProperty =
        AvaloniaProperty.Register<FilePreviewView, bool>(nameof(IsBesideChat));

    /// <summary>The file's actions are in the header, as in a desktop's Workspace, rather than floating over it.</summary>
    public static readonly StyledProperty<bool> ActsInHeaderProperty =
        AvaloniaProperty.Register<FilePreviewView, bool>(nameof(ActsInHeader));


    /// <summary>The floating actions' height and gap. The end of a file scrolls clear of them (the margins in the markup).</summary>
    private const double MinimumActionsClearance = 96;

    /// <summary>
    /// The space below a markdown section, given whether the next one continues its text and its font size:
    /// a blank line of that text then, else the space markdown leaves between its blocks.
    /// </summary>
    public static readonly FuncMultiValueConverter<object?, Thickness> SectionSpacing = new(values =>
    {
        var (joinsNext, fontSize) = values.ToArray() is [bool joins, double size] ? (joins, size) : (false, 0d);
        return new Thickness(0, 0, 0, joinsNext && fontSize > 0
            ? fontSize * StrataMarkdown.TextLineHeightRatio
            : StrataMarkdown.BlockSpacing);
    });

    private static readonly TimeSpan ActionMessageDuration = TimeSpan.FromSeconds(4);

    private FilePreviewViewModel? _preview;
    private IDisposable? _messageTimer;
    private bool _initialized;

    /// <summary>Supplied by the desktop window that owns the native preview controls.</summary>
    public Func<FilePreviewViewModel, Control>? DesktopPreviewFactory { get; set; }

    internal void EnsureInitialized()
    {
        if (!_initialized)
            InitializeContent();
    }

    private void InitializeContent()
    {
        _initialized = true;
        AvaloniaXamlLoader.Load(this);
        this.FindControl<StrataImageViewport>("PreviewImage")!.NavigateRequested += (_, step) => StepImage(step);
        StrataTextSelection.SetTouchActions(this,
        [
            new StrataTextSelectionAction(Strings.Get("FileAsk"), StrataIcons.Reply, QuoteSelection(comment: false)),
            new StrataTextSelectionAction(Strings.Get("CommentAction"), StrataIcons.ChatMessage, QuoteSelection(comment: true))
        ]);
        this.FindControl<StackPanel>("PreviewActionsHost")!.SizeChanged += (_, _) => ApplyNativePreviewClearance();
        ApplyChrome();
    }

    public bool IsBesideChat
    {
        get => GetValue(IsBesideChatProperty);
        set => SetValue(IsBesideChatProperty, value);
    }

    public bool ActsInHeader
    {
        get => GetValue(ActsInHeaderProperty);
        set => SetValue(ActsInHeaderProperty, value);
    }


    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_initialized && (change.Property == IsBesideChatProperty || change.Property == ActsInHeaderProperty))
            ApplyChrome();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_preview is not null)
            _preview.PropertyChanged -= OnPreviewPropertyChanged;
        _messageTimer?.Dispose();
        _messageTimer = null;
        _preview = DataContext as FilePreviewViewModel;
        if (_preview is not null)
            EnsureInitialized();
        if (!_initialized)
            return;
        if (this.FindControl<StrataImageViewport>("PreviewImage") is { } viewport)
        {
            var preview = _preview;
            viewport.SetGalleryNeighbors(
                preview is { HasImageGallery: true, ImageGalleryIndex: > 0 }
                    ? () => FindShell()?.Chat.GetAdjacentPreviewImage(preview, -1) : null,
                preview is { HasImageGallery: true } && preview.ImageGalleryIndex + 1 < preview.ImageGallery.Count
                    ? () => FindShell()?.Chat.GetAdjacentPreviewImage(preview, 1) : null);
        }
        if (_preview is not null)
            _preview.PropertyChanged += OnPreviewPropertyChanged;
        this.FindControl<ContentControl>("PreviewPresenter")!.Content = null;
        SyncPresenter();
        ResetScrollPositions();
    }

    private void OnPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FilePreviewViewModel.ShowPresenter))
            SyncPresenter();

        if (e.PropertyName == nameof(FilePreviewViewModel.HasDocumentSelection) && _preview is { HasDocumentSelection: true })
        {
            var chat = FindShell()?.Chat;
            this.FindControl<Button>("PreviewAsk")!.IsVisible = chat?.CanQuoteFile(_preview, false) == true;
            this.FindControl<Button>("PreviewComment")!.IsVisible = chat?.CanQuoteFile(_preview, true) == true;
        }

        if (e.PropertyName != nameof(FilePreviewViewModel.ActionMessage)
            || sender is not FilePreviewViewModel { ActionMessage: { Length: > 0 } message } preview)
            return;

        // A word about an action stays a moment, then gets out of the file's way.
        _messageTimer?.Dispose();
        _messageTimer = DispatcherTimer.RunOnce(() =>
        {
            if (preview.ActionMessage == message)
                preview.ActionMessage = null;
        }, ActionMessageDuration);
    }

    private void StepImage(int step)
    {
        if (_preview is { } preview)
            FindShell()?.Chat.StepImagePreview(preview, step);
    }

    private void SyncPresenter()
    {
        var host = this.FindControl<ContentControl>("PreviewPresenter")!;
        if (_preview is not { ShowPresenter: true, LocalPath: { } path } preview)
        {
            host.Content = null;
            return;
        }
        if (host.Content is not null)
            return;

        try
        {
            host.Content = preview.Kind switch
            {
                FilePreviewKind.Desktop => DesktopPreviewFactory?.Invoke(preview),
                FilePreviewKind.Document => MobilePlatformServices.DocumentPreviewFactory?.Invoke(preview),
                FilePreviewKind.Html => MobilePlatformServices.HtmlPreviewFactory?.Invoke(path, preview.FileName),
                FilePreviewKind.Media => MobilePlatformServices.MediaPreviewPlayer?.Create(path, preview.FileName,
                    () => Dispatcher.UIThread.Post(preview.MediaFailed)),
                _ => null
            } ?? throw new InvalidOperationException($"No presenter for {preview.Kind}.");
        }
        catch (Exception ex)
        {
            preview.ErrorText = Strings.Get("FilePreviewFailed");
            Trace.TraceWarning($"[Mobile] {preview.Kind} preview failed: {ex}");
        }
    }

    private void ApplyChrome()
    {
        this.FindControl<Button>("PreviewBackButton")!.IsVisible = !IsBesideChat;
        this.FindControl<Button>("PreviewCloseButton")!.IsVisible = IsBesideChat;
        this.FindControl<Panel>("PreviewHeaderActions")!.IsVisible = ActsInHeader;
        this.FindControl<Panel>("PreviewFloatingActions")!.IsVisible = !ActsInHeader;
        ApplyNativePreviewClearance();
    }

    private void ApplyNativePreviewClearance()
    {
        var actions = this.FindControl<StackPanel>("PreviewActionsHost")!;
        // Native browser content sits above the canvas, so leave the complete action chrome clear.
        var clearance = actions.Bounds.Height > 0 ? actions.Bounds.Height + actions.Margin.Bottom + 8 : 0;
        this.FindControl<ContentControl>("PreviewPresenter")!.Margin = new Thickness(0, 0, 0,
            ActsInHeader ? clearance : Math.Max(MinimumActionsClearance, clearance));
    }

    /// <summary>A different file starts at its top.</summary>
    private void ResetScrollPositions()
    {
        foreach (var name in new[]
                 {
                     "PreviewMarkdownScroll", "PreviewCodeScroll", "PreviewTextScroll", "PreviewCsvScroll",
                     "PreviewCsvRowsScroll", "PreviewPdfScroll"
                 })
        {
            if (this.FindControl<ScrollViewer>(name) is { } scroll)
                scroll.Offset = default;
        }
    }

    private MobileShellViewModel? FindShell() =>
        this.FindAncestorOfType<MobileShellView>()?.DataContext as MobileShellViewModel;

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        FindShell()?.Chat.CloseFilePreviewCommand.Execute(null);
        e.Handled = true;
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e) => FindShell()?.Chat.RefreshFilePreview();

    private DocumentPreview? Document => this.FindControl<ContentControl>("PreviewPresenter")?.Content as DocumentPreview;

    private async void OnAlternateClick(object? sender, RoutedEventArgs e)
    {
        if (_preview is not { } preview)
            return;
        if (preview.DocumentFormat is "docx" or "pptx" && Document is { } document)
            document.RequestReader();
        else
            await preview.ToggleAlternateAsync();
    }

    private void OnZoomOut(object? sender, RoutedEventArgs e) => Document?.Zoom(-1);
    private void OnZoomIn(object? sender, RoutedEventArgs e) => Document?.Zoom(1);
    private void OnFit(object? sender, RoutedEventArgs e) => Document?.Zoom(0);

    private void OnOutlineTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control row && row.FindAncestorOfType<TreeViewItem>() is { ItemCount: > 0 } item)
        {
            item.IsExpanded = !item.IsExpanded;
            e.Handled = true;
        }
    }

    private RelayCommand<StrataTextSelectionRequest> QuoteSelection(bool comment) => new(
        request => Quote(request?.Text, null, comment),
        request => request?.Text.Length > 0 && FindShell()?.Chat.CanQuoteFile(_preview, comment) == true);

    private void OnAskClick(object? sender, RoutedEventArgs e) => Quote(_preview?.SelectedWords, _preview?.SelectionLocation, false);
    private void OnCommentClick(object? sender, RoutedEventArgs e) => Quote(_preview?.SelectedWords, _preview?.SelectionLocation, true);

    private void Quote(string? words, string? location, bool comment)
    {
        if (_preview is { } preview && !string.IsNullOrWhiteSpace(words))
            FindShell()?.Chat.QuoteFile(preview, words, location, comment, IsBesideChat);
    }

    private void OnConvertClick(object? sender, RoutedEventArgs e)
    {
        if (_preview is { } preview)
            FindShell()?.Chat.DraftConversion(preview, IsBesideChat);
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_preview is not { SelectedWords: { } text } preview)
            return;
        try
        {
            await ChatDetailView.CopyMessageTextAsync(this, text);
        }
        catch (Exception error)
        {
            preview.ActionMessage = Strings.Get("CopyMessageFailed");
            Trace.TraceWarning($"[Preview] Copy failed: {error.Message}");
        }
    }

    /// <summary>Opens the file in another app, or keeps a copy when no app on the device opens it.</summary>
    private void OnOpenClick(object? sender, RoutedEventArgs e) =>
        _ = RunFileActionAsync("OpenFileFailed", async (preview, path, topLevel) =>
        {
            if (await MobilePlatformServices.ProducedFileOpener.TryOpenAsync(
                    path, preview.FileName, CancellationToken.None))
            {
                return;
            }

            await SaveCopyAsync(preview, path, topLevel, openAfterSaving: true);
        });

    private void OnShareClick(object? sender, RoutedEventArgs e) =>
        _ = RunFileActionAsync("FilePreviewShareFailed", async (preview, path, _) =>
        {
            if (!await MobilePlatformServices.ProducedFileOpener.TryShareAsync(
                    path, preview.FileName, CancellationToken.None))
            {
                preview.ActionMessage = Strings.Get("FilePreviewShareFailed");
            }
        });

    private void OnSaveClick(object? sender, RoutedEventArgs e) =>
        _ = RunFileActionAsync("FilePreviewSaveFailed", (preview, path, topLevel) =>
            SaveCopyAsync(preview, path, topLevel, openAfterSaving: false));

    /// <summary>
    /// Runs an action on the file on this device, fetching it first if the preview had no reason to.
    /// A web app holds its reload until the action is done, as it always has for opening a file.
    /// </summary>
    private async Task RunFileActionAsync(
        string failureKey,
        Func<FilePreviewViewModel, string, TopLevel, Task> action)
    {
        if (DataContext is not FilePreviewViewModel { IsActionRunning: false, IsClosed: false } preview
            || TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return;
        }

        var shell = FindShell();
        preview.IsActionRunning = true;
        preview.ActionMessage = null;
        // The action holds the file: another file opened meanwhile closes this preview, but its copy
        // stays until the platform has taken it.
        preview.Retain();
        shell?.BeginPendingRemoteAction();
        try
        {
            var file = await preview.EnsureDownloadedAsync();
            if (preview.IsClosed)
                return;
            if (file.Path is not { } path)
            {
                preview.ActionMessage = file.Error ?? Strings.Get("DownloadFileFailed");
                return;
            }

            await action(preview, path, topLevel);
        }
        catch (OperationCanceledException) when (preview.IsClosed)
        {
        }
        catch (Exception ex)
        {
            if (!preview.IsClosed)
                preview.ActionMessage = Strings.Get(failureKey);
            Trace.TraceWarning($"[Mobile] File preview action failed for {preview.FileName}: {ex}");
        }
        finally
        {
            preview.IsActionRunning = false;
            preview.Release();
            shell?.EndPendingRemoteAction();
        }
    }

    private static async Task SaveCopyAsync(
        FilePreviewViewModel preview, string path, TopLevel topLevel, bool openAfterSaving)
    {
        using var destination = await topLevel.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = Strings.Get("SaveLumiFile"),
                SuggestedFileName = preview.FileName
            });
        if (destination is null)
            return;

        await ProducedFileExport.CopyAndVerifyAsync(
            path,
            destination.OpenWriteAsync,
            destination.OpenReadAsync,
            CancellationToken.None);

        if (!openAfterSaving)
            preview.ActionMessage = Strings.Get("FilePreviewSaved");
        else if (!await topLevel.Launcher.LaunchFileAsync(destination))
            preview.ActionMessage = Strings.Get("DownloadedFileCannotOpen");
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _messageTimer?.Dispose();
        _messageTimer = null;
        base.OnDetachedFromVisualTree(e);
    }
}
