using Lumi.Models;

namespace Lumi.Services;

/// <summary>
/// A single durable queue. Foreground messages keep FIFO and always precede background inputs.
/// A group is taken at dispatch, never while a turn is running, so later arrivals start a new batch.
/// </summary>
internal static class ChatQueue
{
    public static ChatActivity? Inbox(DataStore store, Chat chat, ChatMessage message, Guid sender)
    {
        if (!ChatStrategies.HasBackgroundInbox(store, chat))
            return null;

        var kind = ChatStrategies.UpdatesFor(store, chat, sender, message);
        return new ChatActivity
        {
            Kind = kind.Id,
            GroupKey = message.HasExternalModelSelection || message.RunOptions != ChatRunOptions.None ? null : chat.Id
        };
    }

    public static bool IsFollowUp(ChatMessage message) => message.Activity is null && !message.ReplyToSender;

    public static IReadOnlyList<ChatMessage> Visible(Chat chat) =>
        chat.WaitingSends.Exists(static message => message.Activity is not null)
            ? chat.WaitingSends.FindAll(static message => message.Activity is null) : chat.WaitingSends;

    // A build without the source of an activity keeps its inputs dormant. They must
    // neither occupy the session nor be submitted as ordinary messages.
    public static ChatMessage? Next(Chat? chat) =>
        chat?.WaitingSends.Find(static message => message.Activity is null)
        ?? chat?.WaitingSends.Find(IsAvailableActivity);

    public static bool IsAvailableActivity(ChatMessage message) =>
        message.Activity is { } activity && ChatStrategies.Activity(activity.Kind) is not null;

    public static void BeginSubmission(Chat chat, ChatMessage message)
    {
        if (IsFollowUp(message))
            return;

        // A fresh input can follow Stop. Only a turn started for this input can resume in the session.
        chat.UnfinishedTurn = UnfinishedChatTurn.None;
        message.RequiresFreshTurn = true;
        chat.PendingInputId = message.Id;
    }

    public static ChatMessage? PendingInput(Chat chat) => chat.PendingInputId is { } id
        ? chat.Messages.FindLast(message => message.Id == id) : null;

    public static void Take(Chat chat, ChatMessage first)
    {
        var pending = chat.WaitingSends;
        if (!pending.Remove(first))
            throw new InvalidOperationException("The input is no longer waiting.");
        BeginSubmission(chat, first);
        if (first.Activity is not { } activity)
            return;

        // Batchable updates have no model override. Use the recipient's pick at dispatch, not at arrival.
        if (activity.GroupKey is not null)
            first.Model = null;
        if (activity.GroupKey is { } group && pending.Count > 0)
        {
            bool Matches(ChatMessage item) => item.Activity is { } next && next.Kind == activity.Kind && next.GroupKey == group;
            var others = pending.FindAll(Matches);
            if (others.Count > 0)
            {
                pending.RemoveAll(Matches);
                first.Activity = activity with { AdditionalInputs = [.. others] };
            }
        }
    }

    public static void Restore(Chat chat, ChatMessage first)
    {
        if (chat.PendingInputId != first.Id)
            throw new InvalidOperationException("Only the unsubmitted input can return to the queue.");
        chat.PendingInputId = null;
        if (first.Activity is { } activity)
        {
            if (activity.AdditionalInputs is { } others)
                chat.WaitingSends.InsertRange(0, others);
            first.Activity = activity with { AdditionalInputs = null, Outcome = JobRunOutcomes.Pending, CheckedAt = null };
        }
        chat.WaitingSends.Insert(0, first);
    }
}
