using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>A file Lumi made, brought over from the PC, or why it could not be.</summary>
public readonly record struct ProducedFileDownload(string? Path, string? Error);

/// <summary>
/// Part of a file's text, built on its own as it nears the screen; code keeps its file's grammar. A markdown
/// section that <paramref name="JoinsNext"/> ends mid-text, so the next one sits a blank line below it.
/// </summary>
public sealed record FilePreviewSection(string Text, string? CodeLanguage, bool JoinsNext = false);

/// <summary>Narrow seam so a preview can fetch its file without owning the transport.</summary>
public interface IRemoteFilePreviewSink
{
    Task<ProducedFileDownload> DownloadPreviewFileAsync(
        Guid chatId,
        RemoteAttachment file,
        CancellationToken cancellationToken);
}

/// <summary>
/// One file Lumi made, previewed in its own pane as the desktop's Workspace previews it: images, Markdown,
/// code and text, CSV tables and, where the phone can draw or play them, PDF pages, audio and video.
/// Anything else says so and offers another app.
/// </summary>
/// <remarks>
/// The preview owns what it loads — the downloaded copy, the decoded image and the open PDF — and gives
/// them back once it is closed and no view still shows it, so a pane sliding away never draws a
/// released bitmap.
/// </remarks>
public sealed partial class FilePreviewViewModel : ObservableObject
{
    /// <summary>Sharp at full screen on a tablet and through a 2× zoom on a phone, and no larger.</summary>
    internal static readonly PixelSize MaxImagePixels = new(2048, 3072);

    private readonly Func<CancellationToken, Task<ProducedFileDownload>> _download;
    private readonly Func<CancellationToken, Task<RemoteFileDiff?>>? _readDiff;
    private readonly IPdfPreviewRenderer _pdfRenderer;
    private readonly CancellationTokenSource _lifetime = new();
    private Task<ProducedFileDownload>? _downloadTask;
    private long _loadVersion;
    private int _holders;
    private bool _released;

    public FilePreviewViewModel(
        RemoteAttachment file,
        Guid chatId,
        Func<CancellationToken, Task<ProducedFileDownload>> download,
        IPdfPreviewRenderer? pdfRenderer = null)
        : this(file, chatId, download, false, pdfRenderer)
    {
    }

    internal FilePreviewViewModel(
        RemoteAttachment file,
        Guid chatId,
        Func<CancellationToken, Task<ProducedFileDownload>> download,
        bool usesDesktopViewer,
        IPdfPreviewRenderer? pdfRenderer = null)
    {
        File = file;
        ChatId = chatId;
        UsesDesktopViewer = usesDesktopViewer;
        _download = download;
        _pdfRenderer = pdfRenderer ?? MobilePlatformServices.PdfPreviewRenderer;
        FileName = string.IsNullOrWhiteSpace(file.FileName) ? Strings.Get("FilePreviewFile") : file.FileName;
        _kind = InitialKind();
        SizeText = file.SizeText;
    }

    /// <summary>What Lumi changed in a file. The file itself stays on the PC, so there is none to open or share.</summary>
    internal FilePreviewViewModel(FileDiffSource source, Guid chatId, Func<CancellationToken, Task<RemoteFileDiff?>> readDiff)
        : this(new RemoteAttachment { FileName = source.FileName }, chatId, static _ => Task.FromResult(default(ProducedFileDownload)))
    {
        DiffSource = source;
        _readDiff = readDiff;
        _kind = FilePreviewKind.Diff;
    }

    public RemoteAttachment File { get; }

    /// <summary>What the diff shown is of. Null for a file.</summary>
    internal FileDiffSource? DiffSource { get; }

    public Guid ChatId { get; }

    public Guid? MessageId => File.MessageId;

    public string FileName { get; }

    internal IReadOnlyList<RemoteAttachment> ImageGallery { get; init; } = [];
    internal int ImageGalleryIndex { get; init; }
    internal bool HasImageGallery => ImageGallery.Count > 1;
    private bool UsesDesktopViewer { get; }
    private string? ImagePosition =>
        HasImageGallery ? InteractiveLabels.Current.Format("imagePosition", ImageGalleryIndex + 1, ImageGallery.Count) : null;

    /// <summary>The file's type as its chip names it ("PNG", "MD"), or "File" without an extension.</summary>
    public string TypeLabel => Path.GetExtension(FileName).TrimStart('.') is { Length: > 0 } extension
        ? extension.ToUpperInvariant()
        : Strings.Get("FilePreviewFile");

    /// <summary>
    /// "PDF · 12 pages · 1.4 MB": the type, what it holds once read, and its size once downloaded. Of a diff, what became
    /// of the file, and its folder.
    /// </summary>
    public string Subtitle => string.Join(" · ",
        (DiffSource is null
            ? new[] { ImagePosition, TypeLabel, Pdf?.PageCountText ?? Table?.RowCountText, SizeText }
            : [ActionText, Diff is { } diff ? FilePaths.CompactDirectory(FilePaths.DirectoryOf(diff.Path)) : null])
        .Where(part => !string.IsNullOrEmpty(part)));

    private string? ActionText => Diff?.Operation switch
    {
        null => null,
        "Created" => Strings.Get("FileChange_Created"),
        "Deleted" => Strings.Get("Git_FileKindDeleted"),
        _ => Strings.Get("FileChange_Modified")
    };

    /// <summary>The downloaded copy on this device, once there is one.</summary>
    public string? LocalPath { get; private set; }

    public bool IsClosed { get; private set; }

    [ObservableProperty] private FilePreviewKind _kind;

    [ObservableProperty] private bool _isLoading;

    [ObservableProperty] private string? _errorText;

    [ObservableProperty] private string? _sizeText;

    [ObservableProperty] private string? _text;

    /// <summary>The text in the sections the pane builds one at a time (<see cref="FilePreviewSections"/>).</summary>
    [ObservableProperty] private IReadOnlyList<FilePreviewSection>? _sections;

    [ObservableProperty] private string? _codeLanguage;

    [ObservableProperty] private bool _isTruncated;

    [ObservableProperty] private Bitmap? _image;

    [ObservableProperty] private CsvPreviewTable? _table;

    [ObservableProperty] private RemoteFileDiff? _diff;

    [ObservableProperty] private PdfPreviewViewModel? _pdf;

    /// <summary>An action that needs the file (open, share, save) is fetching or handing it over.</summary>
    [ObservableProperty] private bool _isActionRunning;

    /// <summary>A short word about the last action ("Saved a copy", or why it failed), shown over the file.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionMessage))]
    private string? _actionMessage;

    /// <summary>
    /// The pane is still opening. A file that has arrived waits behind the loading state until it has
    /// landed, so building a long file never stalls the motion.
    /// </summary>
    [ObservableProperty] private bool _isSettling;

    public bool HasActionMessage => !string.IsNullOrWhiteSpace(ActionMessage);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public bool ShowLoading => !HasError && (IsLoading || (IsSettling && Kind != FilePreviewKind.Unsupported)
        || ShowDocument && !DocumentReady);

    private bool CanShowContent => !HasError && !IsSettling;

    public bool ShowImage => CanShowContent && Kind == FilePreviewKind.Image && Image is not null;

    public bool ShowImageViewport => ShowImage || (HasImageGallery && !IsSettling);

    public bool ShowMarkdown => CanShowContent && Kind == FilePreviewKind.Markdown && !string.IsNullOrEmpty(Text);

    public bool ShowCode => CanShowContent && Kind == FilePreviewKind.Code && !ShowOutline && !string.IsNullOrEmpty(Text);

    public bool ShowText => CanShowContent && Kind == FilePreviewKind.Text && !string.IsNullOrEmpty(Text);

    /// <summary>
    /// The text in sections, so the pane builds only the part on screen, a section at a time. Only the viewer that
    /// shows the file gets them, and only once it does: a viewer builds whatever it is given, hidden or not, so the
    /// others get none and nothing is built while the pane still moves.
    /// </summary>
    public IReadOnlyList<FilePreviewSection>? MarkdownSections => ShowMarkdown ? Sections : null;

    /// <inheritdoc cref="MarkdownSections"/>
    public IReadOnlyList<FilePreviewSection>? CodeSections => ShowCode ? Sections : null;

    /// <inheritdoc cref="MarkdownSections"/>
    public IReadOnlyList<FilePreviewSection>? TextSections => ShowText ? Sections : null;

    public bool ShowCsv => CanShowContent && Kind == FilePreviewKind.Csv && Table is not null;

    public bool ShowPdf => CanShowContent && Kind == FilePreviewKind.Pdf && Pdf is not null;

    public bool ShowPresenter => CanShowContent && !IsLoading && LocalPath is not null
        && Kind is FilePreviewKind.Desktop or FilePreviewKind.Html or FilePreviewKind.Media or FilePreviewKind.Document;

    public bool ShowHtml => ShowPresenter && Kind == FilePreviewKind.Html;

    public bool ShowMedia => ShowPresenter && Kind == FilePreviewKind.Media;

    public bool ShowDesktop => ShowPresenter && Kind == FilePreviewKind.Desktop;

    /// <summary>The diff, once it can be drawn: none is built while the pane still moves.</summary>
    public RemoteFileDiff? ShownDiff => CanShowContent ? Diff : null;

    /// <summary>There is a file here to hand to another app.</summary>
    public bool HasFile => DiffSource is null;

    public bool ShowUnsupported => !HasError && !IsLoading && Kind == FilePreviewKind.Unsupported;

    public bool ShowEmpty => CanShowContent && !IsLoading
        && (IsTextual && Text is { Length: 0 } || Kind == FilePreviewKind.Archive && Outline is { Count: 0 });

    /// <summary>The file is on screen, so its actions float over it rather than standing in a card.</summary>
    public bool ShowContentActions =>
        ShowImage || ShowMarkdown || ShowCode || ShowText || ShowCsv || ShowPdf || ShowPresenter || ShowOutline || ShowEmpty;

    private bool IsTextual => Kind is FilePreviewKind.Markdown or FilePreviewKind.Code or FilePreviewKind.Text;

    public bool ShowLimitNotice => CanShowContent && (IsTruncated || Table?.IsLimited == true || Pdf?.IsLimited == true);

    public string LimitNoticeText => Diff is not null
        ? Strings.Get("DiffTruncated")
        : Pdf?.IsLimited == true
            ? Strings.Get("FilePreviewPagesLimited", Pdf.Pages.Count)
            : Table?.IsLimited == true
                ? Strings.Get("FilePreviewRowsLimited", Table.Rows.Count)
                : Strings.Get("FilePreviewTruncated");

    /// <summary>This device can hand the file to another app's share sheet.</summary>
    public bool CanShare => MobilePlatformServices.ProducedFileOpener.CanShareFile(FileName);

    /// <summary>Opening already saves the file (a browser download), so Save would only repeat it.</summary>
    public bool CanSave => !MobilePlatformServices.ProducedFileOpener.OpensBySaving;

    public string OpenLabel => Strings.Get(UsesDesktopViewer ? "FileOpenCopy" :
        MobilePlatformServices.ProducedFileOpener.OpensBySaving ? "FilePreviewDownload" : "FilePreviewOpenWith");

    private static readonly string[] StateProperties =
    [
        nameof(HasError), nameof(ShowLoading), nameof(ShowImage), nameof(ShowImageViewport), nameof(ShowMarkdown), nameof(ShowCode),
        nameof(ShowText), nameof(ShowCsv), nameof(ShowPdf), nameof(ShowHtml), nameof(ShowMedia), nameof(ShowDesktop), nameof(ShowUnsupported),
        nameof(ShowPresenter), nameof(ShowEmpty), nameof(ShownDiff),
        nameof(ShowDocument), nameof(ShowOutline), nameof(AlternateLabel), nameof(ShowZoom), nameof(CanConvert),
        nameof(HasDocumentSelection), nameof(ShowDocumentTools),
        nameof(ShowContentActions), nameof(ShowLimitNotice), nameof(LimitNoticeText), nameof(Subtitle),
        nameof(MarkdownSections), nameof(CodeSections), nameof(TextSections)
    ];

    partial void OnKindChanged(FilePreviewKind value) => NotifyState();

    partial void OnIsLoadingChanged(bool value) => NotifyState();

    partial void OnErrorTextChanged(string? value) => NotifyState();

    partial void OnSizeTextChanged(string? value) => OnPropertyChanged(nameof(Subtitle));

    partial void OnTextChanged(string? value) => NotifyState();

    partial void OnSectionsChanged(IReadOnlyList<FilePreviewSection>? value) => NotifyState();

    partial void OnIsTruncatedChanged(bool value) => NotifyState();

    partial void OnImageChanged(Bitmap? value) => NotifyState();

    partial void OnTableChanged(CsvPreviewTable? value) => NotifyState();

    partial void OnPdfChanged(PdfPreviewViewModel? value) => NotifyState();

    partial void OnDiffChanged(RemoteFileDiff? value) => NotifyState();

    partial void OnIsSettlingChanged(bool value) => NotifyState();

    private void NotifyState()
    {
        foreach (var property in StateProperties)
            OnPropertyChanged(property);
    }

    /// <summary>Downloads (if it can show the file) and reads it. Safe to call again to retry.</summary>
    public async Task LoadAsync()
    {
        if (IsClosed)
            return;

        var version = ++_loadVersion;
        ErrorText = null;
        Kind = InitialKind();
        if (Kind == FilePreviewKind.Unsupported)
        {
            IsLoading = false;
            return;
        }

        IsLoading = true;
        try
        {
            if (_readDiff is not null)
            {
                var diff = await _readDiff(_lifetime.Token).ConfigureAwait(true);
                if (!IsCurrent(version))
                    return;
                Diff = diff;
                IsTruncated = diff?.IsTruncated == true;
                if (diff is null)
                    ErrorText = Strings.Get("ActivityDetailsFailed");
                return;
            }

            var download = await EnsureDownloadedAsync().ConfigureAwait(true);
            if (!IsCurrent(version))
                return;
            if (download.Path is not { } path)
            {
                ErrorText = download.Error ?? Strings.Get("DownloadFileFailed");
                return;
            }

            await ReadAsync(path, version).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (IsClosed)
        {
        }
        catch (Exception ex)
        {
            if (IsCurrent(version))
                ErrorText = ex is OperationCanceledException ? Strings.Get("ConnectionChangedAction") : Describe(ex);
            Trace.TraceWarning($"[Mobile] File preview failed for {FileName}: {ex.Message}");
        }
        finally
        {
            if (IsCurrent(version))
                IsLoading = false;
        }
    }

    [RelayCommand]
    private Task RetryAsync() => LoadAsync();

    /// <summary>
    /// The file on this device, downloading it first if the preview had no reason to (a format the
    /// phone can't draw). One download serves the preview and every action.
    /// </summary>
    public async Task<ProducedFileDownload> EnsureDownloadedAsync()
    {
        if (IsClosed)
            return new ProducedFileDownload(null, null);
        if (LocalPath is { } existing)
            return new ProducedFileDownload(existing, null);

        if (_downloadTask is not { } task || task.IsFaulted || task.IsCanceled
            || (task.IsCompletedSuccessfully && task.Result.Path is null))
        {
            _downloadTask = task = _download(_lifetime.Token);
        }

        var result = await task.ConfigureAwait(true);
        if (result.Path is { } path)
        {
            if (IsClosed)
            {
                DeleteQuietly(path);
                return new ProducedFileDownload(null, null);
            }

            if (LocalPath is null)
            {
                LocalPath = path;
                SizeText = FilePreviewContent.FormatSize(new FileInfo(path).Length);
            }
        }

        return result.Path is null ? result : new ProducedFileDownload(LocalPath, null);
    }

    private async Task ReadAsync(string path, long version)
    {
        var token = _lifetime.Token;
        switch (Kind)
        {
            case FilePreviewKind.Archive:
                var outline = await Task.Run(() => FilePreviewOutline.ReadArchive(path, token), token);
                if (IsCurrent(version))
                    ApplyOutline(outline);
                return;

            case FilePreviewKind.Document:
                // Keep the parser's input well below the transport cap on a phone.
                if (new FileInfo(path).Length > MaxDocumentBytes)
                    DocumentFailed("ooxml-resource-limit");
                return;

            case FilePreviewKind.Desktop:
            case FilePreviewKind.Html:
            case FilePreviewKind.Media:
                // These presenters read the file themselves. Never decode it twice.
                return;

            case FilePreviewKind.Image:
                var bitmap = await StrataImageViewport.LoadImageAsync(path, MaxImagePixels, token).ConfigureAwait(true);
                if (!IsCurrent(version))
                {
                    bitmap.Dispose();
                    return;
                }
                Image = bitmap;
                return;

            case FilePreviewKind.Pdf:
                var pdf = await PdfPreviewViewModel.OpenAsync(_pdfRenderer, path, token).ConfigureAwait(true);
                if (!IsCurrent(version))
                {
                    pdf.Dispose();
                    return;
                }
                Pdf = pdf;
                return;

            case FilePreviewKind.Csv:
                var csvText = await FilePreviewText.ReadAsync(path, token).ConfigureAwait(true);
                if (!IsCurrent(version))
                    return;
                if (csvText is null)
                {
                    Kind = FilePreviewKind.Unsupported;
                    return;
                }
                var delimiter = Path.GetExtension(FileName).Equals(".tsv", StringComparison.OrdinalIgnoreCase)
                    ? '\t' : (char?)null;
                var table = await Task.Run(() => CsvPreviewTable.Parse(csvText.Text, csvText.IsTruncated, delimiter, token), token)
                    .ConfigureAwait(true);
                if (!IsCurrent(version))
                    return;
                IsTruncated = csvText.IsTruncated && !table.IsLimited;
                Table = table;
                return;

            default:
                var text = await FilePreviewText.ReadAsync(path, token).ConfigureAwait(true);
                if (!IsCurrent(version))
                    return;
                if (text is null)
                {
                    Kind = FilePreviewKind.Unsupported;
                    return;
                }
                if (Kind == FilePreviewKind.Unknown)
                    Kind = FilePreviewKind.Text;
                await DisplayTextAsync(text, Kind, version);
                return;
        }
    }

    private async Task DisplayTextAsync(FilePreviewText content, FilePreviewKind kind, long version)
    {
        var language = kind == FilePreviewKind.Code && content.Text.Length <= FilePreviewContent.MaxHighlightedCharacters
            ? FilePreviewContent.CodeLanguage(FileName)
            : null;
        var sections = await Task.Run(() => FilePreviewSections.Split(kind, content.Text)
            .Select(section => new FilePreviewSection(section.Text, language, section.JoinsNext))
            .ToArray(), _lifetime.Token);
        if (!IsCurrent(version))
            return;
        CodeLanguage = language;
        IsTruncated = content.IsTruncated;
        Sections = sections;
        Text = content.Text;
        Kind = kind;
    }

    private FilePreviewKind InitialKind()
    {
        if (_readDiff is not null)
            return FilePreviewKind.Diff;
        if (UsesDesktopViewer)
            return FilePreviewKind.Desktop;

        var kind = FilePreviewContent.Classify(FileName);
        if (kind == FilePreviewKind.Document && MobilePlatformServices.DocumentPreviewFactory is null)
            return DocumentFormat == "svg" ? FilePreviewKind.Code : FilePreviewKind.Unsupported;
        if (kind == FilePreviewKind.Html && MobilePlatformServices.HtmlPreviewFactory is null)
            return FilePreviewKind.Code;
        if (kind == FilePreviewKind.Media && MobilePlatformServices.MediaPreviewPlayer?.CanPlay(FileName) != true)
            return FilePreviewKind.Unsupported;
        return kind == FilePreviewKind.Pdf && !_pdfRenderer.IsAvailable ? FilePreviewKind.Unsupported : kind;
    }

    /// <summary>
    /// The player could not play the file after all, so the pane offers it to another app instead, from
    /// the copy it already has.
    /// </summary>
    internal void MediaFailed()
    {
        if (!IsClosed && Kind == FilePreviewKind.Media)
            Kind = FilePreviewKind.Unsupported;
    }

    private bool IsCurrent(long version) => !IsClosed && version == _loadVersion;

    private static string Describe(Exception ex) => ex switch
    {
        InvalidDataException or CsvPreviewFormatException => Strings.Get("FilePreviewInvalid"),
        IOException or UnauthorizedAccessException => Strings.Get("FilePreviewUnreadable"),
        _ => Strings.Get("FilePreviewFailed")
    };

    // ── Ownership ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Something still uses this preview: a pane showing it, or an action on its file. A closed preview
    /// keeps its resources until the last of them lets go.
    /// </summary>
    internal void Retain() => _holders++;

    /// <summary>A pane or action let go of this preview, so a closed one can give back what it holds.</summary>
    internal void Release()
    {
        if (_holders > 0)
            _holders--;
        if (IsClosed && _holders == 0)
            ReleaseResources();
    }

    /// <summary>The preview left the chat. Work stops at once; resources go once nothing uses them.</summary>
    internal void Close()
    {
        if (IsClosed)
            return;

        IsClosed = true;
        _lifetime.Cancel();
        if (_holders == 0)
            ReleaseResources();
    }

    private void ReleaseResources()
    {
        if (_released)
            return;

        _released = true;
        var image = Image;
        Image = null;
        image?.Dispose();
        var pdf = Pdf;
        Pdf = null;
        pdf?.Dispose();
        if (LocalPath is { } path)
            DeleteQuietly(path);
    }

    internal static void DeleteQuietly(string path)
    {
        try
        {
            if (System.IO.File.Exists(path))
                System.IO.File.Delete(path);
        }
        catch (IOException ex)
        {
            Trace.TraceWarning($"[Mobile] Preview copy could not be deleted: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Trace.TraceWarning($"[Mobile] Preview copy could not be deleted: {ex.Message}");
        }
    }
}
