using System.Diagnostics;
using System.Text.Json;
using System.Xml;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class FilePreviewViewModel
{
    internal const int MaxDocumentBytes = 24 * 1024 * 1024;
    internal string DocumentFormat => Path.GetExtension(FileName).TrimStart('.').ToLowerInvariant();
    internal string? DocumentPosition { get; set; }
    internal bool DocumentReady { get; private set; }

    [ObservableProperty] private string? _selectedWords;
    [ObservableProperty] private string? _selectionLocation;
    [ObservableProperty] private IReadOnlyList<FileOutlineItem>? _outline;
    [ObservableProperty] private string? _unsupportedReason;
    public string UnsupportedDetail => UnsupportedReason ?? Strings.Get("FilePreviewUnsupportedDetail");
    partial void OnUnsupportedReasonChanged(string? value) => OnPropertyChanged(nameof(UnsupportedDetail));

    public bool ShowOutline => CanShowContent && Outline is { Count: > 0 };
    public bool ShowDocument => ShowPresenter && Kind == FilePreviewKind.Document;
    public bool ShowZoom => ShowDocument && DocumentReady && DocumentFormat is "docx" or "pptx" or "xlsx";
    public bool HasDocumentSelection => ShowZoom && !string.IsNullOrWhiteSpace(SelectedWords);
    public bool ShowDocumentTools => ShowZoom || AlternateLabel is not null;
    public bool CanConvert => ShowUnsupported && DocumentFormat is "doc" or "xls" or "ppt" or "odt" or "ods" or "odp"
        or "docx" or "xlsx" or "pptx" or "rtf";

    public string? AlternateLabel => DocumentFormat switch
    {
        "docx" or "pptx" when ShowZoom => Strings.Get("FileReader"),
        "svg" when ShowDocument && DocumentReady => Strings.Get("FileSource"),
        "docx" or "pptx" when ShowMarkdown => Strings.Get("FileOriginal"),
        "svg" when ShowCode && MobilePlatformServices.DocumentPreviewFactory is not null => Strings.Get("FileOriginal"),
        "json" or "xml" when ShowOutline => Strings.Get("FileSource"),
        "json" or "xml" when ShowCode && !IsTruncated => Strings.Get("FileOutline"),
        _ => null
    };

    partial void OnOutlineChanged(IReadOnlyList<FileOutlineItem>? value) => NotifyState();
    partial void OnSelectedWordsChanged(string? value) => OnPropertyChanged(nameof(HasDocumentSelection));

    private void ApplyOutline(FilePreviewOutline outline)
    {
        Outline = outline.Items;
        IsTruncated = outline.IsLimited;
    }

    internal async Task ToggleAlternateAsync()
    {
        if (IsClosed || LocalPath is not { } path)
            return;
        if (ShowOutline)
        {
            Outline = null;
            IsTruncated = false;
        }
        else if (ShowCode && DocumentFormat is "json" or "xml" && Text is { } text)
        {
            try
            {
                var result = await Task.Run(() => FilePreviewOutline.Parse(DocumentFormat, text), _lifetime.Token);
                if (!IsClosed)
                    ApplyOutline(result);
            }
            catch (OperationCanceledException) when (IsClosed) { }
            catch (Exception ex) when (ex is JsonException or XmlException)
            {
                ActionMessage = Strings.Get("FilePreviewInvalid");
            }
        }
        else if (ShowDocument && DocumentFormat == "svg")
        {
            try
            {
                var source = await FilePreviewText.ReadAsync(path, _lifetime.Token);
                if (source is null)
                    ActionMessage = Strings.Get("FilePreviewInvalid");
                else
                    await DisplayTextAsync(source, FilePreviewKind.Code, _loadVersion);
            }
            catch (OperationCanceledException) when (IsClosed) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ActionMessage = Describe(ex);
            }
        }
        else if (ShowCode || ShowMarkdown)
        {
            DocumentReady = false;
            SelectedWords = null;
            Kind = FilePreviewKind.Document;
            Text = null;
            Sections = null;
            IsTruncated = false;
        }
    }

    internal void DocumentEvent(string kind, string value)
    {
        switch (kind)
        {
            case "ready":
                DocumentReady = true;
                NotifyState();
                break;
            case "position" when value.Length <= 4096:
                DocumentPosition = value;
                break;
            case "selectionLimit":
                SelectionLocation = null;
                SelectedWords = null;
                ActionMessage = Strings.Get("FileSelectionTooLarge");
                break;
            case "selection" when value.Length <= 2400 && value.IndexOf('\n') is var at && at >= 0:
                if (ActionMessage == Strings.Get("FileSelectionTooLarge"))
                    ActionMessage = null;
                SelectionLocation = value[..at];
                SelectedWords = value[(at + 1)..].Trim();
                break;
            case "reader" when DocumentFormat is "docx" or "pptx":
                _ = ShowReaderAsync(value);
                break;
            case "failed":
                DocumentFailed(value);
                break;
        }
    }

    private async Task ShowReaderAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            ActionMessage = Strings.Get("FilePreviewEmpty");
            return;
        }
        try
        {
            var count = Math.Min(FilePreviewText.MaxCharacters, text.Length);
            if (char.IsHighSurrogate(text[count - 1]))
                count--;
            // A document's embedded images are not local paths on this device.
            var words = RemoteMarkdownImages.ToSelectionText(text[..count]).Replace(@"\:", ":");
            await DisplayTextAsync(new FilePreviewText(words, count < text.Length), FilePreviewKind.Markdown, _loadVersion);
        }
        catch (OperationCanceledException) when (IsClosed) { }
    }

    private void DocumentFailed(string reason)
    {
        Trace.TraceWarning($"[Preview] Could not render {DocumentFormat}: {reason}");
        UnsupportedReason = Strings.Get(reason switch
        {
            "encrypted" or "unsupported-encryption" => "FileProtected",
            "ooxml-resource-limit" => "FileTooComplex",
            "not-ooxml" => "FilePreviewInvalid",
            _ => "FilePreviewUnsupportedDetail"
        });
        Kind = FilePreviewKind.Unsupported;
    }
}
