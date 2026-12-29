using System.Text;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.MyLumi;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    internal SideChatViewModel CreateSideChat(Chat chat) =>
        new(chat, _dataStore, GetStreamingAssistantMessage, _aiFeatures.AnswerSideQuestionAsync);

    internal Task<string> AnswerSideQuestionAsync(Chat chat, SideQuestion question, Action<string> chunk, CancellationToken token) =>
        SideChatViewModel.AnswerAsync(chat, _dataStore, GetStreamingAssistantMessage,
            _aiFeatures.AnswerSideQuestionAsync, question, chunk, token);
}

internal sealed class SideChatViewModel(
    Chat chat, DataStore store, Func<Guid, ChatMessage?> getStreamingReply,
    Func<string, Action<string>, CancellationToken, Task<string>> ask)
    : SideChatSession(chat.Id, store.Data.Settings.SendWithEnter, store.Data.Settings.ShowAnimations,
        (question, chunk, token) => AnswerAsync(chat, store, getStreamingReply, ask, question, chunk, token))
{
    internal static async Task<string> AnswerAsync(Chat chat, DataStore store, Func<Guid, ChatMessage?> getStreamingReply,
        Func<string, Action<string>, CancellationToken, Task<string>> ask,
        SideQuestion question, Action<string> chunk, CancellationToken token)
    {
        // Capture before the storage read: the reply can finish while we await it, or a queued
        // send may already have put that same unfinished message in the transcript.
        var streaming = getStreamingReply(chat.Id);
        if (streaming is not null && ChatRunVisibility.IsHidden(chat.Messages.FindLast(static m => m.Role == "user")?.Run, streaming))
            streaming = null;
        var recent = await store.ReadRecentChatMessagesAsync(chat, 40, conversationOnly: !chat.IsCompanion,
            cancellationToken: token, visibleOnly: true);
        token.ThrowIfCancellationRequested();
        if (streaming is not null && recent.All(message => message.Id != streaming.Id))
            recent = [.. recent, streaming];
        try
        {
            return await ask(BuildQuestion(chat, recent, question), chunk, token);
        }
        catch (ByokOnlyRequestBlockedException)
        {
            throw new SideQuestionBlockedException();
        }
    }

    private static string BuildQuestion(Chat chat, IReadOnlyList<ChatMessage> recent, SideQuestion question)
    {
        var prompt = new StringBuilder("Recent chat:\n");
        // Keep the most recent visible words, not tool arguments, reasoning or the main composer's queued work.
        var lines = new Stack<string>();
        var remaining = 32_000;
        for (var i = recent.Count - 1; i >= 0 && remaining > 0; i--)
        {
            var message = recent[i];
            if (message.ParentToolCallId is not null || message.IsPendingPausedSend
                || message.SteerDelivery is MessageSteerState.Queued or MessageSteerState.Failed)
                continue;

            var text = chat.IsCompanion ? CompanionText.ShownText(message)
                : message.Role is "user" or "assistant" ? MessageCommentFormatter.TextWithComments(message) : null;
            if (string.IsNullOrWhiteSpace(text))
                continue;

            var line = QuotePreview.Truncate(MessageReplyFormatter.DescribeForTranscript(message.ReplyTo) + text,
                Math.Min(remaining, 8_000));
            lines.Push((message.Role == "user" ? "User: " : "Lumi: ") + line);
            remaining -= line.Length;
        }
        foreach (var line in lines)
            prompt.AppendLine(line);

        prompt.AppendLine("\nSide conversation:");
        foreach (var turn in question.History)
        {
            if (turn.Quote is not null)
                prompt.Append("Selected text: ").AppendLine(turn.Quote);
            prompt.Append("Question: ").AppendLine(turn.Question);
            prompt.Append("Answer: ").AppendLine(turn.Answer);
        }
        if (question.Quote is not null)
            prompt.Append("Selected text: ").AppendLine(question.Quote);
        prompt.Append("Latest question: ").AppendLine(question.Question);
        return prompt.ToString();
    }
}
