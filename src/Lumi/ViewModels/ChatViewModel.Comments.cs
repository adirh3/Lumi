using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Models;
using Lumi.Services;
using Lumi.UI;
using StrataTheme.Controls;

namespace Lumi.ViewModels;

/// <summary>
/// A comment waiting in the composer for the next message: the excerpt it is about, and what the user wrote.
/// It can be changed in place, removed, or followed back to its excerpt.
/// </summary>
public sealed partial class PendingCommentItem : ObservableObject, ICommentDraft
{
    private readonly ChatViewModel _owner;

    internal PendingCommentItem(MessageComment comment, ChatViewModel owner)
    {
        Comment = comment;
        _owner = owner;
        _text = comment.Text;
    }

    internal MessageComment Comment { get; }

    /// <summary>The excerpt on one line.</summary>
    public string QuotePreview => MessageCommentFormatter.BuildQuotePreview(Comment);
    public bool IsBrowserComment => Comment.BrowserSource is not null;

    /// <summary>What the user wrote; empty when the comment only points at its excerpt.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasText))]
    private string _text;

    public bool HasText => Text.Length > 0;

    /// <summary>Its place among the comments, from 1: the order the model reads them in.</summary>
    [ObservableProperty]
    private int _number;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditingSelf))]
    private bool _isEditing;

    /// <summary>The text being edited, kept apart until it is saved.</summary>
    [ObservableProperty]
    private string _draft = "";

    /// <summary>Non-null only while editing, so the editor is built only for the comment being changed.</summary>
    public PendingCommentItem? EditingSelf => IsEditing ? this : null;

    ICommentDraft? ICommentDraft.EditingSelf => EditingSelf;
    ICommand ICommentDraft.EditCommand => EditCommand;
    ICommand ICommentDraft.SaveCommand => SaveCommand;
    ICommand ICommentDraft.CancelEditCommand => CancelEditCommand;
    ICommand ICommentDraft.RemoveCommand => RemoveCommand;
    ICommand ICommentDraft.ShowSourceCommand => ShowSourceCommand;

    [RelayCommand]
    private void Edit() => _owner.BeginCommentEdit(this);

    [RelayCommand]
    private void Save()
    {
        if (!IsEditing)
            return;
        IsEditing = false;
        _owner.UpdateComment(this, Draft);
    }

    [RelayCommand]
    private void CancelEdit() => IsEditing = false;

    [RelayCommand]
    private void Remove() => _owner.RemoveCommentFromComposer(this);

    [RelayCommand]
    private void ShowSource() => _owner.RequestCommentSourceJump(Comment);

    internal void ApplyText(string text)
    {
        Comment.Text = text;
        Text = text;
    }
}

/// <summary>
/// Comments: notes the user leaves on parts of Lumi's answers or pages in the chat browser. They gather
/// above the composer and go together with the next message, which can be sent with nothing typed. Like a reply's
/// quote they are composer state: kept per chat, brought back when a message carrying them is edited, and taken by
/// whichever send path creates the next message from the composer.
/// </summary>
public partial class ChatViewModel : ICommentDrafts
{
    IEnumerable ICommentDrafts.PendingComments => PendingComments;
    ICommand ICommentDrafts.ClearCommentsCommand => ClearCommentsCommand;

    // Comments of chats the user switched away from, restored when they come back.
    private readonly Dictionary<Guid, List<MessageComment>> _chatCommentDrafts = new();

    /// <summary>The comments the next message carries, in the order they were added.</summary>
    public ObservableCollection<PendingCommentItem> PendingComments { get; } = [];

    public bool HasPendingComments => PendingComments.Count > 0;

    /// <summary>"1 comment", "3 comments".</summary>
    public string PendingCommentsTitle => MessageCommentFormatter.DescribeCount(PendingComments.Count);

    /// <summary>The composer can send its comments alone, without anything typed.</summary>
    public bool CanSendComments => HasPendingComments;

    internal event Action<BrowserCommentSource>? BrowserCommentJumpRequested;
    internal event Action? ComposerDraftSubmitted;

    private void InitializeComments()
        => PendingComments.CollectionChanged += OnPendingCommentsChanged;

    private void OnPendingCommentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        for (var index = 0; index < PendingComments.Count; index++)
            PendingComments[index].Number = index + 1;

        OnPropertyChanged(nameof(HasPendingComments));
        OnPropertyChanged(nameof(PendingCommentsTitle));
        OnPropertyChanged(nameof(CanSendComments));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        UpdateCommentHighlights(TranscriptTurns);
    }

    /// <summary>
    /// Adds a comment on <paramref name="quote"/>, an excerpt of the answer <paramref name="messageId"/>. Commenting
    /// on the same excerpt again changes that comment instead of adding a second one.
    /// </summary>
    public void AddComment(Guid messageId, string? quote, string? text, string? author)
    {
        if (CurrentChat is not { } chat || IsCompanionChat)
            return;

        // Resending an edit drops everything after the edited message, so while editing only an earlier
        // answer can be commented on, as it can be quoted.
        if (IsEditingMessage
            && _editingUserMessage is { } edited
            && !IsMessageBefore(chat, messageId, edited))
        {
            FocusComposerRequested?.Invoke();
            return;
        }

        var comment = MessageCommentFormatter.Create(messageId, quote, text, author);
        if (comment is null)
            return;

        AddOrUpdateComment(comment);
    }

    internal void AddBrowserComment(BrowserCommentSource source, string quote, string? text)
    {
        if (CurrentChat is null || IsCompanionChat)
            return;

        AddOrUpdateComment(new MessageComment
        {
            BrowserSource = source,
            Quote = quote,
            Text = MessageCommentFormatter.NormalizeText(text)
        });
    }

    internal PendingCommentItem? FindBrowserComment(BrowserCommentSource source)
    {
        if (source.Selector is null)
            return PendingComments.FirstOrDefault(item => item.Comment.BrowserSource == source);

        return PendingComments.FirstOrDefault(item => item.Comment.BrowserSource is { Selector: not null } other
            && source.TabId == other.TabId && source.Url == other.Url
            && (source.Anchor is { } anchor ? anchor.Id == other.Anchor?.Id : source.Selector == other.Selector));
    }

    private PendingCommentItem? FindComment(MessageComment comment)
        => comment.BrowserSource is { } source
            ? FindBrowserComment(source)
            : PendingComments.FirstOrDefault(item => item.Comment.BrowserSource is null
                && item.Comment.MessageId == comment.MessageId && item.Comment.Quote == comment.Quote);

    private void AddOrUpdateComment(MessageComment comment)
    {
        var existing = FindComment(comment);
        if (existing is not null)
        {
            if (comment.Text.Length > 0)
                UpdateComment(existing, comment.Text);
            return;
        }

        PendingComments.Add(new PendingCommentItem(comment, this));
    }

    internal void BeginCommentEdit(PendingCommentItem item)
    {
        if (!PendingComments.Contains(item))
            return;

        foreach (var other in PendingComments)
        {
            if (!ReferenceEquals(other, item) && other.IsEditing)
                other.SaveCommand.Execute(null);
        }

        item.Draft = item.Text;
        item.IsEditing = true;
    }

    internal void UpdateComment(PendingCommentItem item, string? text)
    {
        if (!PendingComments.Contains(item))
            return;

        item.ApplyText(MessageCommentFormatter.NormalizeText(text));
        UpdateCommentHighlights(TranscriptTurns);
    }

    internal void RemoveComment(PendingCommentItem item) => PendingComments.Remove(item);

    /// <summary>Removes a comment with its own button in the composer, where typing goes on afterwards.</summary>
    internal void RemoveCommentFromComposer(PendingCommentItem item)
    {
        if (PendingComments.Remove(item))
            FocusComposerRequested?.Invoke();
    }

    [RelayCommand]
    private void ClearComments()
    {
        if (PendingComments.Count == 0)
            return;

        PendingComments.Clear();
        FocusComposerRequested?.Invoke();
    }

    internal void RequestBrowserCommentJump(BrowserCommentSource source) => BrowserCommentJumpRequested?.Invoke(source);

    internal void RequestCommentSourceJump(MessageComment comment)
    {
        if (comment.BrowserSource is { } source)
        {
            RequestBrowserCommentJump(source);
            return;
        }
        ReplySourceJumpRequested?.Invoke(new MessageReply
        {
            MessageId = comment.MessageId,
            Quote = comment.Quote,
            IsSelection = true,
            Author = comment.Author
        });
    }

    /// <summary>The composer's comments, as copies for a snapshot; null when there are none.</summary>
    private List<MessageComment>? PeekPendingComments()
        => PendingComments.Count == 0 ? null : PendingComments.Select(static item => item.Comment.Clone()).ToList();

    /// <summary>
    /// Hands the composer's comments to a message being created from the composer of <paramref name="chatId"/>.
    /// They belong to exactly one message, so they are cleared here.
    /// </summary>
    private List<MessageComment>? TakePendingComments(Guid chatId)
    {
        if (CurrentChat?.Id != chatId)
            return null;

        // All local sends take the draft here, including steering and messages queued for later.
        // A queued message reaching the transcript later must not end a new picking session.
        ComposerDraftSubmitted?.Invoke();
        if (PendingComments.Count == 0)
            return null;

        var comments = PendingComments.Select(static item => item.Comment).ToList();
        PendingComments.Clear();
        return comments;
    }

    /// <summary>True when the composer of <paramref name="chatId"/> holds comments a send would take.</summary>
    private bool HasPendingCommentsFor(Guid chatId) => CurrentChat?.Id == chatId && PendingComments.Count > 0;

    /// <summary>
    /// Whether a send with no words still says something: a composer send takes the composer's comments, a send from
    /// elsewhere (an <paramref name="authorOverride"/>) only the <paramref name="comments"/> it brings.
    /// </summary>
    private bool CarriesComments(Guid chatId, string? authorOverride, List<MessageComment>? comments)
        => authorOverride is null ? HasPendingCommentsFor(chatId) : comments is { Count: > 0 };

    private void ReplacePendingComments(IEnumerable<MessageComment>? comments)
    {
        PendingComments.Clear();
        AppendPendingComments(comments);
    }

    private void AppendPendingComments(IEnumerable<MessageComment>? comments)
    {
        foreach (var comment in comments ?? [])
        {
            if (FindComment(comment) is not null)
                continue;
            PendingComments.Add(new PendingCommentItem(comment.Clone(), this));
        }
    }

    /// <summary>Comments stay with their chat's draft, like its reply and the chats it brings in.</summary>
    private void SwapCommentDrafts(Chat? leaving, Chat? arriving)
    {
        if (leaving is not null)
        {
            if (PendingComments.Count > 0)
                _chatCommentDrafts[leaving.Id] = PendingComments.Select(static item => item.Comment).ToList();
            else
                _chatCommentDrafts.Remove(leaving.Id);
        }

        ReplacePendingComments(arriving is not null && _chatCommentDrafts.Remove(arriving.Id, out var restored)
            ? restored
            : null);
    }

    /// <summary>Marks each commented excerpt in its answer, so the user sees what they have commented on.</summary>
    private void UpdateCommentHighlights(IEnumerable<TranscriptTurn> turns)
    {
        var byMessage = PendingComments
            .Where(static item => item.Comment.BrowserSource is null)
            .GroupBy(static item => item.Comment.MessageId)
            .ToDictionary(
                static group => group.Key,
                static group => (IReadOnlyList<StrataCommentHighlight>)group
                    .Select(static item => new StrataCommentHighlight(item.Comment.Quote, item.Text, item))
                    .ToList());

        foreach (var assistant in turns
                     .SelectMany(static turn => turn.EnumerateItems())
                     .OfType<AssistantMessageItem>())
        {
            assistant.CommentHighlights = byMessage.GetValueOrDefault(assistant.MessageId);
        }
    }

    /// <summary>
    /// The comment editor at an answer's text: a new comment on <paramref name="quote"/>, or a change to or removal
    /// of the composer's comment that <paramref name="highlight"/> marks.
    /// </summary>
    internal void ApplyCommentRequest(
        Guid messageId, string? author, string quote, string comment, StrataCommentHighlight? highlight, bool isRemoval)
    {
        if (highlight?.Tag is PendingCommentItem item)
        {
            if (isRemoval)
                RemoveComment(item);
            else
                UpdateComment(item, comment);
            return;
        }

        if (!isRemoval)
            AddComment(messageId, quote, comment, author);
    }
}
