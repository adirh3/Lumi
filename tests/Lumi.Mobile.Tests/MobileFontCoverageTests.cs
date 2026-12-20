using Avalonia.Media;
using Avalonia.Platform;
using SkiaSharp;
using Xunit;

namespace Lumi.Mobile.Tests;

[Collection("Headless mobile UI")]
public sealed class MobileFontCoverageTests
{
    [Fact]
    public async Task TheAppTypefaceIsTheBundledInter4()
    {
        using var session = HeadlessMobileSession.Start();
        Exception? failure = null;

        await session.Dispatch(() =>
        {
            try
            {
                // The desktop asks for Segoe UI Variable, which may not ship outside Windows; the phone
                // bundles Inter 4 in the weights the app draws (Normal, SemiBold, Bold).
                Assert.True(Avalonia.Controls.ResourceNodeExtensions.TryFindResource(
                    Avalonia.Application.Current!, "Font.Family", out var resource));
                var family = Assert.IsType<Avalonia.Media.FontFamily>(resource);
                Assert.Equal("Inter", family.Name);
                foreach (var (file, weight) in new[]
                         {
                             ("Inter-Regular.ttf", 400), ("Inter-SemiBold.ttf", 600), ("Inter-Bold.ttf", 700)
                         })
                {
                    using var stream = AssetLoader.Open(new Uri($"avares://Lumi.Mobile/Assets/Fonts/{file}"));
                    using var typeface = SKTypeface.FromStream(stream, 0);
                    Assert.NotNull(typeface);
                    // The SemiBold file names itself "Inter SemiBold" for old menus; its typographic family,
                    // which the app resolves by (below), is Inter.
                    Assert.StartsWith("Inter", typeface.FamilyName);
                    Assert.Equal(weight, typeface.FontWeight);
                    // Inter 4 is drawn on a 2048-unit em; the theme's own Inter 3 on 2816.
                    Assert.Equal(2048, typeface.UnitsPerEm);
                    foreach (var character in "AaZz09·—…’“”éüñ→←€")
                        Assert.NotEqual(0, typeface.GetGlyph(character));
                }

                // Each weight the app draws resolves to its own bundled face: never a fallback, the theme's
                // Inter 3 or a weight synthesised from Regular. Medium resolves to Regular, as Segoe UI's
                // missing Medium does on the desktop.
                foreach (var (requested, drawn) in new[]
                         {
                             (Avalonia.Media.FontWeight.Normal, Avalonia.Media.FontWeight.Normal),
                             (Avalonia.Media.FontWeight.Medium, Avalonia.Media.FontWeight.Normal),
                             (Avalonia.Media.FontWeight.SemiBold, Avalonia.Media.FontWeight.SemiBold),
                             (Avalonia.Media.FontWeight.Bold, Avalonia.Media.FontWeight.Bold)
                         })
                {
                    Assert.True(Avalonia.Media.FontManager.Current.TryGetGlyphTypeface(
                        new Avalonia.Media.Typeface(family, Avalonia.Media.FontStyle.Normal, requested), out var face));
                    Assert.StartsWith("Inter", face.FamilyName);
                    Assert.Equal(drawn, face.Weight);
                    Assert.Equal(2048, face.Metrics.DesignEmHeight);
                    Assert.Equal(Avalonia.Media.FontSimulations.None, face.FontSimulations);
                }

                // On the phone the root is the theme's view, not a styled window: text that no style
                // names (the conversation's selectable text) inherits the theme's family, which is
                // the bundled Inter 4 too rather than the theme's own Inter 3.
                Assert.True(Avalonia.Controls.ResourceNodeExtensions.TryFindResource(
                    Avalonia.Application.Current!, "ContentControlThemeFontFamily", out var rootFamily));
                Assert.Equal(family, Assert.IsType<Avalonia.Media.FontFamily>(rootFamily));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, CancellationToken.None);

        if (failure is not null)
            throw failure;
    }

    [Fact]
    public async Task BundledHebrewFallbackContainsTheHebrewAlphabet()
    {
        using var session = HeadlessMobileSession.Start();
        Exception? failure = null;

        await session.Dispatch(() =>
        {
            try
            {
                using var stream = AssetLoader.Open(
                    new Uri("avares://Lumi.Mobile/Assets/Fonts/NotoSansHebrew-Regular.ttf"));
                using var typeface = SKTypeface.FromStream(stream, 0);

                Assert.NotNull(typeface);
                Assert.Equal(400, typeface.FontWeight);
                foreach (var character in "אבגדהוזחטיכלמנסעפצקרשת")
                    Assert.NotEqual(0, typeface.GetGlyph(character));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, CancellationToken.None);

        if (failure is not null)
            throw failure;
    }

    [Fact]
    public async Task BrowserChineseFallbackContainsSimplifiedChineseAndPunctuation()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(() =>
        {
            using var stream = File.OpenRead(Path.Combine(
                AppContext.BaseDirectory, "BrowserFonts", "NotoSansSC-Regular.otf"));
            using var typeface = SKTypeface.FromStream(stream, 0);

            Assert.NotNull(typeface);
            Assert.Equal(400, typeface.FontWeight);
            foreach (var character in "简体中文设置聊天智能体技能连接器项目权限隐私记忆，。！？")
                Assert.NotEqual(0, typeface.GetGlyph(character));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BrowserScriptFontsContainTheirNativeNamesAndCommonUiText()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(() =>
        {
            foreach (var (file, family, sample) in new[]
            {
                ("NotoSansJP-Regular.otf", "Noto Sans JP", "日本語設定こんにちはチャットプロジェクトコピー。"),
                ("NotoSansKR-Regular.otf", "Noto Sans KR", "한국어설정안녕하세요채팅프로젝트복사"),
                ("NotoSansArabic.ttf", "Noto Sans Arabic", "العربيةالإعداداتمحادثةمشروعنسخ"),
                ("NotoSansMath-Regular.ttf", "Noto Sans Math", "∑∫√ℝ∀∃∂∇∞≤≥≈⟨⟩⇒⇔⊕⊗")
            })
            {
                using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "BrowserFonts", file));
                using var typeface = SKTypeface.FromStream(stream, 0);
                Assert.NotNull(typeface);
                Assert.Equal(family, typeface.FamilyName);
                foreach (var character in sample)
                    Assert.NotEqual(0, typeface.GetGlyph(character));
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BrowserOnlyScriptFontsAreNotBundledInNativeMobile()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(() =>
        {
            foreach (var file in new[]
            {
                "NotoSansSC-Regular.otf", "NotoSansJP-Regular.otf",
                "NotoSansKR-Regular.otf", "NotoSansArabic.ttf",
                "NotoSansMath-Regular.ttf"
            })
                Assert.False(AssetLoader.Exists(new Uri("avares://Lumi.Mobile/Assets/Fonts/" + file)), file);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BrowserScriptFontCollectionLoadsMatchingScriptFontOnDemand()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var requested = new List<string>();
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collection = new Lumi.Mobile.Browser.BrowserScriptFontCollection(
                path =>
                {
                    requested.Add(path);
                    var file = Path.Combine(AppContext.BaseDirectory, "BrowserFonts", Path.GetFileName(path));
                    return Task.FromResult<byte[]?>(File.ReadAllBytes(file));
                },
                action =>
                {
                    action();
                    loaded.TrySetResult();
                });

            Assert.Equal("Noto Sans Arabic", Lumi.Mobile.Browser.BrowserScriptFontCollection.FamilyForCodepoint('ع'));
            Assert.Equal("Noto Sans JP", Lumi.Mobile.Browser.BrowserScriptFontCollection.FamilyForCodepoint('あ'));
            Assert.Equal("Noto Sans KR", Lumi.Mobile.Browser.BrowserScriptFontCollection.FamilyForCodepoint('한'));
            Assert.Equal("Noto Sans SC", Lumi.Mobile.Browser.BrowserScriptFontCollection.FamilyForCodepoint('中'));
            Assert.Equal("Noto Sans Math", Lumi.Mobile.Browser.BrowserScriptFontCollection.FamilyForCodepoint('∑'));
            Assert.Equal("Noto Sans Math", Lumi.Mobile.Browser.BrowserScriptFontCollection.FamilyForCodepoint(0x1D400));
            Assert.Null(Lumi.Mobile.Browser.BrowserScriptFontCollection.FamilyForCodepoint('A'));

            Assert.False(collection.TryMatchCharacter('ع', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out _));
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(["fonts/scripts/NotoSansArabic.ttf"], requested);

            Assert.True(collection.TryMatchCharacter('ع', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out var match));
            Assert.Equal("Noto Sans Arabic", match.FontFamily.Name);

            var mathLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var mathRequested = new List<string>();
            var mathCollection = new Lumi.Mobile.Browser.BrowserScriptFontCollection(
                path =>
                {
                    mathRequested.Add(path);
                    var file = Path.Combine(AppContext.BaseDirectory, "BrowserFonts", Path.GetFileName(path));
                    return Task.FromResult<byte[]?>(File.ReadAllBytes(file));
                },
                action =>
                {
                    action();
                    mathLoaded.TrySetResult();
                });

            Assert.False(mathCollection.TryMatchCharacter('∑', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out _));
            await mathLoaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(["fonts/scripts/NotoSansMath-Regular.ttf"], mathRequested);
            Assert.True(mathCollection.TryMatchCharacter('∑', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out var mathMatch));
            Assert.Equal("Noto Sans Math", mathMatch.FontFamily.Name);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BrowserScriptFallbacksGateDownloadsByUnicodeRangeAndRespectRetryBackoff()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var enFallbacks = Lumi.Mobile.Browser.BrowserScriptFontCollection.CreateFontFallbacks("en");
            var lazyFallbacks = enFallbacks
                .Where(f => f.FontFamily.Key?.Source.AbsoluteUri == "fonts:LumiScripts")
                .ToArray();

            // Emoji, Latin, Hebrew, and UI symbols must NEVER match any lazy script fallback.
            foreach (var codepoint in new[] { 'A', 'א', 0x1F44B, '✦', '◉', '─' })
                Assert.DoesNotContain(lazyFallbacks, f => f.UnicodeRange.IsInRange(codepoint));

            // Each script codepoint matches strictly ONE lazy family (never triggering all CJK fonts at once).
            Assert.Equal("Noto Sans Arabic", Assert.Single(lazyFallbacks, f => f.UnicodeRange.IsInRange('ع')).FontFamily.Name);
            Assert.Equal("Noto Sans JP", Assert.Single(lazyFallbacks, f => f.UnicodeRange.IsInRange('あ')).FontFamily.Name);
            Assert.Equal("Noto Sans KR", Assert.Single(lazyFallbacks, f => f.UnicodeRange.IsInRange('한')).FontFamily.Name);
            Assert.Equal("Noto Sans SC", Assert.Single(lazyFallbacks, f => f.UnicodeRange.IsInRange('中')).FontFamily.Name);
            Assert.Equal("Noto Sans Math", Assert.Single(lazyFallbacks, f => f.UnicodeRange.IsInRange('∑')).FontFamily.Name);
            Assert.Equal("Noto Sans Math", Assert.Single(lazyFallbacks, f => f.UnicodeRange.IsInRange('ℝ')).FontFamily.Name);
            Assert.Equal("Noto Sans Math", Assert.Single(lazyFallbacks, f => f.UnicodeRange.IsInRange(0x1D400)).FontFamily.Name);

            var jaFallbacks = Lumi.Mobile.Browser.BrowserScriptFontCollection.CreateFontFallbacks("ja")
                .Where(f => f.FontFamily.Key?.Source.AbsoluteUri == "fonts:LumiScripts")
                .ToArray();
            Assert.Equal("Noto Sans JP", Assert.Single(jaFallbacks, f => f.UnicodeRange.IsInRange('中')).FontFamily.Name);

            // Failed fetches back off instead of retrying every frame, and ResetRetryCooldowns allows immediate retry.
            long now = 1_000;
            var attempts = 0;
            var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collection = new Lumi.Mobile.Browser.BrowserScriptFontCollection(
                _ =>
                {
                    attempts++;
                    firstDone.TrySetResult();
                    return Task.FromResult<byte[]?>(null);
                },
                action => action(),
                () => now);

            Assert.False(collection.TryGetGlyphTypeface("Noto Sans Arabic", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out _));
            await firstDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(20);
            Assert.Equal(1, attempts);

            // Still inside the 5s cooldown -> must not re-fetch.
            now += 1_000;
            Assert.False(collection.TryGetGlyphTypeface("Noto Sans Arabic", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out _));
            Assert.Equal(1, attempts);

            // Network returns -> cooldown resets -> retries immediately.
            collection.ResetRetryCooldowns();
            Assert.False(collection.TryGetGlyphTypeface("Noto Sans Arabic", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out _));
            Assert.Equal(2, attempts);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BrowserScriptFontInvalidationClearsTextBlockRunCache()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(() =>
        {
            var textBlock = new Avalonia.Controls.TextBlock
            {
                Text = "مرحبا بالعالم",
                FontSize = 16
            };
            textBlock.Measure(new Avalonia.Size(300, 100));
            var before = textBlock.TextLayout;
            Assert.NotNull(before);

            Lumi.Mobile.Browser.BrowserScriptFontCollection.InvalidateTextLayout(textBlock);
            textBlock.Measure(new Avalonia.Size(300, 100));
            var after = textBlock.TextLayout;
            Assert.NotNull(after);
            Assert.NotSame(before, after);

            var math = new StrataTheme.Controls.StrataMath
            {
                Latex = @"\sum_{i=1}^n \sqrt{\sigma_i^2}",
                DisplayMode = true
            };
            var page = new Avalonia.Controls.Border { Child = math };
            page.Measure(new Avalonia.Size(300, 100));
            Assert.True(math.IsMeasureValid);
            Lumi.Mobile.Browser.BrowserScriptFontCollection.InvalidateTextLayout(page);
            Assert.False(math.IsMeasureValid);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BundledEmojiFallbackContainsRepresentativeEmojiSequences()
    {
        using var session = HeadlessMobileSession.Start();
        Exception? failure = null;

        await session.Dispatch(() =>
        {
            try
            {
                using var stream = AssetLoader.Open(
                    new Uri("avares://Lumi.Mobile/Assets/Fonts/NotoColorEmoji-Regular.ttf"));
                using var typeface = SKTypeface.FromStream(stream, 0);

                Assert.NotNull(typeface);
                Assert.Equal(400, typeface.FontWeight);
                foreach (var codepoint in new[]
                         {
                             0x1F44B, // Waving hand
                             0x1F600, // Grinning face
                             0x2764,  // Heart
                             0x2600,  // Sun
                             0x1F3FB, // Skin tone modifier
                             0x1F1FA, // Regional indicator U
                             0x1F1F8, // Regional indicator S
                             0x200D,  // Zero-width joiner
                             0x20E3   // Combining enclosing keycap
                         })
                {
                    Assert.NotEqual(0, typeface.GetGlyph(codepoint));
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, CancellationToken.None);

        if (failure is not null)
            throw failure;
    }
}
