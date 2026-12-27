using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

/// <summary>
/// What the card under a chat link in an answer says: which chat it leads to, how that chat stands,
/// and its latest reply, or the very message a message link names.
/// </summary>
public sealed partial class ChatLinkCardViewModel : ObservableObject
{
    private const int MaxExcerptLength = 280;
    private readonly Chat? _chat;
    private readonly Guid? _messageId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSection))]
    private string? _sectionLabel;

    [ObservableProperty] private string? _sectionTime;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSection))]
    private string? _bodyText;

    [ObservableProperty] private bool _bodyIsMuted;

    internal ChatLinkCardViewModel(Chat? chat, Guid? messageId, string? projectName)
    {
        _chat = chat;
        _messageId = messageId;
        KindLabel = string.Join(" · ", new[]
        {
            Loc.Get(messageId is null ? "ChatLink_Chat" : "ChatLink_Message"),
            projectName,
        }.Where(part => !string.IsNullOrWhiteSpace(part)));

        if (chat is null)
        {
            Title = Loc.Get("ChatLink_Missing");
            BodyText = Loc.Get("ChatLink_MissingDetail");
            BodyIsMuted = true;
            return;
        }

        Title = string.IsNullOrWhiteSpace(chat.Title) ? Loc.Sidebar_NewChat : chat.Title;
        var state = chat.ListState switch
        {
            ChatListState.NeedsYouNow => Loc.Get("ChatHover_StateQuestion"),
            ChatListState.ReplyNeedsInput => Loc.Get("ChatHover_StateReplyInput"),
            ChatListState.Working => Loc.Get("ChatHover_StateWorking"),
            ChatListState.Background => Loc.Get("ChatHover_StateBackground"),
            ChatListState.Paused => Loc.Get("Chat_Paused"),
            ChatListState.Unread => Loc.Get("ChatHover_StateUnread"),
            _ => null,
        };
        ContextLine = string.Join(" · ", new[] { state, LibraryViewModel.FormatRelativeTime(chat.UpdatedAt) }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        NeedsYou = chat.ListState is ChatListState.NeedsYouNow or ChatListState.ReplyNeedsInput;
        ActionLabel = Loc.Get(messageId is null ? "ChatLink_OpenChat" : "Workspace_JumpToMessage");
    }

    public bool IsAvailable => _chat is not null;
    public bool IsMessageLink => _messageId is not null;
    public string KindLabel { get; }
    public string Title { get; }
    public string? ContextLine { get; }
    public bool HasContextLine => !string.IsNullOrWhiteSpace(ContextLine);
    public bool NeedsYou { get; }
    public string? ActionLabel { get; }
    public bool HasSection => !string.IsNullOrWhiteSpace(BodyText);
    public bool HasSectionLabel => !string.IsNullOrWhiteSpace(SectionLabel);

    partial void OnSectionLabelChanged(string? value) => OnPropertyChanged(nameof(HasSectionLabel));

    /// <summary>Reads what the card quotes: the linked message, or the chat's latest reply.</summary>
    internal async Task LoadAsync(DataStore dataStore, CancellationToken cancellationToken = default)
    {
        if (_chat is not { } chat)
            return;

        ChatMessage? message;
        try
        {
            message = _messageId is { } messageId
                ? await dataStore.FindChatMessageAsync(chat, messageId, cancellationToken).ConfigureAwait(true)
                : await dataStore.ReadLatestChatReplyAsync(chat, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            message = null;
        }

        if (_messageId is not null)
        {
            SectionLabel = message is null ? null
                : message.Role == "user"
                    ? Lumi.Remote.Protocol.RemoteChatSender.TitleOf(message.Author) is { Length: > 0 } sender ? sender : Loc.Author_You
                : string.IsNullOrWhiteSpace(message.Author) ? Loc.Author_Lumi : message.Author;
        }
        else
        {
            SectionLabel = Loc.Get("Sidebar_ChatHoverLatestReply");
        }
        SectionTime = message is not null ? LibraryViewModel.FormatRelativeTime(message.Timestamp) : null;

        var excerpt = ManagementText.PlainPreview(message?.Content, MaxExcerptLength);
        BodyIsMuted = excerpt.Length == 0;
        BodyText = excerpt.Length > 0
            ? excerpt
            : Loc.Get(_messageId is not null ? "ChatLink_MessageMissing" : "Sidebar_ChatHoverNoReply");
    }
}
