using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

/// <summary>Only named, relative resources of the document are eligible. No directory is exposed.</summary>
internal sealed partial class PreviewResources(Func<CancellationToken, Task<RemoteFileAssets?>> read) : IDisposable
{
    private readonly List<string> _copies = [];
    private readonly CancellationTokenSource _lifetime = new();
    internal static bool IsDocument(string name) => FilePreviewContent.IsHtmlFile(name) || FilePreviewContent.IsMarkdownFile(name);

    [GeneratedRegex("""<(?:img|script|link|source)\s[^>]*?\b(?:src|href)\s*=\s*["'](?<target>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HtmlAssets();

    internal static IEnumerable<string> References(string name, string text)
    {
        var html = FilePreviewContent.IsHtmlFile(name);
        var names = html
            ? HtmlAssets().Matches(text).Select(m => m.Groups["target"].Value)
            : RemoteMarkdownImages.Find(text).Select(m => m.Target);
        return names.Select(RelativeName).OfType<string>().Where(path => Mime(path, html) is not null)
            .Distinct(StringComparer.Ordinal).Take(RemoteFileAssets.MaxCount + 1);
    }

    private static string? RelativeName(string target)
    {
        if (target.Length is 0 or > 512)
            return null;
        var end = target.IndexOfAny(['?', '#']);
        var name = Uri.UnescapeDataString(end < 0 ? target : target[..end]).Replace('\\', '/');
        while (name.StartsWith("./", StringComparison.Ordinal))
            name = name[2..];
        return name.Contains(':') || name.Split('/').Any(part => part is "" or ".." or ".") ? null : name;
    }

    private static string? Mime(string name, bool html) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".css" when html => "text/css",
        ".js" when html => "text/javascript",
        _ => RemoteMarkdownImages.ImageContentType(name)
    };

    internal async Task<string> PrepareHtmlAsync(string path)
    {
        var token = _lifetime.Token;
        // Scan the same bounded prefix as the host. The rest of a large standalone report
        // still reaches the browser, without keeping several encoded copies in memory.
        using var input = new StreamReader(path);
        var buffer = new char[FilePreviewText.MaxCharacters + 1];
        var first = await ReadChunkAsync();
        var assets = References(path, first).Any() ? await read(token) : null;
        token.ThrowIfCancellationRequested();
        await using var file = CreateCopy(".html");
        await using var output = new StreamWriter(file);
        const string policy = """
            <!doctype html><meta http-equiv="Content-Security-Policy" content="default-src 'none'; base-uri 'none'; object-src 'none'; form-action 'none'; script-src 'unsafe-inline' https: blob: data:; style-src 'unsafe-inline' https: data:; img-src https: data: blob:; font-src https: data:; connect-src https:; media-src https: data: blob:">
            """;
        await output.WriteAsync("""
            <!doctype html><meta charset="utf-8"><body style="margin:0;overflow:hidden">
            <iframe sandbox="allow-scripts" referrerpolicy="no-referrer" style="width:100vw;height:100vh;border:0" srcdoc="
            """).ConfigureAwait(false);
        await output.WriteAsync(WebUtility.HtmlEncode(policy + InlineHtmlAssets(first, assets))).ConfigureAwait(false);
        while (await ReadChunkAsync().ConfigureAwait(false) is { Length: > 0 } chunk)
            await output.WriteAsync(WebUtility.HtmlEncode(chunk)).ConfigureAwait(false);
        await output.WriteAsync("\"></iframe>").ConfigureAwait(false);
        return file.Name;

        async ValueTask<string> ReadChunkAsync()
        {
            var length = await input.ReadBlockAsync(buffer.AsMemory(0, FilePreviewText.MaxCharacters), token).ConfigureAwait(false);
            if (length > 0 && char.IsHighSurrogate(buffer[length - 1]))
                length += await input.ReadAsync(buffer.AsMemory(length, 1), token).ConfigureAwait(false);
            return new string(buffer, 0, length);
        }
    }

    internal async Task<string> PrepareMarkdownAsync(string text, CancellationToken token)
    {
        var assets = References("file.md", text).Any() ? await read(token) : null;
        token.ThrowIfCancellationRequested();
        return MapMarkdownImages(text, assets, SaveCopy);
    }

    private FileStream CreateCopy(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"lumi-resource-{Guid.NewGuid():N}{extension}");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
        _copies.Add(path);
        return file;
    }

    private string SaveCopy(string extension, byte[] data)
    {
        using var file = CreateCopy(extension);
        file.Write(data);
        return file.Name;
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        foreach (var copy in _copies)
        {
            try { File.Delete(copy); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"[Preview] Could not release a resource: {error.Message}");
            }
        }
        _copies.Clear();
    }

    private static string InlineHtmlAssets(string html, RemoteFileAssets? assets)
    {
        if (assets is null || assets.Items.Count == 0)
            return html;
        var remaining = RemoteFileAssets.MaxBytes;
        return HtmlAssets().Replace(html, m =>
        {
            var target = m.Groups["target"];
            if (RelativeName(target.Value) is not { } name || Mime(name, true) is not { } mime
                || !assets.Items.TryGetValue(name, out var data) || data is null || data.Length > remaining)
                return m.Value;
            remaining -= data.Length;
            var at = target.Index - m.Index;
            return m.Value[..at] + $"data:{mime};base64,{Convert.ToBase64String(data)}" + m.Value[(at + target.Length)..];
        });
    }

    internal static string MapMarkdownImages(string markdown, RemoteFileAssets? assets, Func<string, byte[], string> materialize)
    {
        var targets = new Dictionary<int, string>();
        var paths = new Dictionary<string, string>();
        foreach (var image in RemoteMarkdownImages.Find(markdown))
        {
            if (RemoteMarkdownImageFiles.TryResolvePublicUri(image.Target, out _))
                continue;
            // A path on the other computer is never a path on the viewing computer.
            targets[image.Index] = "about:blank";
            if (RelativeName(image.Target) is not { } name || Mime(name, false) is null
                || assets is null || !assets.Items.TryGetValue(name, out var bytes) || bytes is null)
                continue;
            if (!paths.TryGetValue(name, out var path))
                paths[name] = path = materialize(Path.GetExtension(name), bytes);
            targets[image.Index] = path;
        }
        return RemoteMarkdownImages.RewriteTargets(markdown, targets);
    }
}
