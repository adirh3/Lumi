using System;
using System.Collections.Generic;
using System.Linq;
using Lumi.Remote.Protocol;

namespace Lumi.Services;

internal static class PromptCompletion
{
    internal static bool IsCandidate(string content)
    {
        var text = content.AsSpan().Trim();
        return text.Length is >= 8 and <= RemotePromptCompletion.MaxPromptLength
            && text.IndexOfAny(['\r', '\n', '[', ']']) < 0
            && !text.StartsWith("Background job triggered", StringComparison.OrdinalIgnoreCase)
            && !SuggestionHistoryRanker.IsTrivialRequest(content);
    }

    internal static string? Find(
        IEnumerable<UserPromptHistoryItem> history, IReadOnlySet<Guid> chatIds, string prefix) =>
        history.Where(item => chatIds.Contains(item.ChatId))
            .Select(item => (Text: item.Content.Trim(), item.Timestamp))
            .Where(item => RemotePromptCompletion.Extends(item.Text, prefix) && IsCandidate(item.Text))
            .GroupBy(item => item.Text, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= 2)
            .OrderByDescending(group => group.Count())
            .ThenByDescending(group => group.Max(item => item.Timestamp))
            .FirstOrDefault()?
            .MaxBy(item => item.Timestamp).Text;
}
