using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileChatViewModel
{
    /// <summary>
    /// The file that is open in the preview pane: beside the chat when there is room, over it
    /// otherwise. It belongs to this chat and closes with it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilePreviewOpen), nameof(HasPreview))]
    private FilePreviewViewModel? _filePreview;
    private readonly Dictionary<int, FilePreviewViewModel> _imageGalleryPreviews = [];

    // Only the quote travels to the PC. The link back to its file belongs to this draft.
    private sealed record FileSelection(RemoteAttachment File, string Quote, string? Position)
    {
        public bool Matches(Guid messageId, string quote) => File.MessageId == messageId && Quote == quote;
    }

    private FileSelection[] _fileSelections = [];

    private bool IsQuoted(FileSelection source) =>
        PendingReply is { } reply && source.Matches(reply.MessageId, reply.Quote)
        || PendingComments.Any(item => source.Matches(item.Comment.MessageId, item.Comment.Quote));

    public bool IsFilePreviewOpen => FilePreview is not null;

    /// <summary>Opens a file Lumi announced in the preview, replacing any file already in it.</summary>
    [RelayCommand]
    private void OpenFilePreview(RemoteAttachment? file) => OpenAttachmentPreview(file);

    internal void OpenAttachmentPreview(RemoteAttachment? file, IEnumerable<RemoteAttachment>? siblings = null,
        Func<IReadOnlyList<RemoteAttachment>, int, bool>? openGallery = null)
    {
        List<RemoteAttachment>? images = null;
        var index = 0;
        if (file is not null && siblings is not null && RemoteMarkdownImages.HasImageExtension(file.FileName))
        {
            images = siblings.Where(attachment => attachment.DownloadId.HasValue
                && RemoteMarkdownImages.HasImageExtension(attachment.FileName)).ToList();
            index = images.IndexOf(file);
        }
        if (images is not { Count: > 1 } || index < 0)
            ShowFilePreview(file, [], 0);
        else if (!ShowsLikePc)
            ShowFilePreview(file, images, index);
        else if (openGallery?.Invoke(images, index) != true)
            ShowFilePreview(file, [], 0);
    }

    internal void StepImagePreview(FilePreviewViewModel from, int step)
    {
        if (!ReferenceEquals(from, FilePreview) || from.IsClosed)
            return;

        var index = from.ImageGalleryIndex + step;
        if (_imageGalleryPreviews.TryGetValue(index, out var next))
        {
            FilePreview = next;
            KeepAdjacentImagePreviews(next);
        }
    }

    internal IImage? GetAdjacentPreviewImage(FilePreviewViewModel from, int step) =>
        ReferenceEquals(from, FilePreview)
        && _imageGalleryPreviews.TryGetValue(from.ImageGalleryIndex + step, out var adjacent)
            ? adjacent.Image
            : null;

    private void ShowFilePreview(RemoteAttachment? file, IReadOnlyList<RemoteAttachment> images, int index)
    {
        if (file is not { DownloadId: { } id, FileName.Length: > 0 } || ChatId == Guid.Empty)
            return;
        if (FilePreview is { } current && current.File.DownloadId == id && current.ChatId == ChatId
            && current.File.AttachmentIndex == file.AttachmentIndex)
            return;

        ShowFilePreview(CreateFilePreview(file, ChatId, images, index));
    }

    /// <summary>Opens what changed in a file where a file opens, as the desktop's Workspace shows both.</summary>
    private void OpenFileDiff(FileDiffSource source)
    {
        var chatId = ChatId;
        if (chatId == Guid.Empty || FilePreview is { } current && current.DiffSource == source && current.ChatId == chatId)
            return;

        ShowFilePreview(new FilePreviewViewModel(source, chatId, token => _sink is IRemoteActivityDetailSink sink
            ? sink.GetFileDiffAsync(chatId, source, token)
            : Task.FromResult<RemoteFileDiff?>(null)));
    }

    private void ShowFilePreview(FilePreviewViewModel preview)
    {
        // Beside the chat there is room for one supporting surface, as in the desktop's Workspace: the
        // preview takes the place of a panel or of the chat's changes.
        ReplaceFilePreview(preview);
        CloseLiveBrowser();
        CloseGitChanges();
        LeavePages();
        _ = preview.LoadAsync();
        if (preview.HasImageGallery)
            KeepAdjacentImagePreviews(preview);
    }

    internal void RefreshFilePreview()
    {
        // Replacing the preview, rather than retrying its read, acquires a fresh copy from the PC.
        if (FilePreview is { HasFile: true, IsClosed: false } file && file.ChatId == ChatId)
            ShowFilePreview(CreateFilePreview(file.File, ChatId, file.ImageGallery, file.ImageGalleryIndex));
    }

    internal bool CanQuoteFile(FilePreviewViewModel? file, bool comment) =>
        file is { IsClosed: false, MessageId: not null } && ReferenceEquals(FilePreview, file)
        && file.ChatId == ChatId && !AwaitsPc && !IsComposerEditing && SupportsRepliesAndComments
        && (!comment || !IsCompanion && PendingComments.Count < RemoteProtocol.MobileCommentCountLimit);

    internal void QuoteFile(FilePreviewViewModel file, string words, string? location, bool comment, bool beside)
    {
        if (!CanQuoteFile(file, comment) || file.MessageId is not { } messageId || string.IsNullOrWhiteSpace(words))
            return;
        words = words.Trim();
        if (words.Length > 3000)
        {
            file.ActionMessage = Strings.Get("FileSelectionTooLarge");
            return;
        }
        var label = string.IsNullOrEmpty(location) ? file.FileName : $"{file.FileName} · {location}";
        var quote = $"{label}\n{words}";
        _fileSelections = [new(file.File, quote, file.DocumentPosition),
            .. _fileSelections.Where(source => !source.Matches(messageId, quote) && IsQuoted(source))];
        if (!beside)
            CloseFilePreview();
        if (comment)
            BeginComment(messageId, file.FileName, quote);
        else
            BeginReply(messageId, quote, isSelection: true, file.FileName);
    }

    private FileSelection? FindSelection(Guid messageId, string quote) =>
        _fileSelections.FirstOrDefault(source => source.Matches(messageId, quote));

    internal string? FileSourceLabel(RemoteMessageComment comment) =>
        FindSelection(comment.MessageId, comment.Quote) is { } source ? Strings.Get("OpenNamed", source.File.FileName) : null;

    private bool ReturnToPreview(Guid messageId, string quote)
    {
        if (AwaitsPc || FindSelection(messageId, quote) is not { } selection)
            return false;
        IsCommentsSheetOpen = false;
        if (FilePreview is not { } current || current.MessageId != messageId
            || current.File.AttachmentIndex != selection.File.AttachmentIndex || current.DocumentPosition != selection.Position)
        {
            var preview = CreateFilePreview(selection.File, ChatId, [], 0);
            preview.DocumentPosition = selection.Position;
            ShowFilePreview(preview);
        }
        return true;
    }

    internal void DraftConversion(FilePreviewViewModel file, bool beside)
    {
        if (!ReferenceEquals(file, FilePreview) || file.IsClosed || file.ChatId != ChatId || !file.CanConvert
            || AwaitsPc || IsComposerEditing)
            return;
        if (!beside)
            CloseFilePreview();
        var request = Strings.Get("FileConvertRequest", file.FileName);
        PromptText = string.IsNullOrWhiteSpace(PromptText) ? request : $"{PromptText}\n{request}";
        ComposerFocusRequested?.Invoke();
    }

    private FilePreviewViewModel CreateFilePreview(
        RemoteAttachment file, Guid chatId, IReadOnlyList<RemoteAttachment> images, int index) =>
        new(file, chatId, token => _sink is IRemoteFilePreviewSink sink
            ? sink.DownloadPreviewFileAsync(chatId, file, token)
            : Task.FromResult(new ProducedFileDownload(null, Strings.Get("DownloadFileFailed"))), usesDesktopViewer: ShowsLikePc)
        {
            ImageGallery = images,
            ImageGalleryIndex = index
        };

    private void KeepAdjacentImagePreviews(FilePreviewViewModel current)
    {
        var index = current.ImageGalleryIndex;
        _imageGalleryPreviews[index] = current;
        foreach (var stale in _imageGalleryPreviews.Keys.Where(key => Math.Abs(key - index) > 1).ToArray())
        {
            _imageGalleryPreviews[stale].Close();
            _imageGalleryPreviews.Remove(stale);
        }
        Warm(index - 1);
        Warm(index + 1);

        void Warm(int neighbor)
        {
            if ((uint)neighbor >= (uint)current.ImageGallery.Count || _imageGalleryPreviews.ContainsKey(neighbor))
                return;
            var preview = CreateFilePreview(current.ImageGallery[neighbor], current.ChatId, current.ImageGallery, neighbor);
            _imageGalleryPreviews.Add(neighbor, preview);
            _ = preview.LoadAsync();
        }
    }

    /// <summary>
    /// Closes whatever the pane shows: a file, the chat's changes, its browser, a page and, unless the user keeps it open, the
    /// Workspace. That goes first, so it never shows for a moment as what lies on it closes.
    /// </summary>
    [RelayCommand]
    private void CloseFilePreview()
    {
        if (!StaysOpen)
            Workspace = null;
        ClosePages();
    }

    private void ClosePane()
    {
        CloseLiveBrowser();
        CloseGitChanges();
        ReplaceFilePreview(null);
    }

    private void ReplaceFilePreview(FilePreviewViewModel? preview)
    {
        var previous = FilePreview;
        if (ReferenceEquals(previous, preview))
            return;

        FilePreview = preview;
        foreach (var cached in _imageGalleryPreviews.Values)
        {
            if (!ReferenceEquals(cached, previous))
                cached.Close();
        }
        _imageGalleryPreviews.Clear();
        previous?.Close();
    }
}
