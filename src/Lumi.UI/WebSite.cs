using Avalonia.Media;

namespace Lumi.UI;

/// <summary>How a web page is named where there is no room for its address: its site, an initial and a colour.</summary>
public static class WebSite
{
    private static readonly Color[] Palette =
    [
        Color.FromRgb(0x6E, 0x8B, 0xFF),
        Color.FromRgb(0x35, 0xC2, 0xA8),
        Color.FromRgb(0xF2, 0xA1, 0x4E),
        Color.FromRgb(0xF2, 0x6D, 0x8B),
        Color.FromRgb(0xA9, 0x7B, 0xFF),
        Color.FromRgb(0x4E, 0xB6, 0xF2),
        Color.FromRgb(0x5F, 0xCB, 0x7A),
        Color.FromRgb(0xFF, 0x8A, 0x5C),
    ];

    /// <summary>"learn.microsoft.com", or the address itself when it is none.</summary>
    public static string DomainOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host.Replace("www.", "") : url;

    public static string InitialOf(string domain, string title)
    {
        foreach (var ch in !string.IsNullOrWhiteSpace(domain) ? domain : title)
        {
            if (char.IsLetterOrDigit(ch))
                return char.ToUpperInvariant(ch).ToString();
        }

        return "?";
    }

    /// <summary>The same colour for a site everywhere and always.</summary>
    public static IBrush AccentOf(string domain)
    {
        // FNV-1a, which unlike GetHashCode doesn't change with the process.
        uint hash = 2166136261;
        foreach (var ch in domain)
        {
            hash ^= ch;
            hash *= 16777619;
        }

        return new SolidColorBrush(Palette[(int)(hash % (uint)Palette.Length)]);
    }

    /// <summary>The first two distinct sites, and how many more there are: "rtings.com, lg.com +5".</summary>
    public static string? Summarize(IEnumerable<string> domains)
    {
        var distinct = domains.Where(static domain => !string.IsNullOrWhiteSpace(domain))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinct.Count == 0)
            return null;

        var shown = string.Join(", ", distinct.Take(2));
        return distinct.Count > 2 ? $"{shown} +{distinct.Count - 2}" : shown;
    }
}
