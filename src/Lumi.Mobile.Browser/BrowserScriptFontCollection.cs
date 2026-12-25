using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Threading;
using Avalonia.VisualTree;
using StrataTheme.Controls;

namespace Lumi.Mobile.Browser;

/// <summary>
/// Loads large non-Latin and mathematical browser fallback fonts (CJK, Arabic, Math) on demand instead of
/// embedding ~18.5 MB of font data inside <c>Lumi.Mobile.Browser.wasm</c> on every cold launch.
/// </summary>
internal sealed class BrowserScriptFontCollection : FontCollectionBase
{
    public static readonly Uri CollectionKey = new("fonts:LumiScripts", UriKind.Absolute);

    private const string ArabicRanges = "U+0600-06FF, U+0750-077F, U+08A0-08FF, U+FB50-FDFF, U+FE70-FEFF";
    private const string KanaRanges = "U+3040-30FF, U+31F0-31FF, U+FF66-FF9F";
    private const string HangulRanges = "U+1100-11FF, U+3130-318F, U+A960-A97F, U+AC00-D7FF";
    private const string HanRanges = "U+2E80-303F, U+3400-4DBF, U+4E00-9FFF, U+F900-FAFF, U+FF00-FF65, U+20000-2FA1F";
    private const string MathRanges = "U+20D0-20FF, U+2100-214F, U+2190-21FF, U+2200-22FF, U+2300-23FF, U+27C0-27FF, U+2900-2AFF, U+1D400-1D7FF";

    private static readonly long[] RetryBackoffMs = [5_000, 15_000, 60_000];

    private static readonly IReadOnlyDictionary<string, string> FamilyToAsset =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Noto Sans Arabic"] = "fonts/scripts/NotoSansArabic.ttf",
            ["Noto Sans SC"] = "fonts/scripts/NotoSansSC-Regular.otf",
            ["Noto Sans JP"] = "fonts/scripts/NotoSansJP-Regular.otf",
            ["Noto Sans KR"] = "fonts/scripts/NotoSansKR-Regular.otf",
            ["Noto Sans Math"] = "fonts/scripts/NotoSansMath-Regular.ttf",
        };

    private readonly Func<string, Task<byte[]?>> _fetchAsset;
    private readonly Action<Action> _dispatchToUi;
    private readonly Func<long> _clockMs;
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (int Failures, long NextRetryMs)> _retries = new(StringComparer.OrdinalIgnoreCase);

    public BrowserScriptFontCollection(
        Func<string, Task<byte[]?>> fetchAsset,
        Action<Action>? dispatchToUi = null,
        Func<long>? clockMs = null)
    {
        _fetchAsset = fetchAsset;
        _dispatchToUi = dispatchToUi ?? (action => Dispatcher.UIThread.Post(action, DispatcherPriority.Render));
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    public override Uri Key => CollectionKey;

    /// <summary>
    /// Builds the browser fallback chain with script-specific <see cref="UnicodeRange"/> filters so
    /// bundled Latin/Hebrew/Emoji glyphs and UI symbols never trigger lazy script font downloads,
    /// and a Han ideograph only downloads the active language's preferred CJK family.
    /// </summary>
    public static FontFallback[] CreateFontFallbacks(string? language)
    {
        var fallbacks = new List<FontFallback>
        {
            new() { FontFamily = new FontFamily("avares://Lumi.Mobile/Assets/Fonts#Noto Sans Hebrew") },
            new() { FontFamily = new FontFamily("avares://Lumi.Mobile/Assets/Fonts#Noto Color Emoji") },
            new()
            {
                FontFamily = new FontFamily("fonts:LumiScripts#Noto Sans Arabic"),
                UnicodeRange = UnicodeRange.Parse(ArabicRanges)
            },
            new()
            {
                FontFamily = new FontFamily("fonts:LumiScripts#Noto Sans JP"),
                UnicodeRange = UnicodeRange.Parse(language == "ja" ? $"{KanaRanges}, {HanRanges}" : KanaRanges)
            },
            new()
            {
                FontFamily = new FontFamily("fonts:LumiScripts#Noto Sans KR"),
                UnicodeRange = UnicodeRange.Parse(language == "ko" ? $"{HangulRanges}, {HanRanges}" : HangulRanges)
            },
            new()
            {
                FontFamily = new FontFamily("fonts:LumiScripts#Noto Sans Math"),
                UnicodeRange = UnicodeRange.Parse(MathRanges)
            }
        };

        if (language is not ("ja" or "ko"))
        {
            fallbacks.Add(new FontFallback
            {
                FontFamily = new FontFamily("fonts:LumiScripts#Noto Sans SC"),
                UnicodeRange = UnicodeRange.Parse(HanRanges)
            });
        }

        return fallbacks.ToArray();
    }

    public static string? PreferredFamilyForLanguage(string? language) => language switch
    {
        "ar" => "Noto Sans Arabic",
        "ja" => "Noto Sans JP",
        "ko" => "Noto Sans KR",
        "zh-Hans" => "Noto Sans SC",
        _ => null
    };

    public static string? FamilyForCodepoint(int codepoint, string? language = null)
    {
        if (codepoint is (>= 0x0600 and <= 0x06FF)
            or (>= 0x0750 and <= 0x077F)
            or (>= 0x08A0 and <= 0x08FF)
            or (>= 0xFB50 and <= 0xFDFF)
            or (>= 0xFE70 and <= 0xFEFF))
        {
            return "Noto Sans Arabic";
        }

        if (codepoint is (>= 0x1100 and <= 0x11FF)
            or (>= 0x3130 and <= 0x318F)
            or (>= 0xA960 and <= 0xA97F)
            or (>= 0xAC00 and <= 0xD7FF))
        {
            return "Noto Sans KR";
        }

        if (codepoint is (>= 0x3040 and <= 0x30FF)
            or (>= 0x31F0 and <= 0x31FF)
            or (>= 0xFF66 and <= 0xFF9F))
        {
            return "Noto Sans JP";
        }

        if (codepoint is (>= 0x2E80 and <= 0x303F)
            or (>= 0x3400 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0x9FFF)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFF00 and <= 0xFF65)
            or (>= 0x20000 and <= 0x2FA1F))
        {
            return language switch
            {
                "ja" => "Noto Sans JP",
                "ko" => "Noto Sans KR",
                _ => "Noto Sans SC"
            };
        }

        if (codepoint is (>= 0x20D0 and <= 0x20FF)
            or (>= 0x2100 and <= 0x214F)
            or (>= 0x2190 and <= 0x21FF)
            or (>= 0x2200 and <= 0x22FF)
            or (>= 0x2300 and <= 0x23FF)
            or (>= 0x27C0 and <= 0x27FF)
            or (>= 0x2900 and <= 0x2AFF)
            or (>= 0x1D400 and <= 0x1D7FF))
        {
            return "Noto Sans Math";
        }

        return null;
    }

    public void EnsureLoadedForLanguage(string? language)
    {
        if (PreferredFamilyForLanguage(language) is { } family)
        {
            _retries.TryRemove(family, out _);
            RequestFamily(family);
        }
    }

    public void ResetRetryCooldowns() => _retries.Clear();

    public override bool TryGetGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
    {
        if (base.TryGetGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface))
            return true;

        RequestFamily(familyName);
        return false;
    }

    public override bool TryMatchCharacter(
        int codepoint,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        string? familyName,
        CultureInfo? culture,
        out Typeface match)
    {
        if (base.TryMatchCharacter(codepoint, style, weight, stretch, familyName, culture, out match))
            return true;

        var requested = familyName is not null && FamilyToAsset.ContainsKey(familyName)
            ? familyName
            : FamilyForCodepoint(codepoint, culture?.Name);
        if (requested is not null)
            RequestFamily(requested);
        return false;
    }

    internal void RequestFamily(string familyName)
    {
        if (_loaded.ContainsKey(familyName)
            || !FamilyToAsset.TryGetValue(familyName, out var assetPath))
        {
            return;
        }

        if (_retries.TryGetValue(familyName, out var retry) && _clockMs() < retry.NextRetryMs)
            return;

        if (!_inFlight.TryAdd(familyName, 0))
            return;

        _ = LoadAsync(familyName, assetPath);
    }

    private void RecordFailure(string familyName)
    {
        _retries.AddOrUpdate(
            familyName,
            _ => (1, _clockMs() + RetryBackoffMs[0]),
            (_, prev) =>
            {
                var failures = prev.Failures + 1;
                var delay = RetryBackoffMs[Math.Min(failures - 1, RetryBackoffMs.Length - 1)];
                return (failures, _clockMs() + delay);
            });
    }

    private async Task LoadAsync(string familyName, string assetPath)
    {
        try
        {
            var bytes = await _fetchAsset(assetPath).ConfigureAwait(false);
            if (bytes is not { Length: > 0 })
            {
                RecordFailure(familyName);
                _inFlight.TryRemove(familyName, out _);
                return;
            }

            _dispatchToUi(() =>
            {
                try
                {
                    using var stream = new MemoryStream(bytes, writable: false);
                    if (TryAddGlyphTypeface(stream, out _))
                    {
                        _loaded[familyName] = 0;
                        _retries.TryRemove(familyName, out _);
                        if (Application.Current?.ApplicationLifetime is ISingleViewApplicationLifetime { MainView: { } root })
                            InvalidateTextLayout(root);
                    }
                    else
                    {
                        RecordFailure(familyName);
                    }
                }
                catch (Exception ex)
                {
                    RecordFailure(familyName);
                    Console.Error.WriteLine($"[Lumi PWA] Could not register script font {familyName}: {ex.Message}");
                }
                finally
                {
                    _inFlight.TryRemove(familyName, out _);
                }
            });
        }
        catch (Exception ex)
        {
            RecordFailure(familyName);
            _inFlight.TryRemove(familyName, out _);
            Console.Error.WriteLine($"[Lumi PWA] Could not fetch script font {familyName}: {ex.Message}");
        }
    }

    /// <summary>
    /// Forces existing <see cref="TextBlock"/> and <see cref="TextPresenter"/> instances to drop their
    /// cached <c>TextRunCache</c> so glyphs shaped before the font loaded re-shape with the new typeface.
    /// </summary>
    internal static void InvalidateTextLayout(Visual root)
    {
        foreach (var visual in root.GetSelfAndVisualDescendants())
        {
            if (StrataMath.TryInvalidateMathVisual(visual))
                continue;

            if (visual is TextBlock textBlock)
            {
                var spacing = textBlock.LetterSpacing;
                textBlock.SetCurrentValue(TextBlock.LetterSpacingProperty, spacing + 1e-4);
                textBlock.SetCurrentValue(TextBlock.LetterSpacingProperty, spacing);
                textBlock.InvalidateMeasure();
                textBlock.InvalidateVisual();
            }
            else if (visual is TextPresenter presenter)
            {
                var spacing = presenter.LetterSpacing;
                presenter.SetCurrentValue(TextPresenter.LetterSpacingProperty, spacing + 1e-4);
                presenter.SetCurrentValue(TextPresenter.LetterSpacingProperty, spacing);
                presenter.InvalidateMeasure();
                presenter.InvalidateVisual();
            }
        }
        if (root is Layoutable layoutable)
            layoutable.InvalidateMeasure();
        root.InvalidateVisual();
    }
}
