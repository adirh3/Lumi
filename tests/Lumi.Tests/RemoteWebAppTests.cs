using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lumi.Remote.Protocol;
using Lumi.Services.Remote;
using Xunit;

namespace Lumi.Tests;

public sealed class RemoteWebAppTests
{
    [Fact]
    public void AppShellRequestsTheInstallManifestWithAuthentication()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "BrowserAssets", "index.html"));
        var link = Assert.Single(Regex.Matches(html, @"<link\b[^>]*>", RegexOptions.IgnoreCase)
            .Cast<Match>()
            .Select(match => match.Value),
            tag => Regex.IsMatch(tag, """\brel\s*=\s*["']manifest["']""", RegexOptions.IgnoreCase));

        Assert.Matches("""\bcrossorigin\s*=\s*["']use-credentials["']""", link);
    }

    [Fact]
    public void AndroidInstallerIntentFallsBackToItsOfficialApkDownload()
    {
        var script = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "BrowserAssets", "android-install.js"));

        Assert.Contains("https://github.com/adirh3/Lumi/releases/download/", script);
        Assert.Contains("https://github.com/adirh3/Lumi/releases/latest", script);
        Assert.Contains("S.browser_fallback_url=${encodeURIComponent(apkUrl)};end", script);
    }

    [Fact]
    public void AndroidInstallerDefaultDownloadPointsToOfficialReleases()
    {
        var html = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "BrowserAssets", "android.html"));
        var link = Assert.Single(Regex.Matches(html, @"<a\b[^>]*>", RegexOptions.IgnoreCase)
            .Cast<Match>()
            .Select(match => match.Value),
            tag => Regex.IsMatch(tag, """\bid\s*=\s*["']download-apk["']""", RegexOptions.IgnoreCase));

        Assert.Matches("""\bhref\s*=\s*["']https://github\.com/adirh3/Lumi/releases/latest["']""", link);
    }

    [Fact]
    public void InstalledPwaKeepsItsIdentityAndRequestsExistingWindowFocus()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "BrowserAssets");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(assets, "manifest.webmanifest")));
        Assert.Equal("Lumi", manifest.RootElement.GetProperty("name").GetString());
        Assert.Equal("./", manifest.RootElement.GetProperty("id").GetString());
        Assert.Equal("standalone", manifest.RootElement.GetProperty("display").GetString());
        Assert.Equal("focus-existing",
            manifest.RootElement.GetProperty("launch_handler").GetProperty("client_mode").GetString());
    }

    [Fact]
    public async Task ServiceWorkerScriptsRevalidateWithinTheirDefaultAppScope()
    {
        using var fixture = new WebFixture();
        fixture.Write("service-worker.js", "self.addEventListener('fetch', () => {});");
        fixture.Write("service-worker-assets.js", "self.lumiAssets = [];");

        foreach (var file in new[] { "service-worker.js", "service-worker-assets.js" })
        {
            var response = await fixture.RequestAsync("GET", "/app/" + file);
            Assert.StartsWith("HTTP/1.1 200 OK", response.Headers);
            Assert.Contains("Content-Type: text/javascript; charset=utf-8", response.Headers);
            Assert.Contains("Cache-Control: no-cache", response.Headers);
            Assert.Contains("worker-src 'self'", response.Headers);
            Assert.DoesNotContain("Service-Worker-Allowed:", response.Headers);
        }
    }

    [Theory]
    [InlineData("GET", "/lumi/snapshot", "navigate", "document", true)]
    [InlineData("GET", "/lumi/events", "navigate", "document", true)]
    [InlineData("GET", "/lumi/transcript", "navigate", "document", true)]
    [InlineData("POST", "/lumi/command", "navigate", "document", false)]
    [InlineData("GET", "/lumi/snapshot", "cors", "empty", false)]
    [InlineData("GET", "/lumi/snapshot", "same-origin", "empty", false)]
    [InlineData("GET", "/lumi/snapshot", "navigate", "iframe", false)]
    [InlineData("GET", "/lumi/snapshot", null, null, false)]
    [InlineData("GET", "/app/manifest.webmanifest", "navigate", "document", false)]
    [InlineData("GET", "/unrelated", "navigate", "document", false)]
    public void OnlyTopLevelApiGetNavigationsReturnToThePwa(
        string method, string path, string? mode, string? destination, bool expected)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (mode is not null)
            headers.Add("Sec-Fetch-Mode", mode);
        if (destination is not null)
            headers.Add("Sec-Fetch-Dest", destination);
        var request = new RemoteHttpRequest(method, path, "", headers, "", false);

        Assert.Equal(expected, RemoteWebAppHandler.IsApiDocumentNavigation(request));
    }

    [Fact]
    public async Task HomeScreenIconIsAnOpaquePngAtBothTheDeclaredAndAppleFallbackPaths()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "BrowserAssets");
        var html = File.ReadAllText(Path.Combine(assets, "index.html"));
        var link = Assert.Single(Regex.Matches(html, """<link\b[^>]*rel="apple-touch-icon"[^>]*>"""));
        Assert.Contains("sizes=\"180x180\"", link.Value);
        var href = Regex.Match(link.Value, "href=\"([^\"]+)\"").Groups[1].Value;
        Assert.StartsWith("/app/", href);

        using var fixture = new WebFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "icons"));
        var icon = Path.Combine("icons", "apple-touch-icon.png");
        var bytes = File.ReadAllBytes(Path.Combine(assets, icon));
        using var bitmap = SkiaSharp.SKBitmap.Decode(bytes);
        Assert.NotNull(bitmap);
        Assert.Equal(180, bitmap.Width);
        Assert.Equal(180, bitmap.Height);
        Assert.All(bitmap.Pixels, pixel => Assert.Equal(255, pixel.Alpha));

        File.WriteAllBytes(Path.Combine(fixture.Root, icon), bytes);
        foreach (var path in new[] { href, "/apple-touch-icon.png" })
        {
            Assert.True(RemoteWebAppHandler.IsWebPath(path));
            var response = await fixture.RequestAsync("GET", path);
            Assert.StartsWith("HTTP/1.1 200 OK", response.Headers);
            Assert.Equal("image/png", response.Header("Content-Type"));
            Assert.Equal(bytes, response.Bytes);
        }
    }

    [Fact]
    public void PwaUsesAndroidArtworkAndSeparateMaskableIcons()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "BrowserAssets");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(assets, "manifest.webmanifest")));
        Assert.Equal("./", manifest.RootElement.GetProperty("start_url").GetString());
        Assert.Equal("./", manifest.RootElement.GetProperty("scope").GetString());

        var icons = manifest.RootElement.GetProperty("icons").EnumerateArray().ToArray();
        var normal = icons.Where(icon => icon.GetProperty("purpose").GetString() == "any").ToArray();
        Assert.Equal(2, normal.Length);
        Assert.Contains(normal, icon => icon.GetProperty("sizes").GetString() == "192x192");
        Assert.Contains(normal, icon => icon.GetProperty("sizes").GetString() == "512x512");
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(assets, "android-launcher.png")),
            File.ReadAllBytes(Path.Combine(assets, "icons", "lumi-192.png")));

        var maskable = Assert.Single(icons, icon => icon.GetProperty("purpose").GetString() == "maskable");
        Assert.Equal("./icons/lumi-maskable-512.png", maskable.GetProperty("src").GetString());
        using var bitmap = SkiaSharp.SKBitmap.Decode(Path.Combine(assets, "icons", "lumi-maskable-512.png"));
        Assert.NotNull(bitmap);
        Assert.Equal(512, bitmap.Width);
        Assert.Equal(512, bitmap.Height);
        var foregroundPixels = 0;
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            var pixel = bitmap.GetPixel(x, y);
            Assert.Equal(255, pixel.Alpha);
            if (pixel.Red >= 200 && pixel.Green >= 175 && pixel.Blue >= 225)
            {
                foregroundPixels++;
                var dx = x + 0.5 - bitmap.Width / 2.0;
                var dy = y + 0.5 - bitmap.Height / 2.0;
                Assert.True(dx * dx + dy * dy <= Math.Pow(bitmap.Width * 0.4, 2),
                    "Maskable foreground must remain inside the Android safe-area circle.");
            }
        }
        Assert.True(foregroundPixels > 1000);
    }

    [Fact]
    public void DefaultAssetRootUsesExecutableDirectoryInsteadOfExtractionDirectory()
    {
        var executableDirectory = Path.Combine(Path.GetTempPath(), "installed-lumi");
        var extractionDirectory = Path.Combine(Path.GetTempPath(), "single-file-extraction");
        var executablePath = Path.Combine(executableDirectory, "Lumi.exe");

        Assert.Equal(
            Path.Combine(executableDirectory, "remote-web"),
            RemoteWebAssetProvider.ResolveDefaultRoot(executablePath, extractionDirectory));
    }

    [Fact]
    public async Task AppShellIsServedWithPwaSecurityHeaders()
    {
        using var fixture = new WebFixture();
        fixture.Write("index.html", "<!doctype html><title>Lumi</title>");

        var response = await fixture.RequestAsync("GET", "/app/");

        Assert.StartsWith("HTTP/1.1 200 OK", response.Headers);
        Assert.Contains("Content-Type: text/html; charset=utf-8", response.Headers);
        Assert.Contains("Cache-Control: no-cache", response.Headers);
        Assert.Contains("Content-Security-Policy:", response.Headers);
        // Previews play a downloaded audio or video file from a blob: URL, never from another site.
        Assert.Contains("media-src 'self' blob:;", response.Header("Content-Security-Policy"));
        Assert.Contains("X-Content-Type-Options: nosniff", response.Headers);
        // The app records dictation itself; it never uses the camera or location.
        Assert.Equal("camera=(), microphone=(self), geolocation=(), payment=(), usb=()", response.Header("Permissions-Policy"));
        Assert.Equal(RemoteProtocol.ServerResponseValue, response.Header(RemoteProtocol.ServerResponseHeader));
        Assert.Equal("<!doctype html><title>Lumi</title>", response.Body);
    }

    [Fact]
    public async Task HtmlRendererHasAnOpaqueSandboxWithoutRelaxingTheAppPolicy()
    {
        using var fixture = new WebFixture();
        fixture.Write("index.html", "Lumi");
        fixture.Write("html-preview.html", "Empty renderer");

        var renderer = await fixture.RequestAsync("GET", "/app/html-preview.html");
        var app = await fixture.RequestAsync("GET", "/app/");

        Assert.StartsWith("HTTP/1.1 200 OK", renderer.Headers);
        Assert.Contains("sandbox allow-scripts allow-downloads", renderer.Header("Content-Security-Policy"));
        Assert.DoesNotContain("allow-same-origin", renderer.Header("Content-Security-Policy"));
        Assert.Contains("frame-ancestors 'self'", renderer.Header("Content-Security-Policy"));
        Assert.Contains("script-src 'unsafe-inline'", renderer.Header("Content-Security-Policy"));
        Assert.Equal("SAMEORIGIN", renderer.Header("X-Frame-Options"));
        Assert.Contains("microphone=()", renderer.Header("Permissions-Policy"));
        Assert.Equal("credentialless", renderer.Header("Cross-Origin-Embedder-Policy"));
        Assert.Equal("Empty renderer", renderer.Body);
        Assert.Contains("script-src 'self' 'wasm-unsafe-eval'", app.Header("Content-Security-Policy"));
        Assert.Contains("frame-ancestors 'none'", app.Header("Content-Security-Policy"));
        Assert.Equal("DENY", app.Header("X-Frame-Options"));
    }

    [Fact]
    public async Task VersionedWorkerAssetsAndQualifiedAppShellsAreCrossOriginIsolated()
    {
        using var fixture = new WebFixture();
        var worker = $"render-worker/{new string('a', 64)}";
        string[] sharedWorkers = ["workerFramePresenter.js", "documents/pdf/pdf.worker.min.mjs",
            "documents/office/docx-source-worker.mjs"];
        foreach (var file in new[] { "index.html", "service-worker.js", "render-worker-entry.json",
                     $"{worker}/index.html", $"{worker}/_framework/dotnet.worker.js" }.Concat(sharedWorkers))
            fixture.Write(file, file);

        foreach (var file in new[] { "", "service-worker.js",
                     $"{worker}/index.html", $"{worker}/_framework/dotnet.worker.js" })
        {
            var response = await fixture.RequestAsync("GET", "/app/" + file);
            Assert.StartsWith("HTTP/1.1 200 OK", response.Headers);
            Assert.Contains("Cross-Origin-Resource-Policy: same-origin", response.Headers);
            if (file.StartsWith(worker, StringComparison.Ordinal))
            {
                Assert.Contains("Cross-Origin-Opener-Policy: same-origin", response.Headers);
                Assert.Contains("Cross-Origin-Embedder-Policy: require-corp", response.Headers);
                Assert.Contains("Cache-Control: public, max-age=31536000, immutable", response.Headers);
            }
            else
            {
                Assert.DoesNotContain("Cross-Origin-Opener-Policy:", response.Headers);
                Assert.DoesNotContain("Cross-Origin-Embedder-Policy:", response.Headers);
            }
        }

        foreach (var name in sharedWorkers)
        {
            var script = await fixture.RequestAsync("GET", "/app/" + name);
            Assert.StartsWith("text/javascript", script.Header("Content-Type"));
            Assert.Equal("require-corp", script.Header("Cross-Origin-Embedder-Policy"));
            Assert.Equal("no-cache", script.Header("Cache-Control"));
        }

        foreach (var path in new[] { "/app/", "/app/index.html", "/app/?lumi-signin=1" })
        {
            var android = await fixture.RequestAsync("GET", path,
                new() { ["User-Agent"] = "Mozilla/5.0 (Android 15) Chrome/158.0.0.0 Mobile" });
            Assert.Equal("same-origin", android.Header("Cross-Origin-Opener-Policy"));
            Assert.Equal("require-corp", android.Header("Cross-Origin-Embedder-Policy"));
            Assert.Equal("Accept-Encoding, User-Agent", android.Header("Vary"));
            Assert.Equal("no-cache", android.Header("Cache-Control"));
        }

        // Unfolded phones in "Desktop site" mode and desktop Chromium use the same runtime.
        foreach (var platform in new[] { "X11; Linux x86_64", "Windows NT 10.0; Win64; x64", "Macintosh; Intel Mac OS X 10_15_7" })
        {
            var desktop = await fixture.RequestAsync("GET", "/app/",
                new() { ["User-Agent"] = $"Mozilla/5.0 ({platform}) AppleWebKit/537.36 Chrome/158.0.0.0 Safari/537.36 Edg/158.0.0.0" });
            Assert.Equal("same-origin", desktop.Header("Cross-Origin-Opener-Policy"));
            Assert.Equal("require-corp", desktop.Header("Cross-Origin-Embedder-Policy"));
        }

        var firefox = await fixture.RequestAsync("GET", "/app/",
            new() { ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; rv:143.0) Gecko/20100101 Firefox/143.0" });
        Assert.Equal("same-origin", firefox.Header("Cross-Origin-Opener-Policy"));
        Assert.Equal("require-corp", firefox.Header("Cross-Origin-Embedder-Policy"));

        foreach (var agent in new[] { "Safari/605.1", "CriOS/158 Safari/605.1", "FxiOS/143 Safari/605.1" })
        {
            var webkit = await fixture.RequestAsync("GET", "/app/",
                new() { ["User-Agent"] = $"Mozilla/5.0 (iPhone) AppleWebKit/605.1 {agent}" });
            Assert.DoesNotContain("Cross-Origin-Embedder-Policy:", webkit.Headers);
            Assert.Equal("Accept-Encoding, User-Agent", webkit.Header("Vary"));
        }
    }

    [Fact]
    public async Task MissingWorkerRevisionReturnsToTheFallbackWithoutDroppingTheChatLink()
    {
        using var fixture = new WebFixture();
        fixture.Write("index.html", "copy-free shell");
        var worker = $"/app/render-worker/{new string('a', 64)}";
        var chat = Guid.NewGuid();

        var entry = await fixture.RequestAsync("GET", $"{worker}/index.html?lumi-chat={chat:D}");
        Assert.StartsWith("HTTP/1.1 302 Found", entry.Headers);
        Assert.Equal($"/app/?renderer=copy-free&lumi-chat={chat:D}", entry.Header("Location"));
        var missing = await fixture.RequestAsync("GET", $"{worker}/_framework/dotnet.js");
        Assert.StartsWith("HTTP/1.1 404 Not Found", missing.Headers);
    }

    [Fact]
    public async Task ExplicitBrowserRecoveryUsesANonCachedBootstrapInsteadOfTheOldAppShell()
    {
        using var fixture = new WebFixture();
        fixture.Write("index.html", "normal cached shell");
        fixture.Write("cache-recovery.html", "fresh browser bootstrap");
        fixture.Write("cache-recovery.js", "recover();");

        var response = await fixture.RequestAsync("GET", "/app/?lumi-refresh=1");
        var script = await fixture.RequestAsync("GET", "/app/cache-recovery.js");

        Assert.Equal("fresh browser bootstrap", response.Body);
        Assert.DoesNotContain(RemoteProtocol.ServerResponseHeader, response.Headers);
        Assert.Contains("Cache-Control: no-store", response.Headers);
        Assert.Contains("script-src 'self' 'wasm-unsafe-eval'", response.Headers);
        Assert.Contains("Cache-Control: no-store", script.Headers);
    }

    [Fact]
    public async Task HeadReturnsHeadersWithoutStaticBody()
    {
        using var fixture = new WebFixture();
        fixture.Write("_framework/runtime.abc12345.js", "console.log('runtime');");

        var response = await fixture.RequestAsync("HEAD", "/app/_framework/runtime.abc12345.js");

        Assert.StartsWith("HTTP/1.1 200 OK", response.Headers);
        Assert.Contains("Cache-Control: public, max-age=31536000, immutable", response.Headers);
        Assert.Empty(response.Body);
    }

    [Fact]
    public async Task MatchingEtagReturnsNotModified()
    {
        using var fixture = new WebFixture();
        fixture.Write("main.abc12345.js", "console.log('cached');");

        var first = await fixture.RequestAsync("GET", "/app/main.abc12345.js");
        var etag = first.Header("ETag");
        var second = await fixture.RequestAsync(
            "GET",
            "/app/main.abc12345.js",
            new Dictionary<string, string> { ["If-None-Match"] = etag });

        Assert.StartsWith("HTTP/1.1 304 Not Modified", second.Headers);
        Assert.Empty(second.Body);
    }

    [Fact]
    public async Task ExtensionlessRouteFallsBackButMissingAssetDoesNot()
    {
        using var fixture = new WebFixture();
        fixture.Write("index.html", "shell");

        var route = await fixture.RequestAsync("GET", "/app/chat/123");
        var missingAsset = await fixture.RequestAsync("GET", "/app/missing.js");

        Assert.Equal("shell", route.Body);
        Assert.StartsWith("HTTP/1.1 404 Not Found", missingAsset.Headers);
    }

    [Theory]
    [InlineData("/app/../secret.txt")]
    [InlineData("/app/%2e%2e/secret.txt")]
    [InlineData("/app/folder%5csecret.txt")]
    public async Task TraversalAndEncodedSeparatorsAreRejected(string path)
    {
        using var fixture = new WebFixture();
        fixture.Write("index.html", "shell");

        var response = await fixture.RequestAsync("GET", path);

        Assert.StartsWith("HTTP/1.1 404 Not Found", response.Headers);
    }

    [Fact]
    public async Task RootRedirectsToApp()
    {
        using var fixture = new WebFixture();

        var response = await fixture.RequestAsync("GET", "/");

        Assert.StartsWith("HTTP/1.1 302 Found", response.Headers);
        Assert.Contains("Location: /app/", response.Headers);
    }

    [Fact]
    public async Task AndroidInstallerAssetsAreServedAsExactStaticFiles()
    {
        using var fixture = new WebFixture();
        fixture.Write("index.html", "shell");
        fixture.Write("android.html", "<title>Install Lumi</title>");
        fixture.Write("android-install.js", "console.log('installer');");

        var page = await fixture.RequestAsync("GET", "/app/android.html");
        var script = await fixture.RequestAsync("GET", "/app/android-install.js");

        Assert.Equal("<title>Install Lumi</title>", page.Body);
        Assert.Contains("Content-Type: text/html; charset=utf-8", page.Headers);
        Assert.Equal("console.log('installer');", script.Body);
        Assert.Contains("Content-Type: text/javascript; charset=utf-8", script.Headers);
    }

    [Fact]
    public void AssetProviderUsesBrotliAndFallsBackToRawWhenGzipIsNotPackaged()
    {
        using var fixture = new WebFixture();
        fixture.Write("main.js", "raw");
        fixture.Write("main.js.br", "brotli");
        var provider = new RemoteWebAssetProvider(fixture.Root);

        var brotliRequest = new RemoteHttpRequest(
            "GET",
            "/app/main.js",
            "",
            new Dictionary<string, string> { ["Accept-Encoding"] = "gzip, br" },
            "",
            KeepAlive: false);
        var gzipOnlyRequest = brotliRequest with
        {
            Headers = new Dictionary<string, string> { ["Accept-Encoding"] = "gzip" }
        };

        Assert.True(provider.TryGet("main.js", brotliRequest, out var brotli));
        Assert.Equal("br", brotli.ContentEncoding);
        Assert.Equal(Path.Combine(fixture.Root, "main.js.br"), brotli.FullPath);

        Assert.True(provider.TryGet("main.js", gzipOnlyRequest, out var raw));
        Assert.Null(raw.ContentEncoding);
        Assert.Equal(Path.Combine(fixture.Root, "main.js"), raw.FullPath);
    }

    private sealed class WebFixture : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(),
            "Lumi-web-tests",
            Guid.NewGuid().ToString("N"));

        public WebFixture() => Directory.CreateDirectory(_root);

        public string Root => _root;

        public void Write(string relativePath, string content)
        {
            var path = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public async Task<Response> RequestAsync(
            string method,
            string path,
            Dictionary<string, string>? headers = null)
        {
            var queryStart = path.IndexOf('?');
            var request = new RemoteHttpRequest(
                method,
                queryStart < 0 ? path : path[..queryStart],
                queryStart < 0 ? "" : path[(queryStart + 1)..],
                headers ?? new Dictionary<string, string>(),
                "",
                KeepAlive: false);
            await using var output = new MemoryStream();
            var context = new RemoteHttpContext(
                request,
                output,
                new IPEndPoint(IPAddress.Loopback, 12345),
                new IPEndPoint(IPAddress.Loopback, 47653));
            var handler = new RemoteWebAppHandler(new RemoteWebAssetProvider(_root));

            await handler.HandleAsync(context, CancellationToken.None);

            var bytes = output.ToArray();
            var separator = Encoding.UTF8.GetBytes("\r\n\r\n");
            var headerEnd = bytes.AsSpan().IndexOf(separator);
            Assert.True(headerEnd >= 0);
            return new Response(
                Encoding.UTF8.GetString(bytes, 0, headerEnd),
                bytes[(headerEnd + separator.Length)..]);
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }

    private sealed record Response(string Headers, byte[] Bytes)
    {
        public string Body => Encoding.UTF8.GetString(Bytes);

        public string Header(string name) =>
            Headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(':', 2))
                .Where(parts => parts.Length == 2)
                .First(parts => string.Equals(parts[0], name, StringComparison.OrdinalIgnoreCase))[1]
                .Trim();
    }
}
