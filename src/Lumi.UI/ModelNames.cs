using System.Text.RegularExpressions;

namespace Lumi.UI;

/// <summary>What to call a model that no list names, such as the one behind an answer from last year.</summary>
public static partial class ModelNames
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = "Claude", ["opus"] = "Opus", ["sonnet"] = "Sonnet", ["haiku"] = "Haiku",
        ["gpt"] = "GPT", ["gemini"] = "Gemini", ["o1"] = "o1", ["o3"] = "o3", ["o4"] = "o4",
        ["codex"] = "Codex", ["mini"] = "Mini", ["max"] = "Max",
        ["pro"] = "Pro", ["preview"] = "Preview", ["turbo"] = "Turbo",
    };

    /// <summary>"claude-opus-4.6-1m" is "Claude Opus 4.6 1M".</summary>
    public static string FromId(string id) =>
        string.Join(' ', id.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(static part =>
            Known.TryGetValue(part, out var name) ? name
            : ContextWindow().IsMatch(part) ? part.ToUpperInvariant()
            : char.ToUpperInvariant(part[0]) + part[1..]));

    [GeneratedRegex(@"^\d+m$", RegexOptions.IgnoreCase)]
    private static partial Regex ContextWindow();
}
