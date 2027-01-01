using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Lumi.Models;

namespace Lumi.Services.Appearance;

/// <summary>
/// The material behind Lumi's windows. "auto" is the translucent blur each platform does best
/// (acrylic on Windows, vibrancy on macOS); Windows 11 can use Mica instead; "solid" turns the
/// see-through off for an opaque, calmer window.
/// </summary>
public static class WindowMaterials
{
    private static readonly ConditionalWeakTable<Window, IDisposable> SolidBackgrounds = new();

    /// <summary>The materials this platform can show, in picker order. Mica needs Windows 11.</summary>
    public static IReadOnlyList<string> Available { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        ? [UserSettings.WindowMaterialAuto, UserSettings.WindowMaterialMica, UserSettings.WindowMaterialSolid]
        : [UserSettings.WindowMaterialAuto, UserSettings.WindowMaterialSolid];

    public static string Normalize(string? id)
        => Available.FirstOrDefault(material => string.Equals(material, id, StringComparison.OrdinalIgnoreCase))
           ?? UserSettings.WindowMaterialAuto;

    public static IReadOnlyList<WindowTransparencyLevel> HintFor(string? id)
        => HintFor(id, OperatingSystem.IsMacOS());

    internal static IReadOnlyList<WindowTransparencyLevel> HintFor(string? id, bool isMacOS) => Normalize(id) switch
    {
        UserSettings.WindowMaterialSolid => [WindowTransparencyLevel.None],
        UserSettings.WindowMaterialMica =>
            [WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur],
        // Avalonia's macOS backend maps AcrylicBlur, not Blur, to NSVisualEffectView.
        _ when isMacOS => [WindowTransparencyLevel.AcrylicBlur],
        _ => [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Mica, WindowTransparencyLevel.Blur],
    };

    internal static double FallbackOpacityFor(WindowTransparencyLevel level, bool isMacOS)
    {
        if (level == WindowTransparencyLevel.None)
            return 0.88;
        if (level == WindowTransparencyLevel.Mica || isMacOS && level == WindowTransparencyLevel.AcrylicBlur)
            return 0.62;
        return 0.8;
    }

    /// <summary>
    /// Shows <paramref name="id"/> on <paramref name="window"/>. A solid window paints the theme's
    /// background itself, so nothing shows through where its islands are translucent.
    /// </summary>
    public static void Apply(Window window, string? id)
    {
        ArgumentNullException.ThrowIfNull(window);

        var solid = Normalize(id) == UserSettings.WindowMaterialSolid;
        var hints = HintFor(id);
        // The native macOS backend resets an already active hint to None if it is submitted again.
        if (!window.TransparencyLevelHint.SequenceEqual(hints))
            window.TransparencyLevelHint = hints;
        if (OperatingSystem.IsMacOS())
            MacFullScreenGlass.Apply(window, isEnabled: !solid);

        if (solid)
        {
            if (!SolidBackgrounds.TryGetValue(window, out _))
                SolidBackgrounds.Add(window, window.Bind(Window.BackgroundProperty, window.GetResourceObservable("Brush.Background")));
            return;
        }

        if (SolidBackgrounds.TryGetValue(window, out var binding))
        {
            binding.Dispose();
            SolidBackgrounds.Remove(window);
        }
        window.Background = Brushes.Transparent;
    }

    /// <summary>
    /// Whether Lumi may read the user's wallpaper for its full-screen glass on macOS. The system asks the
    /// user before an app opens files in these places, and going full screen must never bring that up.
    /// </summary>
    internal static bool CanReadWallpaper(string path, string home)
    {
        string[] asksFirst =
        [
            $"{home}/Desktop/", $"{home}/Documents/", $"{home}/Downloads/", $"{home}/Library/Containers/",
            $"{home}/Library/Group Containers/", $"{home}/Library/Mobile Documents/",
            $"{home}/Library/CloudStorage/", "/Volumes/",
        ];
        return !path.Contains(".photoslibrary/", StringComparison.OrdinalIgnoreCase)
               && !asksFirst.Any(place => path.StartsWith(place, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether macOS's default wallpaper is the user's on every display and Space, by macOS's own settings
    /// as XML. Their format isn't documented, so anything unexpected counts as no.
    /// </summary>
    internal static bool IsDefaultWallpaper(string? settings)
    {
        if (settings is null)
            return false;

        using var reader = XmlReader.Create(new StringReader(settings),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreWhitespace = true });
        var providers = XDocument.Load(reader).Descendants("key")
            .Where(key => key.Value == "Provider" && !key.Ancestors().Any(IsScreenSaver))
            .Select(key => (key.NextNode as XElement)?.Value)
            .ToList();
        return providers.Count > 0 && providers.All(provider => provider == "default");

        static bool IsScreenSaver(XElement value) => (value.PreviousNode as XElement)?.Value == "Idle";
    }
}
