using System;
using System.Collections.Generic;
using System.Text.Json;
using StrataTheme.Controls;

namespace Lumi.Services.MyLumi;

/// <summary>
/// How My Lumi's words become chat bubbles: a reply's words as one bubble, with a block or a picture as a message of
/// its own; the silence marker that means "nothing to say"; and the text of a <c>send_message</c> call, the way Lumi
/// sends a message of its own on purpose.
/// </summary>
public static class CompanionText
{
    /// <summary>The tool My Lumi sends a message with while it keeps working ("checking 👀").</summary>
    public const string SendMessageTool = "send_message";

    /// <summary>The tool My Lumi reacts to the user's latest message with.</summary>
    public const string ReactTool = "react";

    /// <summary>A reply that is only this marker says nothing: the companion chose silence.</summary>
    public const string SilenceMarker = "NO_REPLY";

    /// <summary>
    /// Author of user-role messages the companion receives but the user never typed (its greeting cue, an
    /// edit to an earlier message). They steer the model and stay out of the bubbles.
    /// </summary>
    public const string EventAuthor = "My Lumi Event";

    public static bool IsCompanionTool(string? toolName)
        => toolName is SendMessageTool or ReactTool;

    /// <summary>True when <paramref name="text"/> is empty or only the silence marker.</summary>
    public static bool IsSilence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return true;

        var trimmed = text.Trim().Trim('`', '*', '_', '.', ' ');
        return string.Equals(trimmed, SilenceMarker, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A reply as the messages it reads as. Its words are one bubble, however many paragraphs they run to: a second
    /// message is Lumi's choice, made with <c>send_message</c>, never a blank line's. Only what any chat app sends as a
    /// message of its own stands apart: a fenced block (a chart, a card, code) and a picture on a line of its own, each
    /// a bubble between the words around it.
    /// </summary>
    public static IReadOnlyList<string> SplitIntoBubbles(string? text)
    {
        if (IsSilence(text))
            return [];

        var bubbles = new List<string>();
        foreach (var (segment, isFence) in SplitFences(text!.Replace("\r\n", "\n").Trim()))
        {
            if (isFence)
                bubbles.Add(segment);
            else
                bubbles.AddRange(SplitPictures(segment));
        }

        return bubbles;
    }

    /// <summary>A bubble that is a picture or one fenced block (a chart, a card, code) rather than words.</summary>
    public static bool IsMediaPart(string? part)
    {
        if (string.IsNullOrWhiteSpace(part))
            return false;

        var trimmed = part.Trim();
        return trimmed.StartsWith("```", StringComparison.Ordinal) && trimmed.EndsWith("```", StringComparison.Ordinal) && trimmed.Length > 6
               || IsPicture(trimmed);
    }

    /// <summary>The language of a bubble that is one fenced block ("chart", "card", "" for plain code); null for words.</summary>
    public static string? BlockLanguage(string? part)
    {
        var trimmed = part?.Trim();
        if (trimmed is null || !trimmed.StartsWith("```", StringComparison.Ordinal))
            return null;

        return trimmed.Split('\n', 2)[0][3..].Trim().ToLowerInvariant();
    }

    /// <summary>Markdown that shows the picture at <paramref name="path"/>, an absolute file path, named by its file.</summary>
    public static string ImageMarkdown(string path)
    {
        var name = System.IO.Path.GetFileName(path).Replace("[", "").Replace("]", "");
        // Parentheses would end the link early; escaped, the address still names the same file.
        var address = new Uri(path).AbsoluteUri.Replace("(", "%28").Replace(")", "%29");
        return $"![{(name.Length > 0 ? name : "image")}]({address})";
    }

    // A picture on a line of its own, exactly as Strata's markdown tells one apart (its address may hold parentheses).
    private static bool IsPicture(string text)
        => text.IndexOf('\n') < 0 && MarkdownParser.TryParseStandaloneImage(text, out _, out _);

    // The text around fenced blocks, and each block, in order. A block left open runs to the end.
    private static IEnumerable<(string Segment, bool IsFence)> SplitFences(string text)
    {
        var lines = text.Split('\n');
        var words = new List<string>();
        var fence = new List<string>();
        var inFence = false;
        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (!inFence)
                {
                    if (string.Join("\n", words).Trim() is { Length: > 0 } before)
                        yield return (before, false);
                    words.Clear();
                    fence.Add(line);
                    inFence = true;
                }
                else
                {
                    fence.Add(line);
                    yield return (string.Join("\n", fence).Trim(), true);
                    fence.Clear();
                    inFence = false;
                }

                continue;
            }

            (inFence ? fence : words).Add(line);
        }

        if (fence.Count > 0)
            yield return (string.Join("\n", fence).Trim(), true);
        if (string.Join("\n", words).Trim() is { Length: > 0 } after)
            yield return (after, false);
    }

    // The words stay together; a picture on a line of its own is a message of its own, as a photo is, between the words
    // before and after it. A silence marker among the words (a reply that says something, then "NO_REPLY") is left out.
    private static IEnumerable<string> SplitPictures(string text)
    {
        var paragraphs = new List<string>();
        var lines = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            if (IsPicture(line.Trim()))
            {
                EndParagraph(lines, paragraphs);
                if (paragraphs.Count > 0)
                    yield return string.Join("\n\n", paragraphs);
                paragraphs.Clear();
                yield return line.Trim();
            }
            else if (line.Trim(' ', '\t').Length == 0)
            {
                EndParagraph(lines, paragraphs);
            }
            else
            {
                lines.Add(line);
            }
        }

        EndParagraph(lines, paragraphs);
        if (paragraphs.Count > 0)
            yield return string.Join("\n\n", paragraphs);
    }

    // The lines gathered so far as a paragraph, keeping its own indentation (it can make a paragraph a nested list's);
    // a paragraph that is only the silence marker is left out.
    private static void EndParagraph(List<string> lines, List<string> paragraphs)
    {
        if (lines.Count == 0)
            return;

        var paragraph = string.Join("\n", lines).TrimEnd();
        lines.Clear();
        if (!IsSilence(paragraph))
            paragraphs.Add(paragraph);
    }

    /// <summary>The text a <c>send_message</c> call carries, from its arguments.</summary>
    public static string? ReadSendMessageText(string? arguments)
        => ReadStringArgument(arguments, "message") ?? ReadStringArgument(arguments, "text");

    /// <summary>
    /// What a message reads as in My Lumi's bubbles, or null for what stays out of them: the session's
    /// working (tool calls, words written alongside them, reasoning), a silence, and the cues the user
    /// never typed (a wake, an edit, its greeting cue).
    /// </summary>
    public static string? ShownText(global::Lumi.Models.ChatMessage message)
    {
        switch (message.Role)
        {
            case "user":
                return IsUsersOwnMessage(message.Author, message.Content) ? message.Content : null;
            case "assistant":
                return message.IsStreaming || message.IsProgress == true || IsSilence(message.Content)
                    ? null
                    : message.Content;
            case "tool" when message.ToolName == SendMessageTool:
                var text = ReadSendMessageText(message.Content);
                return IsSilence(text) ? null : text;
            default:
                return null;
        }
    }

    /// <summary>
    /// Whether a user-role message in My Lumi is the user's own words: not a cue they never typed (a wake, an edit,
    /// its greeting) nor a message another chat sent Lumi, which its bubbles leave out.
    /// </summary>
    public static bool IsUsersOwnMessage(string? author, string? text)
        => !string.Equals(author, EventAuthor, StringComparison.Ordinal)
           && !global::Lumi.Remote.Protocol.RemoteJobWake.IsJobWake(author, text)
           && global::Lumi.Remote.Protocol.RemoteChatSender.TitleOf(author) is null;

    /// <summary>The emoji a <c>react</c> call carries, from its arguments.</summary>
    public static string? ReadReactionEmoji(string? arguments)
        => ReadStringArgument(arguments, "emoji")?.Trim() is { Length: > 0 and <= 16 } emoji ? emoji : null;

    private static string? ReadStringArgument(string? arguments, string name)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return null;

        try
        {
            using var document = JsonDocument.Parse(arguments);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(name, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
