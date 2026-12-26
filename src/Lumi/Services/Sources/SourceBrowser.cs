using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lumi.Services.Sources;

internal interface ISourceBrowser
{
    /// <summary>Finds who is signed in to a source, or throws when someone has to sign in first.</summary>
    Task<(string Account, string? Path)> IdentifyAsync(Source source, CancellationToken ct);

    /// <summary>Runs a query as a connected account and returns what its function returned.</summary>
    Task<JsonElement> QueryAsync(Source source, SourceConnection connection, SourceCall call, CancellationToken ct);
}

/// <summary>One operation called on one account.</summary>
internal sealed record SourceCall(Guid ConnectionId, string Operation, string? Args = null, string? Cursor = null, string? Checkpoint = null);

/// <summary>
/// Runs a source's JavaScript in Lumi's signed-in browser: queries in the hidden tab jobs use, actions in the chat's own
/// browser, where the user sees them.
/// </summary>
internal sealed class SourceBrowser(BrowserTriggerRunner runner) : ISourceBrowser
{
    private const int TimeoutSeconds = 30;
    private static readonly string Runtime = Source.Asset("runtime.js");

    internal sealed record Request(string Origin, string? Expected = null, bool Action = false,
        JsonElement? Input = null, JsonElement? Cursor = null, JsonElement? Checkpoint = null);
    internal sealed record Reply(bool SignIn = false, string? Error = null, JsonElement? Result = null, string? Account = null, string? Path = null);

    public async Task<(string Account, string? Path)> IdentifyAsync(Source source, CancellationToken ct)
        => Identity(source, await RunHiddenAsync(source, source.StartPage(), Program(source, null, null), ct).ConfigureAwait(false));

    /// <summary>Finds who the user just signed in as, in the browser they did it in.</summary>
    internal static async Task<(string Account, string? Path)> IdentifyAsync(Source source, BrowserService browser)
        => Identity(source, Read(source, await EvaluateAsync(browser, Program(source, null, null)).ConfigureAwait(false)));

    public async Task<JsonElement> QueryAsync(Source source, SourceConnection connection, SourceCall call, CancellationToken ct)
        => Result(call, await RunHiddenAsync(source, source.PageOf(connection, call), Program(source, connection, call), ct).ConfigureAwait(false));

    /// <summary>Opens a page in a browser the user sees.</summary>
    internal static async Task OpenAsync(BrowserService browser, Uri page)
    {
        var opened = BrowserActionResult.FromLegacy(await browser.NavigateAsync(page.AbsoluteUri).ConfigureAwait(false));
        if (!opened.Succeeded) throw new SourceException(opened.Message);
    }

    /// <summary>Runs an action in a new tab of a chat's browser and returns its outcome for the model.</summary>
    internal static Task<string> ActAsync(BrowserService browser, Source source, SourceConnection connection, SourceCall call, CancellationToken ct)
        => browser.KeepRenderingDuringAsync(async () =>
        {
            // The user can switch tabs at any time. The action stays in its own.
            var tab = await browser.OpenTabAsync().ConfigureAwait(false);
            await OpenAsync(tab, source.PageOf(connection, call)).ConfigureAwait(false);
            // From here on it can't be stopped anymore.
            ct.ThrowIfCancellationRequested();
            try
            {
                // The browser adds what the page downloaded after the result.
                var answer = await EvaluateAsync(tab, Program(source, connection, call)).ConfigureAwait(false);
                var end = answer.IndexOf("\n\nDownload triggered:", StringComparison.Ordinal) is >= 0 and var found ? found : answer.Length;
                return source.Operation(call.Operation).ReadValue(Result(call, Read(source, answer[..end]))).GetRawText() + answer[end..];
            }
            catch (Exception ex) when (ex is not (SourceException { NeedsSignIn: true } or OutOfMemoryException))
            {
                throw new SourceException($"{ex.Message.TrimEnd('.')}. {call.Operation} may still have happened, or part of it. Check the page before doing it again.");
            }
        }, waitForFrame: false);

    private static Task<string> EvaluateAsync(BrowserService browser, string program) =>
#if WINDOWS
        browser.EvaluateAsync(program, TimeoutSeconds * 1000);
#else
        browser.EvaluateAsync(program);
#endif

    private async Task<Reply> RunHiddenAsync(Source source, Uri page, string program, CancellationToken ct)
    {
        try
        {
            var (json, left) = await runner.RunSourceAsync(new(page.AbsoluteUri, "", TimeoutSeconds, program), ct).ConfigureAwait(false);
            if (left is null) return Read(source, json!);
            // A site with accounts sends signed-out visitors to its login page, often on another address.
            var isSameSite = left.Host == page.Host;
            throw !isSameSite && (source.HasAccounts || BrowserTriggerRunner.IsSignInPage(left)) ? SourceException.SignIn(source.Name)
                : new SourceException(isSameSite ? $"The script opened {left.AbsolutePath}. It must stay in the page it starts on: set path to that page or use fetch."
                    : $"{page.Host} sent the page to {left.Host}. If that is the site, use it as the origin.");
        }
        catch (Exception ex) when (ex is not (SourceException or OperationCanceledException or OutOfMemoryException))
        {
            throw new SourceException(ex.Message);
        }
    }

    // The source's code is part of the program, never text the page compiles, so a site's content policy can't block it.
    private static string Program(Source source, SourceConnection? connection, SourceCall? call)
    {
        static JsonElement? Json(string? text) => text is null ? null : JsonElement.Parse(text);
        var request = new Request(source.Origin, connection?.Account, call is not null && source.Operation(call.Operation).IsAction,
            Json(call?.Args ?? "{}"), Json(call?.Cursor), Json(call?.Checkpoint));
        var script = Regex.Replace(source.Script, @"(?m)^\s*export\s*(\{[^}]*\}\s*;?|(default\s+)?(?=(async|function|const|let|var)\b))", "")
            + $"\nreturn {{ account: {(source.HasAccounts ? "account" : "null")}, run: {call?.Operation ?? "null"} }};";
        return $"const load = () => {{ \"use strict\";\n{script}\n}};\nconst call = {JsonSerializer.Serialize(request, SourceJson.Default.Request)};\n{Runtime}";
    }

    private static Reply Read(Source source, string json)
    {
        Reply? reply;
        try
        {
            reply = JsonSerializer.Deserialize(json, SourceJson.Default.Reply);
        }
        catch (JsonException)
        {
            // The browser answered with an error of its own, such as a syntax error or a page that went away.
            throw new SourceException(json.Length > 600 ? json[..600] : json);
        }
        return reply is null or { SignIn: true } ? throw SourceException.SignIn(source.Name) : reply;
    }

    private static (string, string?) Identity(Source source, Reply reply) => (reply.Account!, source.AccountPathOf(reply.Path!));

    private static JsonElement Result(SourceCall call, Reply reply) => reply.Error is { } error
        ? throw new SourceException($"{call.Operation} failed: {error}")
        : reply.Result ?? throw new SourceException($"{call.Operation} returned nothing.");
}
