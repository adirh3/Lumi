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
        IEnumerable<UserPromptHistoryItem> history, IReadOnlySet<Guid> chatIds, string prefix)
    {
        var phrases = EndingPhrases(prefix).ToArray();
        if (phrases.Length == 0)
            return null;

        // Every possible match contains the shortest phrase. Filter before grouping the history.
        var prompts = history.Where(item => chatIds.Contains(item.ChatId)
                && item.Content.Contains(phrases[^1], StringComparison.OrdinalIgnoreCase))
            .Select(item => (Text: item.Content.Trim(), item.Timestamp))
            .GroupBy(item => item.Text, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= 2 && IsCandidate(group.Key))
            .Select(group => (Latest: group.MaxBy(item => item.Timestamp), Count: group.Count()))
            .OrderByDescending(item => item.Count)
            .ThenByDescending(item => item.Latest.Timestamp)
            .Select(item => item.Latest.Text)
            .ToArray();

        // Try the longest ending of the draft first. For equal matches, prefer a prompt's
        // opening over a phrase further in, then keep the usual frequency and recency order.
        foreach (var phrase in phrases)
        {
            string? continuation = null;
            var complete = false;
            foreach (var prompt in prompts)
            {
                var offset = MatchOffset(prompt, phrase, prefix.Length);
                if (offset < 0)
                    continue;

                var end = offset + phrase.Length;
                if (end == prompt.Length)
                    complete = true;
                else if (offset == 0)
                    return phrase.Length == prefix.Length ? prompt : string.Concat(prefix, prompt.AsSpan(end));
                else
                    continuation ??= string.Concat(prefix, prompt.AsSpan(end));
            }
            if (complete || continuation is not null)
                return continuation;
        }
        return null;
    }

    private static IEnumerable<string> EndingPhrases(string prefix)
    {
        for (var i = 0; i < prefix.Length; i++)
        {
            if (char.IsWhiteSpace(prefix[i]) || (i > 0 && !char.IsWhiteSpace(prefix[i - 1])))
                continue;
            var phrase = prefix[i..];
            if (!RemotePromptCompletion.CanComplete(phrase))
                yield break;
            yield return phrase;
        }
    }

    private static int MatchOffset(string prompt, string phrase, int draftLength)
    {
        var start = 0;
        while (start < prompt.Length)
        {
            var offset = prompt.IndexOf(phrase, start, StringComparison.OrdinalIgnoreCase);
            if (offset < 0)
                break;
            var remaining = prompt.Length - offset - phrase.Length;
            if ((offset == 0 || char.IsWhiteSpace(prompt[offset - 1]))
                && draftLength + remaining <= RemotePromptCompletion.MaxPromptLength)
                return offset;
            start = offset + 1;
        }
        return -1;
    }
}
