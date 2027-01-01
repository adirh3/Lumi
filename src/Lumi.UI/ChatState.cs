using System.Collections;
using System.Collections.ObjectModel;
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
    IEnumerable Chats { get; }
    ObservableCollection<ChatListSection> Sections { get; }
}

/// <summary>One stretch of top-level rows, or the independently scrolling children of one parent.</summary>
public sealed class ChatListSection
{
    internal Guid? ParentId { get; }
    private ChatListSection(Guid? parentId) => ParentId = parentId;

    public bool IsSubChats => ParentId.HasValue;
    public ObservableCollection<IChatRow> Rows { get; } = [];

    // Remove folded families first. Moving the following lists instead would recreate their scroll viewers.
    public static void Update(ObservableCollection<ChatListSection> sections, IReadOnlyList<IChatRow> chats)
    {
        if (sections.Count > 1)
        {
            var expanded = chats.Where(static row => row.HasSubChats && row.IsSubChatsExpanded)
                .Select(static row => row.Id).ToHashSet();
            for (var i = sections.Count - 1; i >= 0; i--)
            {
                if (sections[i].ParentId is not { } parent || expanded.Contains(parent))
                    continue;
                if (i + 1 < sections.Count && !sections[i + 1].IsSubChats)
                    sections.RemoveAt(i + 1);
                sections.RemoveAt(i);
            }
        }

        var index = 0;
        for (var start = 0; start < chats.Count;)
        {
            var parentId = ParentOf(chats[start]);
            var end = start + 1;
            while (end < chats.Count && ParentOf(chats[end]) == parentId)
                end++;

            if (index == sections.Count || sections[index].ParentId != parentId)
            {
                var existing = parentId is null ? null : sections.Skip(index).FirstOrDefault(section => section.ParentId == parentId);
                if (existing is null)
                    sections.Insert(index, new ChatListSection(parentId));
                else
                    sections.Move(sections.IndexOf(existing), index);
            }

            var rows = sections[index++].Rows;
            for (var i = start; i < end; i++)
            {
                var position = i - start;
                // What left goes first. Otherwise every row below it moves up by itself, and the list builds each one again.
                while (position < rows.Count && !IsShown(rows[position], i, end))
                    rows.RemoveAt(position);
                if (position < rows.Count && ReferenceEquals(rows[position], chats[i]))
                    continue;
                var previous = position < rows.Count ? rows.IndexOf(chats[i]) : -1;
                if (previous < 0)
                    rows.Insert(position, chats[i]);
                else
                    rows.Move(previous, position);
            }
            while (rows.Count > end - start)
                rows.RemoveAt(rows.Count - 1);
            start = end;
        }
        while (sections.Count > index)
            sections.RemoveAt(sections.Count - 1);

        static Guid? ParentOf(IChatRow row) => row.IsSubChat ? row.ParentChatId : null;

        // A row that keeps its place matches on the first compare, so a list that didn't change stays cheap.
        bool IsShown(IChatRow row, int from, int to)
        {
            for (var i = from; i < to; i++)
                if (ReferenceEquals(chats[i], row))
                    return true;
            return false;
        }
    }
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