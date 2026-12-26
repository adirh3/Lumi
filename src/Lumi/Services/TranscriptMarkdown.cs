using System;
using System.Buffers;
using System.Text.RegularExpressions;
using StrataTheme.Controls;

namespace Lumi.Services;

/// <summary>
/// Whether transcript text is drawn as markdown or as plain text (<c>TranscriptTextContent</c>). Shared with what
/// estimates the text's height before it is drawn, since the two lay blank lines and lists out differently.
/// </summary>
internal static class TranscriptMarkdown
{
    // Text without any of these has no markdown in it; lists ("- ", "1. "), rules ("---") and formulas ("$x$", "\(x\)")
    // need theirs too.
    private static readonly SearchValues<char> Markers = SearchValues.Create("`#*_[|>~-0123456789$\\");

    private static readonly Regex BlockPattern = new(
        @"(^|\n)\s{0,3}(#{1,6}\s+|[-*+]\s+|\d+\.\s+|>(?=[^\r\n])|```|~~~)",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex InlinePattern = new(
        @"(\[[^\]\r\n]+\]\([^)\r\n]+\)|`[^`\r\n]+`|\*\*[^*\r\n]+\*\*|__[^_\r\n]+__)",
        RegexOptions.Compiled);

    private static readonly Regex TablePattern = new(
        @"^\s*\|?.+\|.+\n\s*\|?\s*:?-{3,}",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex RulePattern = new(
        @"(^|\n)\s{0,3}([-*_])(?:\s*\2){2,}\s*(\n|$)",
        RegexOptions.Compiled | RegexOptions.Multiline);

    public static bool ShouldRender(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        if (!text.AsSpan().ContainsAny(Markers))
            return false;

        return BlockPattern.IsMatch(text)
            || InlinePattern.IsMatch(text)
            || TablePattern.IsMatch(text)
            || RulePattern.IsMatch(text)
            || MathDelimiterParser.ContainsMath(text);
    }
}
