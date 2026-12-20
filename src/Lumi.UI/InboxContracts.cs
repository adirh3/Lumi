using System.Collections;
using System.ComponentModel;
using System.Windows.Input;

namespace Lumi.UI;

/// <summary>What waits for the user across every chat, as the card beside the list shows it: this computer's, or another's.</summary>
public interface IChatInbox : INotifyPropertyChanged
{
    /// <summary>The chats that ask for something, then those with a reply nobody read (<see cref="IInboxChat"/>).</summary>
    IEnumerable NotificationChats { get; }
    bool HasNotifications { get; }
    /// <summary>Nothing waits and nothing works.</summary>
    bool IsNotificationInboxEmpty { get; }
    ICommand OpenUnreadChatCommand { get; }

    bool HasUnreadOverflow { get; }
    string? UnreadOverflowText { get; }
    /// <summary>
    /// Narrows the list to every unread chat, from the line that counts those the card leaves out. Null where the list
    /// can't be narrowed: the line then only counts them.
    /// </summary>
    ICommand? ShowAllUnreadChatsCommand { get; }
    bool HasUnreadChats { get; }
    ICommand MarkAllChatsReadCommand { get; }

    bool HasChatActivity { get; }
    string? ChatActivitySummary { get; }
    bool CanPauseAllChats { get; }
    int RunningChatCount { get; }
    ICommand PauseAllChatsCommand { get; }
    bool CanResumeAllChats { get; }
    int PausedChatCount { get; }
    ICommand ResumeAllChatsCommand { get; }
    string? BulkChatPauseError { get; }
}

/// <summary>A chat in the inbox: what it asks, or where its unread reply is.</summary>
public interface IInboxChat
{
    string Title { get; }
    bool NeedsInput { get; }
    /// <summary>What it asks. Without it, its project shows.</summary>
    string? AskHint { get; }
    bool HasProject { get; }
    string? ProjectName { get; }
    /// <summary>The project's hue (#AARRGGBB).</summary>
    string? ProjectColor { get; }
    string TimeLabel { get; }
    /// <summary>The first unread one after those that ask.</summary>
    bool StartsUnreadSection { get; }
    string AccessibleName { get; }
    string AccessibleDetails { get; }
}