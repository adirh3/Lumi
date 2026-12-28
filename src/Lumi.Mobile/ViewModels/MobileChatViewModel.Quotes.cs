using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// A comment waiting for the next message: the words of an answer it is about, and what the user wrote. On a phone a tap
/// opens it in the comment sheet, where it changes or goes. In a desktop's window it changes where it is.
/// </summary>
public sealed partial class PendingCommentViewModel : ObservableObject, ICommentDraft
{
    private readonly MobileChatViewModel _chat;

    internal PendingCommentViewModel(RemoteMessageComment comment, MobileChatViewModel chat)
    {
        Comment = comment;
        _chat = chat;
        _text = comment.Text;
    }

    internal RemoteMessageComment Comment { get; }

    /// <summary>The words the comment is about, on one line.</summary>
    public string QuotePreview => Remote.Protocol.QuotePreview.Build(
        Comment.Quote, isSelection: true, Remote.Protocol.QuotePreview.CommentLength);

    public bool IsBrowserComment => Comment.BrowserSelectionId is not null;
    public string? FileSourceLabel => _chat.FileSourceLabel(Comment);

    /// <summary>What the user wrote; empty when the comment only points at its words.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasText))]
    private string _text;

    public bool HasText => Text.Length > 0;

    /// <summary>Its place among the comments, from 1: the order Lumi reads them in.</summary>
    [ObservableProperty] private int _number;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditingSelf))]
    private bool _isEditing;

    [ObservableProperty] private string _draft = "";

    public ICommentDraft? EditingSelf => IsEditing ? this : null;

    ICommand ICommentDraft.EditCommand => EditCommand;
    ICommand ICommentDraft.SaveCommand => SaveCommand;
    ICommand ICommentDraft.CancelEditCommand => CancelEditCommand;
    ICommand ICommentDraft.RemoveCommand => RemoveCommand;
    ICommand ICommentDraft.ShowSourceCommand => ShowSourceCommand;

    [RelayCommand]
    private void Edit() => _chat.EditCommentInPlace(this);

    [RelayCommand]
    private void Save()
    {
        if (!IsEditing)
            return;
        IsEditing = false;
        _chat.ChangeComment(this, Draft);
    }

    [RelayCommand]
    private void CancelEdit() => IsEditing = false;

    [RelayCommand]
    private void Remove() => _chat.RemoveCommentCommand.Execute(this);

    [RelayCommand]
    private void ShowSource() => _chat.ShowCommentSource(this);

    internal void ApplyText(string text)
    {
        Comment.Text = text;
        Text = text;
    }
}

/// <summary>The comment sheet: a new comment on words of an answer, or a change to one waiting for the next message.</summary>
public sealed partial class CommentEditorViewModel : ObservableObject
{
    internal CommentEditorViewModel(RemoteMessageComment comment, PendingCommentViewModel? existing)
    {
        Comment = comment;
        Existing = existing;
        _text = comment.Text;
        Highlight = existing is null ? new StrataCommentHighlight(comment.Quote, "", this) : null;
    }

    internal RemoteMessageComment Comment { get; }

    /// <summary>The comment being changed; null while a new one is written.</summary>
    internal PendingCommentViewModel? Existing { get; }

    /// <summary>A new comment's words, marked in their answer while the sheet is open.</summary>
    internal StrataCommentHighlight? Highlight { get; }

    public bool IsNew => Existing is null;

    /// <summary>The sheet already closed: kept, cancelled or dismissed.</summary>
    internal bool IsFinished { get; set; }

    public string Title => Strings.Get(IsNew ? "CommentSheetTitle" : "Chat_CommentEdit");

    public string SaveLabel => Strings.Get(IsNew ? "CommentAction" : "Save");

    /// <summary>The words the comment is about, as they were selected.</summary>
    public string Excerpt => Comment.Quote;

    [ObservableProperty] private string _text;
}

/// <summary>
/// Replies and comments, as on the desktop: a reply quotes an answer (or words of it) in the next message, and comments
/// are notes on parts of answers that go with it, even with nothing typed. Both are composer state, kept per chat with
/// its draft, taken by the next send, and given back when it fails.
/// </summary>
public sealed partial class MobileChatViewModel : IReplyDraft, ICommentDrafts
{
    ICommand IReplyDraft.JumpToPendingReplySourceCommand => JumpToPendingReplySourceCommand;
    ICommand IReplyDraft.CancelReplyCommand => CancelReplyCommand;
    IEnumerable ICommentDrafts.PendingComments => PendingComments;
    ICommand ICommentDrafts.ClearCommentsCommand => ClearCommentsCommand;

    /// <summary>The answer the next message replies to.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingReply), nameof(PendingReplyTitle), nameof(PendingReplyPreview),
        nameof(ComposerPlaceholder), nameof(HasUnsentWork))]
    private RemoteMessageReply? _pendingReply;

    /// <summary>The comment sheet's content; it stays while the sheet slides away.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CommentSheetTitle))]
    private CommentEditorViewModel? _commentEditor;

    /// <summary>The comment sheet's title, also before a comment first opens it.</summary>
    public string CommentSheetTitle => CommentEditor?.Title ?? Strings.Get("CommentSheetTitle");

    /// <summary>The comment sheet is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isCommentEditorOpen;

    /// <summary>The list of the comments the next message carries.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isCommentsSheetOpen;

    /// <summary>The comments the next message carries, in the order they were added.</summary>
    public ObservableCollection<PendingCommentViewModel> PendingComments { get; } = [];

    /// <summary>The PC takes replies and comments from the phone.</summary>
    public bool SupportsRepliesAndComments => _sink.SupportsRepliesAndComments;

    /// <summary>A finished answer offers Reply beside Copy.</summary>
    public bool CanReplyToAnswers => SupportsRepliesAndComments && !IsCompanion;

    public bool HasPendingReply => PendingReply is not null;

    public string PendingReplyTitle => ComposerWords.ReplyTitle(PendingReply?.Author ?? Strings.Get("AuthorLumi"));

    public string PendingReplyPreview => PendingReply is { } reply
        ? QuotePreview.Build(reply.Quote, reply.IsSelection, QuotePreview.ReplyLength)
        : "";

    public bool HasPendingComments => PendingComments.Count > 0;

    public string PendingCommentsTitle => ComposerWords.CommentsTitle(PendingComments.Count);

    partial void OnIsCommentEditorOpenChanged(bool value)
    {
        // The sheet was swiped or tapped away: what was typed stays, as a draft does; an empty new comment goes.
        if (!value && CommentEditor is { IsFinished: false } editor)
            FinishCommentEditor(keep: editor.Existing is not null || editor.Text.Trim().Length > 0);
    }

    private void InitializeQuotes() => PendingComments.CollectionChanged += OnPendingCommentsChanged;

    private void OnPendingCommentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        for (var index = 0; index < PendingComments.Count; index++)
            PendingComments[index].Number = index + 1;

        OnPropertyChanged(nameof(HasPendingComments));
        OnPropertyChanged(nameof(PendingCommentsTitle));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(HasUnsentWork));
        if (PendingComments.Count == 0)
            IsCommentsSheetOpen = false;
        CommentOnSelectionCommand.NotifyCanExecuteChanged();
        NotifySendCommandsCanExecuteChanged();
        UpdateCommentHighlights();
    }

    internal void RefreshReplyCapabilities()
    {
        OnPropertyChanged(nameof(CanAskLumi));
        OnPropertyChanged(nameof(SupportsRepliesAndComments));
        OnPropertyChanged(nameof(CanReplyToAnswers));
        ReplyToSelectionCommand.NotifyCanExecuteChanged();
        CommentOnSelectionCommand.NotifyCanExecuteChanged();
        ReplyToMessageCommand.NotifyCanExecuteChanged();
    }

    public bool CanAskLumi => HasChat && IsConnected && !IsLoading && !AwaitsPc && _sink.SupportsSideQuestions;

    internal event Action<string?>? SideChatRequested;

    [RelayCommand]
    private void OpenSideChat()
    {
        if (!CanAskLumi)
            return;
        IsRunSettingsSheetOpen = false;
        IsCompanionCardOpen = false;
        SideChatRequested?.Invoke(null);
    }

    private bool CanAskAboutSelection(StrataTextSelectionRequest? request) =>
        CanAskLumi && request is { DataContext: TranscriptItemViewModel item }
        && !string.IsNullOrWhiteSpace(request.Text) && Turns.Any(turn => turn.AllItems.Contains(item));

    [RelayCommand(CanExecute = nameof(CanAskAboutSelection))]
    private void AskAboutSelection(StrataTextSelectionRequest? request)
    {
        if (CanAskAboutSelection(request))
            SideChatRequested?.Invoke(request!.Text);
    }

    // ── Replying ─────────────────────────────────────

    private bool CanReplyToSelection(StrataTextSelectionRequest? request) =>
        request is not null && ReplyTarget(request.DataContext) is not null && request.Text.Trim().Length > 0;

    /// <summary>The selection bar's Reply: the next message quotes the selected words.</summary>
    [RelayCommand(CanExecute = nameof(CanReplyToSelection))]
    private void ReplyToSelection(StrataTextSelectionRequest? request)
    {
        if (request is not null && ReplyTarget(request.DataContext) is { } target)
            BeginReply(target.MessageId, request.Text, isSelection: true, target.Author);
    }

    private bool CanReplyToMessage(TranscriptItemViewModel? item) => ReplyTarget(item) is not null;

    /// <summary>A finished answer's Reply, or a bubble's in My Lumi: the next message quotes the whole message.</summary>
    [RelayCommand(CanExecute = nameof(CanReplyToMessage))]
    private void ReplyToMessage(TranscriptItemViewModel? item)
    {
        if (ReturnToEdit())
            return;

        CloseMessageActions();
        switch (item)
        {
            case AssistantItemViewModel answer when ReplyTarget(answer) is { } target:
                BeginReply(target.MessageId, answer.SourceText, isSelection: false, target.Author);
                break;
            case CompanionBubbleItemViewModel bubble when ReplyTarget(bubble) is { } target:
                BeginReply(target.MessageId, bubble.Text, isSelection: false, target.Author);
                break;
        }
    }

    /// <summary>An answer's own Reply: the next message quotes the whole of it, or the words selected in it.</summary>
    internal void ReplyToAnswer(AssistantItemViewModel answer, string? selection)
    {
        if (selection is null)
            ReplyToMessage(answer);
        else if (ReplyTarget(answer) is { } target)
            BeginReply(target.MessageId, selection, isSelection: true, target.Author);
    }

    [RelayCommand]
    private void CancelReply()
    {
        PendingReply = null;
        ClearPendingRetryIfPayloadChanged();
        ReturnToComposer();
    }

    [RelayCommand]
    private void JumpToPendingReplySource()
    {
        if (PendingReply is { } reply && !ReturnToPreview(reply.MessageId, reply.Quote))
            MessageRequested?.Invoke(reply.MessageId);
    }

    // Typing goes on in a desktop's window. On a phone it would bring the keyboard up.
    private void ReturnToComposer()
    {
        if (ShowsLikePc)
            ComposerFocusRequested?.Invoke();
    }

    /// <summary>
    /// A message edited in the composer keeps what it replied to and commented on, so the edit comes first: writing goes on
    /// there. False when none is being edited.
    /// </summary>
    private bool ReturnToEdit()
    {
        if (!IsComposerEditing)
            return false;
        ReturnToComposer();
        return true;
    }

    /// <summary>
    /// The message a reply or comment can quote: a finished answer of Lumi's, or a bubble of Lumi's in My Lumi, that the
    /// PC already holds.
    /// </summary>
    private (Guid MessageId, string? Author)? ReplyTarget(object? item)
    {
        if (!SupportsRepliesAndComments || !HasChat || !Turns.Any(turn => turn.AllItems.Contains(item)))
            return null;

        return item switch
        {
            AssistantItemViewModel { IsStreaming: false } answer when !IsCompanion && Guid.TryParse(answer.Id, out var id)
                => (id, answer.Author),
            CompanionBubbleItemViewModel { IsIncoming: true, IsLocalEcho: false, HasText: true, MessageId: { } messageId }
                when Guid.TryParse(messageId, out var id)
                => (id, CompanionFace?.Name),
            _ => null
        };
    }

    private void BeginReply(Guid messageId, string? text, bool isSelection, string? author)
    {
        var quote = text?.Trim() ?? "";
        if (quote.Length == 0 || ReturnToEdit())
            return;

        // A whole answer is identified by its opening; the PC keeps the same.
        if (!isSelection && quote.Length > WholeMessageQuoteLength)
            quote = quote[..WholeMessageQuoteLength];
        PendingReply = new RemoteMessageReply
        {
            MessageId = messageId,
            Quote = quote,
            IsSelection = isSelection,
            Author = string.IsNullOrWhiteSpace(author) ? null : author.Trim()
        };
        ClearPendingRetryIfPayloadChanged();
        ComposerFocusRequested?.Invoke();
    }

    private const int WholeMessageQuoteLength = 1000;

    // ── Commenting ───────────────────────────────────

    private bool CanCommentOnSelection(StrataTextSelectionRequest? request) =>
        request is { DataContext: AssistantItemViewModel } && ReplyTarget(request.DataContext) is not null
        && request.Text.Trim().Length > 0
        && PendingComments.Count < RemoteProtocol.MobileCommentCountLimit;

    /// <summary>The selection bar's Comment: the comment sheet opens on the selected words.</summary>
    [RelayCommand(CanExecute = nameof(CanCommentOnSelection))]
    private void CommentOnSelection(StrataTextSelectionRequest? request)
    {
        if (request is null || ReplyTarget(request.DataContext) is not { } target)
            return;

        BeginComment(target.MessageId, target.Author, request.Text.Trim());
    }

    private void BeginComment(Guid messageId, string? author, string quote)
    {
        // The same words again open their comment rather than a second one.
        if (PendingComments.FirstOrDefault(item => item.Comment.MessageId == messageId
                                                   && string.Equals(item.Comment.Quote, quote, StringComparison.Ordinal))
            is { } existing)
        {
            EditComment(existing);
            return;
        }

        OpenCommentEditor(new CommentEditorViewModel(
            new RemoteMessageComment { MessageId = messageId, Quote = quote, Author = author }, existing: null));
    }

    /// <summary>A pending comment opens in the sheet: from the list, or from its marked words in the answer.</summary>
    [RelayCommand]
    private void EditComment(PendingCommentViewModel? comment)
    {
        if (comment is null || !PendingComments.Contains(comment))
            return;

        IsCommentsSheetOpen = false;
        OpenCommentEditor(new CommentEditorViewModel(
            new RemoteMessageComment
            {
                MessageId = comment.Comment.MessageId,
                BrowserSelectionId = comment.Comment.BrowserSelectionId,
                Quote = comment.Comment.Quote,
                Text = comment.Text,
                Author = comment.Comment.Author
            },
            comment));
    }

    /// <summary>A comment written, changed or removed right in the answer.</summary>
    /// <param name="highlight">The mark of the comment it changes. Null for a new one.</param>
    internal void ApplyComment(
        AssistantItemViewModel answer, string quote, string text, StrataCommentHighlight? highlight, bool isRemoval)
    {
        if (highlight?.Tag is PendingCommentViewModel comment)
        {
            if (isRemoval)
                PendingComments.Remove(comment);
            else
                CurrentComment(comment)?.ApplyText(text.Trim());
        }
        else if (!isRemoval && !ReturnToEdit() && quote.Trim() is { Length: > 0 } words && ReplyTarget(answer) is { } target)
        {
            var written = new PendingCommentViewModel(new RemoteMessageComment
            {
                MessageId = target.MessageId, Quote = words, Text = text.Trim(), Author = target.Author
            }, this);
            // The same words again change their comment rather than add a second one.
            if (CurrentComment(written) is { } existing)
            {
                if (written.HasText)
                    existing.ApplyText(written.Text);
            }
            else if (PendingComments.Count < RemoteProtocol.MobileCommentCountLimit)
                PendingComments.Add(written);
        }

        ClearPendingRetryIfPayloadChanged();
        UpdateCommentHighlights();
    }

    /// <summary>In a desktop's window a comment changes in the composer, one at a time.</summary>
    internal void EditCommentInPlace(PendingCommentViewModel comment)
    {
        if (!PendingComments.Contains(comment))
            return;
        foreach (var other in PendingComments.Where(other => other.IsEditing && other != comment))
            other.SaveCommand.Execute(null);
        comment.Draft = comment.Text;
        comment.IsEditing = true;
    }

    internal void ChangeComment(PendingCommentViewModel comment, string text)
    {
        if (!PendingComments.Contains(comment))
            return;
        comment.ApplyText(text.Trim());
        ClearPendingRetryIfPayloadChanged();
        UpdateCommentHighlights();
    }

    internal void ShowCommentSource(PendingCommentViewModel comment)
    {
        if (ReturnToPreview(comment.Comment.MessageId, comment.Comment.Quote))
            return;
        if (comment.Comment.MessageId != Guid.Empty)
            MessageRequested?.Invoke(comment.Comment.MessageId);
        else if (LiveBrowser is null)
            OpenLiveBrowser();
    }

    /// <summary>A tap on commented words in an answer opens that comment.</summary>
    internal void OpenCommentHighlight(StrataCommentHighlight highlight)
    {
        if (highlight.Tag is PendingCommentViewModel comment)
            EditComment(comment);
    }

    [RelayCommand]
    private void SaveComment() => FinishCommentEditor(keep: true);

    [RelayCommand]
    private void CancelComment() => FinishCommentEditor(keep: false);

    /// <summary>The sheet's Remove: the comment it changes goes.</summary>
    [RelayCommand]
    private void RemoveEditedComment()
    {
        var existing = CommentEditor is { IsFinished: false } editor ? editor.Existing : null;
        FinishCommentEditor(keep: false);
        if (existing is not null)
            RemoveComment(CurrentComment(existing));
    }

    [RelayCommand]
    private void RemoveComment(PendingCommentViewModel? comment)
    {
        if (comment is not null)
            PendingComments.Remove(comment);
        ClearPendingRetryIfPayloadChanged();
        ReturnToComposer();
    }

    [RelayCommand]
    private void ClearComments()
    {
        IsCommentsSheetOpen = false;
        PendingComments.Clear();
        ClearPendingRetryIfPayloadChanged();
        ReturnToComposer();
    }

    [RelayCommand]
    private void OpenComments()
    {
        if (HasPendingComments && !HasOpenSheet)
            IsCommentsSheetOpen = true;
    }

    private void OpenCommentEditor(CommentEditorViewModel editor)
    {
        if (ReturnToEdit())
            return;

        CloseMessageActions();
        CommentEditor = editor;
        IsCommentEditorOpen = true;
        UpdateCommentHighlights();
    }

    /// <summary>Closes the sheet, keeping what it says when <paramref name="keep"/>: a new comment joins the others.</summary>
    private void FinishCommentEditor(bool keep)
    {
        if (CommentEditor is not { IsFinished: false } editor)
            return;

        editor.IsFinished = true;
        IsCommentEditorOpen = false;
        if (keep)
        {
            var text = editor.Text.Trim();
            if (editor.Existing is { } existing)
            {
                CurrentComment(existing)?.ApplyText(text);
            }
            else if (PendingComments.Count < RemoteProtocol.MobileCommentCountLimit)
            {
                editor.Comment.Text = text;
                PendingComments.Add(new PendingCommentViewModel(editor.Comment, this));
            }

            ClearPendingRetryIfPayloadChanged();
        }

        UpdateCommentHighlights();
    }

    /// <summary>
    /// The comment as the composer holds it now: the same one, or the one standing for it since a draft was given back
    /// (a failed send) while its sheet was open. Null once it is gone.
    /// </summary>
    private PendingCommentViewModel? CurrentComment(PendingCommentViewModel comment) =>
        PendingComments.Contains(comment)
            ? comment
            : PendingComments.FirstOrDefault(item => item.Comment.MessageId == comment.Comment.MessageId
                                                     && item.Comment.BrowserSelectionId == comment.Comment.BrowserSelectionId
                                                     && string.Equals(item.Comment.Quote, comment.Comment.Quote, StringComparison.Ordinal));

    /// <summary>
    /// Marks each commented excerpt in its answer (and the words a new comment is being written on), so the user sees
    /// what they commented on and can tap it to change it.
    /// </summary>
    private void UpdateCommentHighlights()
    {
        // Nothing to mark, and nothing marked to clear: a transcript applied in a chat without comments costs nothing.
        var openEditor = CommentEditor is { IsFinished: false } current ? current : null;
        if (PendingComments.Count == 0 && openEditor is null && !_showsCommentHighlights)
            return;

        var draft = openEditor is { IsNew: true, Highlight: { } highlight }
            ? (openEditor.Comment.MessageId, Highlight: highlight)
            : default((Guid MessageId, StrataCommentHighlight Highlight)?);
        var editing = openEditor?.Existing is { } existing ? CurrentComment(existing) : null;
        var shows = false;
        foreach (var answer in Turns.SelectMany(turn => turn.AllItems).OfType<AssistantItemViewModel>())
        {
            if (!Guid.TryParse(answer.Id, out var messageId))
            {
                answer.ShowComments(null, null);
                continue;
            }

            var highlights = PendingComments
                .Where(comment => comment.Comment.MessageId == messageId)
                .Select(comment => new StrataCommentHighlight(comment.Comment.Quote, comment.Text, comment))
                .ToList();
            var active = highlights.FirstOrDefault(mark => ReferenceEquals(mark.Tag, editing));
            if (draft is { } shown && shown.MessageId == messageId)
            {
                highlights.Add(shown.Highlight);
                active = shown.Highlight;
            }

            shows |= highlights.Count > 0;
            answer.ShowComments(highlights.Count > 0 ? highlights : null, active);
        }

        _showsCommentHighlights = shows;
    }

    private bool _showsCommentHighlights;

    // ── With the draft ───────────────────────────────

    /// <summary>What a draft quotes: the answer it replies to and its comments, as copies the composer no longer changes.</summary>
    private sealed record MessageQuotes(RemoteMessageReply? Reply, RemoteMessageComment[] Comments, FileSelection[] Files)
    {
        public static MessageQuotes None { get; } = new(null, [], []);

        public bool IsEmpty => Reply is null && Comments.Length == 0;

        public bool Matches(MessageQuotes other) =>
            SameReply(Reply, other.Reply)
            && Comments.Length == other.Comments.Length
            && Comments.Zip(other.Comments).All(pair => SameComment(pair.First, pair.Second));

        /// <summary>
        /// A send given back over what was written since: the draft's own reply wins, and the sent comments come first,
        /// without the same words twice.
        /// </summary>
        public static MessageQuotes Merge(MessageQuotes returned, MessageQuotes draft) => new(
            draft.Reply ?? returned.Reply,
            [.. returned.Comments.Concat(draft.Comments)
                .DistinctBy(comment => (comment.MessageId, comment.BrowserSelectionId, comment.Quote))
                .Take(RemoteProtocol.MobileCommentCountLimit)],
            [.. draft.Files.Concat(returned.Files).DistinctBy(source => (source.File.MessageId, source.Quote))]);

        /// <summary>
        /// What is left once the PC turns out to have taken a send it was thought to have missed: the reply and comments
        /// made or changed since stay, the ones it carried go.
        /// </summary>
        public MessageQuotes Without(MessageQuotes sent) => new(
            Reply is not null && SameReply(Reply, sent.Reply) ? null : Reply,
            [.. Comments.Where(comment => !sent.Comments.Any(taken => SameComment(comment, taken)))],
            Files);

        private static bool SameReply(RemoteMessageReply? first, RemoteMessageReply? second) =>
            first is null || second is null
                ? first is null && second is null
                : first.MessageId == second.MessageId && first.IsSelection == second.IsSelection
                  && string.Equals(first.Quote, second.Quote, StringComparison.Ordinal);

        private static bool SameComment(RemoteMessageComment first, RemoteMessageComment second) =>
            first.MessageId == second.MessageId
            && first.BrowserSelectionId == second.BrowserSelectionId
            && string.Equals(first.Quote, second.Quote, StringComparison.Ordinal)
            && string.Equals(first.Text, second.Text, StringComparison.Ordinal);
    }

    private MessageQuotes CaptureQuotes() => new(
        PendingReply is { } reply ? Copy(reply) : null,
        [.. PendingComments.Select(comment => Copy(comment.Comment))],
        _fileSelections.Length == 0 ? [] : [.. _fileSelections.Where(IsQuoted)]);

    private void RestoreQuotes(MessageQuotes quotes)
    {
        _fileSelections = quotes.Files;
        PendingReply = quotes.Reply is { } reply ? Copy(reply) : null;
        PendingComments.Clear();
        foreach (var comment in quotes.Comments)
            PendingComments.Add(new PendingCommentViewModel(Copy(comment), this));
    }

    /// <summary>The composer lets go of its reply and comments, as a send takes them.</summary>
    private void ClearQuotes()
    {
        FinishCommentEditor(keep: false);
        IsCommentsSheetOpen = false;
        PendingReply = null;
        PendingComments.Clear();
        _fileSelections = [];
    }

    private static RemoteMessageReply Copy(RemoteMessageReply reply) => new()
    {
        MessageId = reply.MessageId,
        Quote = reply.Quote,
        IsSelection = reply.IsSelection,
        Author = reply.Author
    };

    private static RemoteMessageComment Copy(RemoteMessageComment comment) => new()
    {
        MessageId = comment.MessageId,
        BrowserSelectionId = comment.BrowserSelectionId,
        Quote = comment.Quote,
        Text = comment.Text,
        Author = comment.Author
    };
}
