using Lumi.Localization;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

internal sealed class RemoteWebAppHandler(RemoteWebAssetProvider? assets)
{
    private const string AppPrefix = "/app/";
    private const string AppleTouchIcon = "/apple-touch-icon.png";
    private const string RenderWorkerPrefix = "render-worker/";
    private const string HtmlPreviewPolicy =
        "default-src 'none'; base-uri 'none'; object-src 'none'; frame-ancestors 'self'; " +
        "form-action 'none'; sandbox allow-scripts allow-downloads; " +
        "script-src 'unsafe-inline' https: blob:; style-src 'unsafe-inline' https:; " +
        "img-src https: data: blob:; font-src https: data:; connect-src https:; media-src https: data: blob:";
    private static readonly Dictionary<string, string> SecurityHeaders =
        new Dictionary<string, string>
        {
            ["Content-Security-Policy"] =
                "default-src 'self'; base-uri 'none'; object-src 'none'; frame-ancestors 'none'; " +
                "form-action 'self'; connect-src 'self' blob:; img-src 'self' data: blob:; media-src 'self' blob:; " +
                "font-src 'self' data:; style-src 'self' 'unsafe-inline'; " +
                "script-src 'self' 'wasm-unsafe-eval'; worker-src 'self' blob:; manifest-src 'self'",
            ["X-Content-Type-Options"] = "nosniff",
            ["X-Frame-Options"] = "DENY",
            ["Referrer-Policy"] = "no-referrer",
            ["Cross-Origin-Resource-Policy"] = "same-origin",
            // The app itself records dictation; nothing it frames (HTML previews) may.
            ["Permissions-Policy"] =
                "camera=(), microphone=(self), geolocation=(), payment=(), usb=()"
        };

    public bool IsAvailable => assets is { HasWebApp: true };
    public bool HasAndroidInstaller => assets is { HasAndroidInstaller: true };
    public bool HasAndroidSignIn => assets is { HasAndroidSignIn: true };

    public static bool IsWebPath(string path) =>
        path is "/" or "/app" or AppleTouchIcon
        || path.StartsWith(AppPrefix, StringComparison.Ordinal);

    // A sign-in return can navigate to an API URL, but a document cannot carry the PWA's device header.
    public static bool IsApiDocumentNavigation(RemoteHttpRequest request) =>
        request.Method == "GET"
        && request.Path.StartsWith("/lumi/", StringComparison.Ordinal)
        && request.Header("Sec-Fetch-Mode") == "navigate"
        && request.Header("Sec-Fetch-Dest") == "document";

    public async Task HandleAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        var method = context.Request.Method;
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            await context.WriteEmptyAsync(
                    405,
                    MergeHeaders(("Allow", "GET, HEAD"), ("Cache-Control", "no-store")),
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var path = context.Request.Path;
        if (path == "/")
        {
            await context.WriteRedirectAsync("/app/", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (path == "/app")
        {
            await context.WriteRedirectAsync("/app/", cancellationToken, 308).ConfigureAwait(false);
            return;
        }
        if (assets is null)
        {
            await context.WriteTextAsync(Loc.Remote_WebAppNotInstalled, cancellationToken, 404)
                .ConfigureAwait(false);
            return;
        }

        // iOS also looks at the site root when it doesn't use the page's touch-icon link.
        var relative = path.TrimEnd('/') == AppleTouchIcon ? "icons" + AppleTouchIcon : path[AppPrefix.Length..];
        if (relative.Length == 0)
            relative = "index.html";
        if (relative == "index.html" && context.Request.QueryValue("lumi-refresh") is not null)
            relative = "cache-recovery.html";

        var isRenderWorkerAsset = IsRenderWorkerAsset(relative);
        if (!assets.TryGet(relative, context.Request, out var asset))
        {
            if (isRenderWorkerAsset && relative.EndsWith("/index.html", StringComparison.Ordinal))
            {
                // A tab or bookmark can point to a revision no longer included in the desktop app.
                var location = "/app/?renderer=copy-free";
                if (Guid.TryParse(context.Request.QueryValue("lumi-chat"), out var chatId))
                    location += $"&lumi-chat={chatId:D}";
                await context.WriteRedirectAsync(location, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (Path.HasExtension(relative) || relative.StartsWith(RenderWorkerPrefix, StringComparison.Ordinal)
                || !assets.TryGet("index.html", context.Request, out asset))
            {
                await context.WriteTextAsync(Loc.Remote_ResourceNotFound, cancellationToken, 404).ConfigureAwait(false);
                return;
            }
        }

        var isRecovery = relative is "cache-recovery.html" or "cache-recovery.js" or "android-sign-in.html";
        var headers = MergeHeaders(
            ("Cache-Control", isRecovery ? "no-store" : asset.CacheControl),
            ("ETag", asset.ETag),
            ("Vary", "Accept-Encoding"));
        if (relative == "index.html")
            headers[RemoteProtocol.ServerResponseHeader] = RemoteProtocol.ServerResponseValue;
        if (relative == "html-preview.html")
        {
            // Only this empty renderer shell can run a file's scripts, always in an opaque sandbox.
            headers["Content-Security-Policy"] = HtmlPreviewPolicy;
            headers["X-Frame-Options"] = "SAMEORIGIN";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
            // The isolated app can embed the preview without dropping the gateway login for the
            // document request. Its opaque sandbox can still load public cross-origin resources.
            headers["Cross-Origin-Embedder-Policy"] = "credentialless";
        }
        if (isRenderWorkerAsset)
        {
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers["Cross-Origin-Embedder-Policy"] = "require-corp";
            headers["Cache-Control"] = "public, max-age=31536000, immutable";
        }
        else if (relative == "workerFramePresenter.js"
                 || relative.StartsWith("documents/", StringComparison.Ordinal)
                 && relative.EndsWith(".mjs", StringComparison.Ordinal))
        {
            // An isolated shell blocks workers served without its embedder policy.
            headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        }
        else if (relative == "index.html" && assets.HasRenderWorker)
        {
            headers["Vary"] = "Accept-Encoding, User-Agent";
            // Stage isolation on the regular entry independently of the versioned worker trial.
            // WebKit (including CriOS and FxiOS) still needs paired-device qualification.
            if (context.Request.Header("User-Agent") is { } agent &&
                (agent.Contains("Chrome/", StringComparison.Ordinal) || agent.Contains("Firefox/", StringComparison.Ordinal)))
            {
                headers["Cross-Origin-Opener-Policy"] = "same-origin";
                headers["Cross-Origin-Embedder-Policy"] = "require-corp";
            }
        }
        if (asset.ContentEncoding is { Length: > 0 } encoding)
            headers["Content-Encoding"] = encoding;

        if (!isRecovery
            && string.Equals(context.Request.Header("If-None-Match"), asset.ETag, StringComparison.Ordinal))
        {
            await context.WriteEmptyAsync(304, headers, cancellationToken).ConfigureAwait(false);
            return;
        }

        await using var stream = File.OpenRead(asset.FullPath);
        await context.WriteStreamAsync(
                stream,
                asset.Length,
                asset.ContentType,
                headers,
                cancellationToken,
                headOnly: string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
            .ConfigureAwait(false);
    }

    private static bool IsRenderWorkerAsset(string path)
    {
        const int versionLength = 64;
        var prefixLength = RenderWorkerPrefix.Length;
        if (path.Length <= prefixLength + versionLength
            || !path.StartsWith(RenderWorkerPrefix, StringComparison.Ordinal)
            || path[prefixLength + versionLength] != '/')
        {
            return false;
        }

        foreach (var character in path.AsSpan(prefixLength, versionLength))
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        return true;
    }

    private static Dictionary<string, string> MergeHeaders(
        params (string Name, string Value)[] headers)
    {
        var result = new Dictionary<string, string>(SecurityHeaders, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
            result[name] = value;
        return result;
    }
}
