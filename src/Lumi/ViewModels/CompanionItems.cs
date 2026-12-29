using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.MyLumi;
using Lumi.Services.Storage;
using Lumi.UI;
using StrataTheme.Controls;

namespace Lumi.ViewModels;

/// <summary>What a bubble in My Lumi can do, supplied by the chat that shows it.</summary>
public sealed record CompanionBubbleActions(
    Action<ChatMessage, string> React,
    Action<ChatMessage, string, bool> Reply,
    Action<ChatMessage> Edit,
    Action<string> Copy);

/// <summary>
/// Something in My Lumi's chat that reads as a message: a bubble, a chat card, a quiet event line. A gap in the
/// conversation puts the time above the first of them after it, as messaging apps do.
/// </summary>
public abstract partial class CompanionTranscriptItem : TranscriptItem, ICompanionItem
{
    protected CompanionTranscriptItem(string stableId)
        : base(stableId)
    {
    }

    /// <summary>The day and time over this item, after a pause in the conversation; null for none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimeHeader))]
    private string? _timeHeader;

    public bool HasTimeHeader => !string.IsNullOrEmpty(TimeHeader);

    /// <summary>A time header: "Today 11:55", "Yesterday 21:03", the weekday within a week, else the date.</summary>
    internal static string FormatTimeHeader(DateTimeOffset timestamp)
    {
        var local = timestamp.ToLocalTime();
        var today = DateTime.Today;
        var time = local.ToString("t", Loc.Culture);
        if (local.Date == today)
            return $"{Loc.MyLumi_Today} {time}";
        if (local.Date == today.AddDays(-1))
            return $"{Loc.MyLumi_Yesterday} {time}";
        if (local.Date > today.AddDays(-7))
            return $"{local.ToString("dddd", Loc.Culture)} {time}";
        return local.Year == today.Year
            ? $"{local.ToString("MMM d", Loc.Culture)}, {time}"
            : $"{local.ToString("d", Loc.Culture)}, {time}";
    }
}

/// <summary>
/// One chat bubble in My Lumi: the user's message on the right, or one of Lumi's on the left. A reply of
/// several paragraphs reads as several bubbles of one message, so <see cref="Part"/> numbers them; the
/// reaction and receipt sit under the last. A bubble can also hold a file Lumi shared, or one Lumi block
/// (a chart, a card), framed closely as media.
/// </summary>
public sealed partial class CompanionBubbleItem : CompanionTranscriptItem, ICompanionBubble
{
    private readonly ChatMessageViewModel _source;
    private readonly CompanionBubbleActions? _actions;
    private bool _isSeen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasText))]
    [NotifyPropertyChangedFor(nameof(IsMedia))]
    private string _text;

    [ObservableProperty]
    private bool _isContinuation;

    /// <summary>The newest message of the user's that nothing has answered yet: it says how far it got.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Receipt))]
    private bool _showsDelivery;

    public CompanionBubbleItem(
        ChatMessageViewModel source,
        string text,
        bool isOutgoing,
        int part,
        bool isLastPart,
        bool isContinuation,
        bool isSeen,
        bool playsEntrance,
        CompanionBubbleActions? actions,
        IReadOnlyList<string>? sharedFiles = null)
        : base($"companion:{source.Message.Id}:{part}")
    {
        _source = source;
        _actions = actions;
        _text = text;
        _isContinuation = isContinuation;
        _isSeen = isSeen;
        IsOutgoing = isOutgoing;
        Part = part;
        IsLastPart = isLastPart;
        PlaysEntrance = playsEntrance;
        Attachments = sharedFiles is { Count: > 0 }
            ? sharedFiles.Select(static path => new FileAttachmentItem(path)).ToList()
            : isOutgoing && part == 0
                ? source.Message.Attachments.Select(static path => new FileAttachmentItem(path)).ToList()
                : [];

        ReactCommand = isOutgoing || actions is null
            ? null
            : new RelayCommand<string>(emoji =>
            {
                if (!string.IsNullOrWhiteSpace(emoji))
                    _actions!.React(Message, emoji);
            });
        ReplyCommand = isOutgoing || actions is null || !HasText
            ? null
            : new RelayCommand(() => _actions!.Reply(Message, Text, Part > 0 || !IsLastPart));
        EditCommand = isOutgoing && actions is not null
            ? new RelayCommand(() => _actions!.Edit(Message))
            : null;
        CopyCommand = actions is null || !HasText ? null : new RelayCommand(() => _actions!.Copy(Text));

        if (isOutgoing)
            _source.PropertyChanged += OnSourcePropertyChanged;
    }

    public ChatMessage Message => _source.Message;
    public bool IsOutgoing { get; }
    public bool IsIncoming => !IsOutgoing;
    public int Part { get; }
    public bool IsLastPart { get; }
    public bool PlaysEntrance { get; }

    /// <summary>When the message was sent, shown beside the bubble under the pointer.</summary>
    public string Timestamp => Message.Timestamp.ToLocalTime().ToString("t", Loc.Culture);

    public StrataBubbleDelivery Delivery => !IsOutgoing || !IsLastPart
        ? StrataBubbleDelivery.None
        : _source.SteerState switch
        {
            MessageSteerState.Queued => StrataBubbleDelivery.Sending,
            MessageSteerState.Steering => StrataBubbleDelivery.Sent,
            MessageSteerState.Steered => StrataBubbleDelivery.Seen,
            MessageSteerState.Failed => StrataBubbleDelivery.Failed,
            _ => _isSeen ? StrataBubbleDelivery.Seen : StrataBubbleDelivery.Sent,
        };

    public bool IsEdited => IsLastPart && Message.EditedAt is not null;
    public string? Reaction => IsLastPart ? Message.Reaction : null;

    /// <summary>
    /// The caption under the bubble: "Edited" on an edited message, and how far the user's newest message got
    /// until Lumi answers it (a message that failed keeps saying so).
    /// </summary>
    public string? Receipt
    {
        get
        {
            if (!IsOutgoing || !IsLastPart)
                return null;

            var delivery = Delivery;
            var state = ShowsDelivery || delivery == StrataBubbleDelivery.Failed
                ? delivery switch
                {
                    StrataBubbleDelivery.Sending => Loc.MyLumi_ReceiptSending,
                    StrataBubbleDelivery.Sent => Loc.MyLumi_ReceiptDelivered,
                    StrataBubbleDelivery.Seen => Loc.MyLumi_ReceiptSeen,
                    StrataBubbleDelivery.Failed => Loc.MyLumi_ReceiptFailed,
                    _ => null,
                }
                : null;
            return IsEdited
                ? state is null ? Loc.MyLumi_Edited : $"{Loc.MyLumi_Edited} · {state}"
                : state;
        }
    }

    public string? QuoteAuthor => Part == 0 ? Message.ReplyTo?.Author ?? Loc.Author_Lumi : null;
    public string? QuoteText => Part == 0 && Message.ReplyTo is { } reply
        ? MessageReplyFormatter.BuildPreview(reply)
        : null;

    public List<FileAttachmentItem> Attachments { get; }
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasText => !string.IsNullOrWhiteSpace(Text);

    /// <summary>A file Lumi shared, or a chart, a card or a picture: framed closely, at full width.</summary>
    public bool IsMedia => IsIncoming && (HasAttachments && !HasText || CompanionText.IsMediaPart(Text));

    public IRelayCommand<string>? ReactCommand { get; }
    public IRelayCommand? ReplyCommand { get; }
    public IRelayCommand? EditCommand { get; }
    public IRelayCommand? CopyCommand { get; }

    string? ICompanionBubble.TimestampText => Timestamp;
    IEnumerable ICompanionBubble.DisplayAttachments => Attachments;
    ICommand? ICompanionBubble.ReactCommand => ReactCommand;
    ICommand? ICompanionBubble.ReplyCommand => ReplyCommand;
    ICommand? ICompanionBubble.EditCommand => EditCommand;
    ICommand? ICompanionBubble.CopyCommand => CopyCommand;

    /// <summary>The model read the message: its receipt turns to seen.</summary>
    public void MarkSeen()
    {
        if (_isSeen || !IsOutgoing)
            return;

        _isSeen = true;
        OnPropertyChanged(nameof(Delivery));
        OnPropertyChanged(nameof(Receipt));
    }

    /// <summary>The message's reaction, text or edit mark changed in place.</summary>
    public void RefreshFromMessage(string? text = null)
    {
        if (text is not null)
            Text = text;
        OnPropertyChanged(nameof(Reaction));
        OnPropertyChanged(nameof(IsEdited));
        OnPropertyChanged(nameof(Receipt));
    }

    internal void Detach()
    {
        if (IsOutgoing)
            _source.PropertyChanged -= OnSourcePropertyChanged;
    }

    private void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatMessageViewModel.SteerState))
        {
            OnPropertyChanged(nameof(Delivery));
            OnPropertyChanged(nameof(Receipt));
        }
        else if (e.PropertyName == nameof(ChatMessageViewModel.Content) && Message.EditedAt is not null)
            RefreshFromMessage(_source.Content);
    }
}

/// <summary>
/// A chat My Lumi started or handed work to, as a card in its conversation: the chat's title and how it stands
/// now (working, needs you, done), live from the chat itself. Opening it shows that chat.
/// </summary>
public sealed partial class CompanionChatCardItem : CompanionTranscriptItem, ICompanionChatCard
{
    private readonly Action<Guid>? _openChat;

    public CompanionChatCardItem(Guid chatId, string? title, Chat? chat, bool isContinuation, Action<Guid>? openChat, string stableId)
        : base(stableId)
    {
        ChatId = chatId;
        LinkedChat = chat;
        FallbackTitle = string.IsNullOrWhiteSpace(title) ? Loc.OpenChat : title.Trim();
        IsContinuation = isContinuation;
        _openChat = openChat;
    }

    public Guid ChatId { get; }

    /// <summary>The chat itself, so its title and state stay live while the card shows; null once it was deleted.</summary>
    public Chat? LinkedChat { get; }

    public string FallbackTitle { get; }
    public bool IsContinuation { get; }
    public bool CanOpen => LinkedChat is not null && _openChat is not null;
    IChatState? ICompanionChatCard.LinkedChat => LinkedChat;
    ICommand ICompanionChatCard.OpenCommand => OpenCommand;

    [RelayCommand]
    private void Open()
    {
        if (CanOpen)
            _openChat!(ChatId);
    }
}

/// <summary>
/// A quiet line in My Lumi for something that woke Lumi without the user typing: a reminder it set, or
/// a chat it started finishing. Opening it shows what woke it.
/// </summary>
public sealed partial class CompanionEventItem : CompanionTranscriptItem, ICompanionEvent
{
    private Action? _open;
    internal Guid? SenderChatId { get; }

    public CompanionEventItem(ChatMessageViewModel source, Action<string>? openJob, Action<Guid>? openChat)
        : base($"companion-event:{source.Message.Id}")
    {
        var wake = new JobWakeItem(source, showTimestamps: false, openJob, openChat);
        IsChatEvent = wake.IsChatEvent;
        Text = wake.IsChatEvent ? wake.ReasonText : wake.JobName;
        _open = wake.IsChatEvent && wake.CanOpenSourceChat
            ? () => wake.OpenSourceChatCommand.Execute(null)
            : wake.CanOpenJob ? () => wake.OpenJobCommand.Execute(null) : null;
    }

    /// <summary>A message another chat sent Lumi (<c>manage_chats</c>): a line naming that chat, which Lumi relays.</summary>
    public CompanionEventItem(ChatMessage message, string senderTitle, MessageSenderItem? sender = null)
        : base($"companion-event:{message.Id}")
    {
        IsChatEvent = true;
        Text = senderTitle.Length > 0
            ? string.Format(CultureInfo.CurrentCulture, Loc.MyLumi_UpdateFromChat, senderTitle)
            : Loc.MyLumi_UpdateFromAnotherChat;
        SenderChatId = sender?.ChatId;
        _open = sender is { CanOpen: true } ? () => sender.OpenCommand.Execute(null) : null;
    }

    internal void DisableSenderLink()
    {
        _open = null;
        OnPropertyChanged(nameof(CanOpen));
    }

    public string Text { get; }
    public bool IsChatEvent { get; }
    public bool CanOpen => _open is not null;
    ICommand ICompanionEvent.OpenCommand => OpenCommand;

    [RelayCommand]
    private void Open() => _open?.Invoke();
}

/// <summary>
/// How tall My Lumi's messages are before they have been shown, from the bubbles they make: a turn not
/// realized yet, or a stored exchange not built yet, reserves this much, so scrolling through the
/// conversation doesn't jump as they are built. Measured on the bubble template: a bubble of one line is
/// about 42 DIPs and each further line of about 72 characters adds 21.
/// </summary>
internal static partial class CompanionLayoutEstimate
{
    private const double OneLineBubble = 42;
    private const double MoreLine = 21;
    private const double CharactersPerLine = 72;
    // A bubble that follows its side's last one tucks up to it.
    private const double Tucked = 9;
    private const double TimeHeader = 35;
    private const double Reaction = 17;
    private const double ChatCard = 60;
    private const double Event = 37;
    private const double Attachment = 44;
    private const double Picture = 280;
    private const double Chart = 310;

    [GeneratedRegex(@"\]\([^)\s]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex LinkTarget();

    /// <summary>
    /// A turn of My Lumi's items: the user's message, or Lumi's bubbles, cards and lines after it, spaced as the
    /// transcript spaces a turn's items.
    /// </summary>
    public static double Turn(IReadOnlyCollection<TranscriptItem> items)
        => items.Sum(static item => Item(item).AtReferenceWidth) + Math.Max(0, items.Count - 1) * TranscriptLayoutMetrics.TurnSpacing;

    /// <summary>
    /// A stored exchange, from its outline: the user's message and Lumi's replies, each spaced as a turn's items
    /// are (the steps Lumi took stay hidden), with the time over them after a pause.
    /// </summary>
    public static double Exchange(IReadOnlyList<ChatOutlineEntry> entries, DateTimeOffset? previousExchangeAt)
        => ExchangeHeight(entries, previousExchangeAt).AtReferenceWidth;

    public static TranscriptHeight ExchangeHeight(IReadOnlyList<ChatOutlineEntry> entries, DateTimeOffset? previousExchangeAt)
    {
        var height = default(TranscriptHeight);
        var turns = 0;
        bool? lastOutgoing = null;
        foreach (var entry in entries)
        {
            TranscriptHeight message;
            bool? outgoing;
            if (entry.Role == "user")
            {
                if (string.Equals(entry.Author, CompanionText.EventAuthor, StringComparison.Ordinal))
                    continue;
                outgoing = TranscriptBuilder.ShowsAsUserMessage(entry.Role, entry.Author, entry.TextStart, entry.IsReceipt)
                           && CompanionText.IsUsersOwnMessage(entry.Author, entry.TextStart)
                    ? true
                    : null;
                message = outgoing == true ? Bubble(entry.TextLength, tucked: lastOutgoing == true) : new(Event);
            }
            else if (entry.Role == "assistant" && entry.TextLength > 0)
            {
                // The outline carries none of a reply's words (a silent one costs a short bubble here).
                outgoing = false;
                message = Bubble(entry.TextLength, tucked: lastOutgoing == false);
            }
            else
            {
                continue;
            }

            if (turns++ > 0)
                height += new TranscriptHeight(TranscriptLayoutMetrics.TurnSpacing);
            height += message;
            lastOutgoing = outgoing;
        }

        if (turns > 0 && entries[0].Role == "user" && TranscriptBuilder.StartsAfterPause(entries[0].Timestamp, previousExchangeAt))
            height += new TranscriptHeight(TimeHeader);
        return height.AtReferenceWidth < OneLineBubble ? new(OneLineBubble) : height;
    }

    internal static TranscriptHeight Item(TranscriptItem item)
    {
        if (item is not CompanionTranscriptItem message)
            return default;

        var header = new TranscriptHeight(message.HasTimeHeader ? TimeHeader : 0);
        return header + (message switch
        {
            CompanionBubbleItem bubble => Bubble(bubble),
            CompanionChatCardItem card => new TranscriptHeight(card.IsContinuation ? ChatCard - Tucked : ChatCard),
            _ => new TranscriptHeight(Event),
        });
    }

    private static TranscriptHeight Bubble(CompanionBubbleItem bubble)
    {
        var height = bubble.IsContinuation ? OneLineBubble - Tucked : OneLineBubble;
        if (bubble.Reaction is not null) height += Reaction;
        var block = bubble.IsMedia ? CompanionText.BlockLanguage(bubble.Text) : null;
        if (bubble.IsMedia && block is null) return new(height + Picture - OneLineBubble);
        if (block is "chart" or "mermaid") return new(height + Chart - OneLineBubble);
        if (bubble.HasAttachments) height += Attachment;
        return bubble.HasText ? new TranscriptHeight(height) + Words(bubble.Text!) : new(height);
    }

    // The empty lines that show between a bubble's lines. Plain text shows each blank line; markdown shows one wherever
    // one block gives way to another, except between the items of one list, which it sets one under the other however
    // the source spaces them (StrataMarkdown.PopulateMergedInlines).
    private static int BlankLines(string text)
    {
        var markdown = TranscriptMarkdown.ShouldRender(text);
        var shown = 0;
        var blanks = 0;
        var started = false;
        MdBlockKind? previous = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                blanks += started ? 1 : 0;
                continue;
            }

            var kind = markdown ? ListKind(line) : null;
            if (!markdown)
                shown += blanks;
            else if (started && !(kind is not null && kind == previous) && (blanks > 0 || kind != previous))
                shown++;
            blanks = 0;
            started = true;
            previous = kind;
        }

        return shown;
    }

    // The list a line is an item of, as Strata's markdown reads it; null for words.
    private static MdBlockKind? ListKind(string line)
        => MarkdownParser.TryParseTaskItem(line, out _, out _) ? MdBlockKind.TaskItem
            : MarkdownParser.TryParseBullet(line, out _) ? MdBlockKind.Bullet
            : MarkdownParser.TryParseNumberedItem(line, out _, out _) ? MdBlockKind.NumberedItem
            : null;

    private static TranscriptHeight Bubble(int characters, bool tucked)
        => new(tucked ? OneLineBubble - Tucked : OneLineBubble, (LinesOf(characters) - 1) * MoreLine);

    // Only soft wraps reflow. A link reads as its words, not its address.
    private static TranscriptHeight Words(string text)
    {
        var lines = 0;
        var wraps = 0;
        foreach (var line in LinkTarget().Replace(text, "]").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            lines++;
            wraps += LinesOf(line.Trim().Length) - 1;
        }

        return new((Math.Max(0, lines - 1) + BlankLines(text)) * MoreLine, wraps * MoreLine);
    }

    private static int LinesOf(int characters) => Math.Max(1, (int)Math.Ceiling(characters / CharactersPerLine));
}
