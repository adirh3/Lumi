using System.Net;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Browser;

internal enum TunnelRestoration
{
    Connected,
    SignInRequired,
    Unavailable
}

internal sealed class BrowserSameOriginHandler(
    Uri origin,
    HttpMessageHandler innerHandler,
    Func<Task<TunnelRestoration>>? restoreTunnelSession = null)
    : DelegatingHandler(innerHandler)
{
    private static readonly HttpRequestOptionsKey<IDictionary<string, object>> FetchOptions =
        new("WebAssemblyFetchOptions");

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } destination
            || destination.UserInfo.Length != 0
            || !string.Equals(destination.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(destination.IdnHost, origin.IdnHost, StringComparison.OrdinalIgnoreCase)
            || destination.Port != origin.Port)
        {
            throw new HttpRequestException(Strings.Get("BrowserSameOriginOnly"));
        }

        request.Options.TryGetValue(FetchOptions, out var configuredOptions);
        var options = configuredOptions is null
            ? new Dictionary<string, object>(StringComparer.Ordinal)
            : new Dictionary<string, object>(configuredOptions, StringComparer.Ordinal);
        options["credentials"] = "include";
        options["cache"] = "no-store";
        options["redirect"] = "manual";
        request.Options.Set(FetchOptions, options);

        var privateTunnel = origin.Scheme == Uri.UriSchemeHttps && origin.IdnHost.EndsWith(".devtunnels.ms", StringComparison.Ordinal);
        var expectsProtocol = destination.AbsolutePath.StartsWith("/lumi/", StringComparison.Ordinal)
            && destination.AbsolutePath is not (RemoteProtocol.Routes.File or RemoteProtocol.Routes.MarkdownImage or RemoteProtocol.Routes.ExplorerPicture);
        var connectionRead = request.Method == HttpMethod.Get && request.Content is null
            && destination.AbsolutePath is RemoteProtocol.Routes.Hello or RemoteProtocol.Routes.Events or RemoteProtocol.Routes.Snapshot;
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!privateTunnel || !NeedsGatewaySignIn(response, expectsProtocol))
            return response;
        response.Dispose();

        // The PC may only become reachable after the cached app opens offline. Restore on the
        // first challenged connection read, not on a timer; never replay a command or an upload.
        if (connectionRead && restoreTunnelSession is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var restored = await restoreTunnelSession().WaitAsync(cancellationToken).ConfigureAwait(false);
            if (restored == TunnelRestoration.Unavailable)
                throw new HttpRequestException(Strings.Get("CantReachLumi"), null, HttpStatusCode.ServiceUnavailable);
            if (restored == TunnelRestoration.Connected)
            {
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!NeedsGatewaySignIn(response, expectsProtocol))
                    return response;
                response.Dispose();
            }
        }
        throw new RemoteGatewaySignInException(Strings.Get("BrowserGatewaySignIn"));
    }

    private static bool NeedsGatewaySignIn(HttpResponseMessage response, bool expectsProtocol)
    {
        var isLumiResponse = response.Headers.TryGetValues(RemoteProtocol.ServerResponseHeader, out var source)
            && source.Contains(RemoteProtocol.ServerResponseValue, StringComparer.Ordinal);
        return (int)response.StatusCode == 0 || response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
            or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
            || !isLumiResponse && (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                || expectsProtocol && response.StatusCode == HttpStatusCode.OK
                    && string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase));
    }
}
