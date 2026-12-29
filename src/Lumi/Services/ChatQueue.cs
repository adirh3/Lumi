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

    public static bool OnlyInternalSends(Chat chat) => chat.WaitingSends.Count > 0
        && chat.WaitingSends.TrueForAll(static message => message.Activity is not null || message.ReplyToSender);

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

    public static void Take(Chat chat, ChatMessage first)
    {
        var pending = chat.WaitingSends;
        if (!pending.Remove(first))
            throw new InvalidOperationException("The input is no longer waiting.");
        if (first.Activity is not { } activity)
            return;

        first.RequiresFreshTurn = true;
        if (activity.GroupKey is { } group && pending.Count > 0)
        {
            bool Matches(ChatMessage item) => item.Activity is { } next && next.Kind == activity.Kind && next.GroupKey == group;
            var others = pending.FindAll(Matches);
            if (others.Count > 0)
            {
                pending.RemoveAll(Matches);
                activity = activity with { AdditionalInputs = [.. others] };
            }
        }
        first.Activity = activity with { AwaitingSubmission = true };
    }

    public static void Restore(Chat chat, ChatMessage first)
    {
        if (first.Activity is not { AwaitingSubmission: true } activity)
            throw new InvalidOperationException("Only an unsubmitted activity can return to the queue.");
        if (activity.AdditionalInputs is { } others)
            chat.WaitingSends.InsertRange(0, others);
        first.Activity = activity with
        {
            AdditionalInputs = null, AwaitingSubmission = false, Outcome = JobRunOutcomes.Pending, CheckedAt = null
        };
        chat.WaitingSends.Insert(0, first);
    }
}
