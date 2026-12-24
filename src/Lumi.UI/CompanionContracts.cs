using System.Collections;
using System.ComponentModel;
using System.Windows.Input;
using StrataTheme.Controls;

namespace Lumi.UI;

// What My Lumi's chat shows, as the shared templates bind to it. Each app's own items implement these.

/// <summary>A row of My Lumi's chat. After a pause the first one has the time over it, as messaging apps show it.</summary>
public interface ICompanionItem : INotifyPropertyChanged
{
    string? TimeHeader { get; }
    bool HasTimeHeader { get; }
}

/// <summary>A message, on the side of whoever wrote it.</summary>
public interface ICompanionBubble : ICompanionItem
{
    bool IsOutgoing { get; }

    /// <summary>It follows another of the same side, and tucks up to it.</summary>
    bool IsContinuation { get; }

    /// <summary>A file, a picture or a block, framed closely.</summary>
    bool IsMedia { get; }

    string? Text { get; }
    bool HasText { get; }

    /// <summary>What it shares, each drawn by its own template: a file as its chip.</summary>
    IEnumerable? DisplayAttachments { get; }
    bool HasAttachments { get; }

    string? QuoteAuthor { get; }
    string? QuoteText { get; }

    /// <summary>When it was sent, beside the bubble under the pointer.</summary>
    string? TimestampText { get; }

    /// <summary>How far the user's message got, and whether it was edited.</summary>
    string? Receipt { get; }
    StrataBubbleDelivery Delivery { get; }
    string? Reaction { get; }
    bool PlaysEntrance { get; }

    // What it offers under the pointer. Null for what this message can't do.
    ICommand? ReactCommand { get; }
    ICommand? ReplyCommand { get; }
    ICommand? EditCommand { get; }
    ICommand? CopyCommand { get; }
}

/// <summary>A chat Lumi started or handed work to: what it is called and how it stands, live, and a way into it.</summary>
public interface ICompanionChatCard : ICompanionItem
{
    /// <summary>The chat as it stands now. Null when it is gone, or this app doesn't know it.</summary>
    IChatState? LinkedChat { get; }

    /// <summary>What the chat was called when the card was made.</summary>
    string FallbackTitle { get; }
    bool IsContinuation { get; }
    bool CanOpen { get; }
    ICommand OpenCommand { get; }
}

/// <summary>What woke Lumi without the user typing: a job, or word from another chat.</summary>
public interface ICompanionEvent : ICompanionItem
{
    string Text { get; }
    bool IsChatEvent { get; }
    bool CanOpen { get; }
    ICommand OpenCommand { get; }
}
