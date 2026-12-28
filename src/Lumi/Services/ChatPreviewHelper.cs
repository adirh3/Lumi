using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.MyLumi;

namespace Lumi.Services;

internal static class ChatPreviewHelper
{
    internal const int MaxLength = 180;

    /// <param name="companion">The chat is My Lumi: its preview is the last bubble, never what stays out of them.</param>
    public static string? FromMessages(IReadOnlyList<ChatMessage> messages, bool companion = false)
    {
        // A quiet job run (still checking, or without news) is not what the chat last said to anyone.
        var quiet = ChatRunVisibility.QuietMask(messages);
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (quiet[index])
                continue;
            if (companion)
            {
                // A bubble reads as plain words in a list row, as a messaging app previews it.
                if (CompanionText.ShownText(message) is { } text
                    && FromContent(CompanionPreview(text)) is { } shown)
                    return shown;
                continue;
            }

            if (message.Role is not ("user" or "assistant"))
                continue;
            if (message.Role == "assistant" && message.IsStreaming)
                continue;

            var preview = FromContent(message.Content);
            if (preview is not null)
                return preview;
        }

        return null;
    }

    // My Lumi's words as plain text, each block it sent (a chart, a card) named for what it is rather than its source.
    private static string CompanionPreview(string text)
        => string.Join(' ', CompanionText.SplitIntoBubbles(text).Select(static bubble =>
            CompanionText.BlockLanguage(bubble) switch
            {
                null => MessageReplyFormatter.StripMarkdown(bubble),
                "chart" => Loc.MyLumi_PreviewChart,
                "mermaid" => Loc.MyLumi_PreviewDiagram,
                "card" => Loc.MyLumi_PreviewCard,
                "comparison" => Loc.MyLumi_PreviewComparison,
                "confidence" => Loc.MyLumi_PreviewConfidence,
                _ => Loc.MyLumi_PreviewCode,
            }));

    public static string? FromContent(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        var normalized = string.Join(
            ' ',
            content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= MaxLength
            ? normalized
            : normalized[..(MaxLength - 1)] + "…";
    }
}
