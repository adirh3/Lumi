using System.Collections.Concurrent;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// Caches immutable brushes for chat-tag colors so badges and filter chips wear the exact color
/// configured on the desktop without per-row allocations or UI-thread affinity.
/// </summary>
internal static class ChatTagBrushes
{
    public const string DefaultColor = "#6E8BFF";

    private static readonly Color DefaultParsedColor = Color.Parse(DefaultColor);
    private static readonly ConcurrentDictionary<(string Hex, bool Subtle), IBrush> Cache = new();

    public static IBrush FromHex(string? hex, bool subtle = false)
    {
        var key = string.IsNullOrWhiteSpace(hex) ? DefaultColor : hex.Trim().ToUpperInvariant();
        return Cache.GetOrAdd((key, subtle), static pair =>
        {
            var color = Color.TryParse(pair.Hex, out var parsed) ? parsed : DefaultParsedColor;
            if (pair.Subtle)
                color = Color.FromArgb(0x2E, color.R, color.G, color.B);
            return new ImmutableSolidColorBrush(color);
        });
    }
}
