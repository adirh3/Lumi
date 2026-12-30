using System;
using System.Collections.Generic;
using System.Linq;
using Lumi.Models;

namespace Lumi.Services;

/// <summary>
/// The prompts plain ↑ brings back into an empty composer, newest first: everything the user typed, short
/// prompts such as "Continue" included, without the messages they didn't write.
/// </summary>
internal static class PromptRecall
{
    /// <summary>
    /// Whether a message is the user's own words, not a receipt nor what a job, a managing chat, My Lumi or an app
    /// using the local API sent. <c>ChatStore.ReadUserPromptsAsync</c> applies it in SQL.
    /// </summary>
    internal static bool IsUsersOwn(ChatMessage message) =>
        message.Role == "user" && message.InteractionReceipt is null && !Context.ChatDigest.IsAutomated(message)
        && message.Author is not (MyLumi.CompanionText.EventAuthor or LocalApi.LocalChatTurn.Author);

    internal static bool IsRecallable(ChatMessage message) => IsUsersOwn(message) && IsRecallable(message.Content);

    private static bool IsRecallable(string content) =>
        !string.IsNullOrWhiteSpace(content)
        && !content.AsSpan().TrimStart().StartsWith("Background job triggered", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<string> NewestFirst(IReadOnlyList<ChatMessage> messages)
    {
        var prompts = new List<string>();
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (IsRecallable(messages[i]))
                prompts.Add(messages[i].Content);
        }

        return Merge(prompts);
    }

    /// <summary>The given chat's prompts first, then the other chats' in <paramref name="projectChatIds"/>.</summary>
    internal static IReadOnlyList<string> Order(
        IEnumerable<UserPromptHistoryItem> history, Guid? chatId, IReadOnlySet<Guid> projectChatIds)
    {
        var items = history
            .Where(item => (item.ChatId == chatId || projectChatIds.Contains(item.ChatId)) && IsRecallable(item.Content))
            .OrderByDescending(static item => item.Timestamp)
            .ToArray();
        return Merge(
            items.Where(item => item.ChatId == chatId).Select(static item => item.Content),
            items.Where(item => item.ChatId != chatId).Select(static item => item.Content));
    }

    /// <summary>Trimmed prompts in order, each kept once where it first appears.</summary>
    internal static List<string> Merge(params IEnumerable<string>[] sources)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prompts = new List<string>();
        foreach (var prompt in sources.SelectMany(static source => source))
        {
            var text = prompt.Trim();
            if (text.Length > 0 && seen.Add(text))
                prompts.Add(text);
        }

        return prompts;
    }
}
