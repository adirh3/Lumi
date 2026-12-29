using System.Text.RegularExpressions;

namespace Lumi.Remote.Protocol;

/// <summary>
/// How a quote from an answer reads on one line, alike on the PC and the phone: words the user selected as they read
/// them, a whole answer as its opening with the markdown markers taken out.
/// </summary>
public static partial class QuotePreview
{
    /// <summary>How long a reply's quote shows, in the composer and above the message sent with it.</summary>
    public const int ReplyLength = 280;

    /// <summary>How long a comment's excerpt shows.</summary>
    public const int CommentLength = 160;

    private const int WordBoundaryLookback = 40;

    public static bool IsRenderingArtifact(char ch) => ch is '\u2005' or '\uFFFC' or '\r';

    public static string Normalize(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        var builder = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
            if (!IsRenderingArtifact(ch))
                builder.Append(ch);
        return Truncate(builder.ToString().Trim(), maxLength);
    }

    /// <summary>
    /// <paramref name="quote"/> on one line, at most <paramref name="maxLength"/> characters. A selection is already
    /// rendered text; a whole answer's quote is raw markdown.
    /// </summary>
    public static string Build(string? quote, bool isSelection, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(quote))
            return "";

        var text = isSelection ? quote : StripMarkdown(quote);
        return Truncate(Whitespace().Replace(text, " ").Trim(), maxLength);
    }

    /// <summary>Removes markdown markers (fences, links, list/heading prefixes, emphasis) for plain previews.</summary>
    public static string StripMarkdown(string markdown)
    {
        var text = CodeFence().Replace(markdown, "");
        text = Image().Replace(text, "$1");
        text = Link().Replace(text, "$1");
        text = LinePrefix().Replace(text, "");
        return EmphasisMarker().Replace(text, "");
    }

    /// <summary>Cuts <paramref name="text"/> to <paramref name="maxLength"/> on a word boundary, ending with an ellipsis.</summary>
    public static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return text;

        var limit = Math.Max(1, maxLength - 1);
        var lookback = Math.Min(WordBoundaryLookback, limit);
        var boundary = text.LastIndexOfAny([' ', '\n', '\t'], limit - 1, lookback);
        var cut = boundary > 0 ? boundary : limit;
        return text[..cut].TrimEnd() + "…";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^[ \t]*(```|~~~).*$", RegexOptions.Multiline)]
    private static partial Regex CodeFence();

    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Image();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"^[ \t]*(#{1,6}[ \t]+|>[ \t]?|[-*+][ \t]+(\[[ xX]\][ \t]+)?|\d+[.)][ \t]+)", RegexOptions.Multiline)]
    private static partial Regex LinePrefix();

    [GeneratedRegex(@"\*\*|__|~~|`")]
    private static partial Regex EmphasisMarker();
}
