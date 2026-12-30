using System.Collections;
using System.ComponentModel;
using Avalonia.Data.Converters;
using Lumi.Models;

namespace Lumi.UI;

/// <summary>A chat as any card that stands for it shows it: its name, and the one state it is in.</summary>
public interface IChatState : INotifyPropertyChanged
{
    string Title { get; }
    ChatListState ListState { get; }
}

/// <summary>A chat's row in a list: how it stands, where it belongs, and the sub-chats under it.</summary>
public interface IChatRow : IChatState
{
    Guid Id { get; }
    Guid? ParentChatId { get; }

    /// <summary>What a screen reader calls it.</summary>
    string AccessibilityName { get; }

    /// <summary>Where it belongs, for screen readers, even where the row has no room to say so.</summary>
    string? SidebarDetails { get; }

    bool HasUnreadMessages { get; }
    bool IsPinned { get; }

    /// <summary>Its project is named only where the list spans projects.</summary>
    bool ShowProjectBadge { get; }
    string? ProjectBadgeText { get; }
    bool HasTag { get; }
    string? TagName { get; }
    string? TagColor { get; }

    /// <summary>The row sits under its parent, on the branch drawn in its indent, which ends at the last one.</summary>
    bool IsSubChat { get; }
    bool IsLastSubChat { get; }

    /// <summary>How many sub-chats sit under the row. Its pill counts them, and folds them away.</summary>
    int SubChatCount { get; }
    bool HasSubChats { get; }
    bool IsSubChatsExpanded { get; }

    /// <summary>Folded, the most urgent state among them, which the pill shows. Idle when there is none, or they show.</summary>
    ChatListState CollapsedSubChatState { get; }

    /// <summary>One of them is the open chat, so the folded pill says where it went.</summary>
    bool HoldsActiveSubChat { get; }
}

/// <summary>Chats listed under one heading.</summary>
public interface IChatGroup
{
    string Label { get; }
    bool HasHeading { get; }

    /// <summary>The state its chats are in, where the list is grouped by state: the heading ends with that mark. Null otherwise.</summary>
    ChatListState? State { get; }

    IEnumerable Chats { get; }
}

/// <summary>Which state a chat shows when several things are true of it, how that state looks, and what it is called.</summary>
public static class ChatStates
{
    public static ChatListState Of(
        bool needsYouNow, bool isPaused, bool isRunning, bool hasUnread, bool replyNeedsInput, bool isSessionActive) =>
        needsYouNow ? ChatListState.NeedsYouNow
        : isPaused ? ChatListState.Paused
        : isRunning ? ChatListState.Working
        : hasUnread ? replyNeedsInput ? ChatListState.ReplyNeedsInput : ChatListState.Unread
        : isSessionActive ? ChatListState.Background
        : ChatListState.Idle;

    /// <summary>
    /// What a folded parent's pill shows for its sub-chats: the most urgent state it can draw, a chat waiting on
    /// the user before one that works, before one that is unread. Paused chats and background work show nothing.
    /// </summary>
    public static ChatListState OfFolded(IEnumerable<ChatListState> subChats) =>
        subChats.Where(static state => state is not (ChatListState.Paused or ChatListState.Background))
            .DefaultIfEmpty(ChatListState.Idle).Max();

    /// <summary>
    /// The one state that stands for the chats a status filter keeps. Those that need the user are more often waiting than
    /// blocked, so their mark is steady. Null when the chats are not grouped by status.
    /// </summary>
    public static ChatListState? OfGroup(ChatFilterKind? status) => status switch
    {
        ChatFilterKind.NeedsYou => ChatListState.ReplyNeedsInput,
        ChatFilterKind.Working => ChatListState.Working,
        ChatFilterKind.Unread => ChatListState.Unread,
        ChatFilterKind.Read => ChatListState.Idle,
        _ => null,
    };

    /// <summary>The chat waits on the user, so its mark is orange.</summary>
    public static bool WaitsOnUser(this ChatListState state) => state is ChatListState.NeedsYouNow or ChatListState.ReplyNeedsInput;

    /// <summary>The chat works, or is blocked on the user, right now, so its mark blinks.</summary>
    public static bool IsLive(this ChatListState state) => state is ChatListState.NeedsYouNow or ChatListState.Working;

    public static readonly IValueConverter Shown = new FuncValueConverter<ChatListState, bool>(static state => state != ChatListState.Idle);
    public static readonly IValueConverter Hidden = new FuncValueConverter<ChatListState, bool>(static state => state == ChatListState.Idle);
    public static readonly IValueConverter Waits = new FuncValueConverter<ChatListState, bool>(static state => state.WaitsOnUser());
    public static readonly IValueConverter Blinks = new FuncValueConverter<ChatListState, bool>(static state => state.IsLive());

    public static readonly IValueConverter Words = new FuncValueConverter<ChatListState, string>(static state => UIText.Lookup(state switch
    {
        ChatListState.NeedsYouNow => "ChatHover_StateInput",
        ChatListState.Paused => "Chat_Paused",
        ChatListState.Working => "ChatHover_StateWorking",
        ChatListState.ReplyNeedsInput => "ChatHover_StateReplyInput",
        ChatListState.Unread => "ChatHover_StateUnread",
        ChatListState.Background => "ChatHover_StateBackground",
        _ => "ChatHover_StateIdle",
    }));
}