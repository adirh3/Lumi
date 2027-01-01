using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Services;

/// <summary>Snapshot of the link to a Lumi desktop, surfaced directly in the mobile chrome.</summary>
public enum RemoteLinkState
{
    Disconnected,
    Connecting,
    Connected,
    Unauthorized,
    Error,
    GatewaySignInRequired,

    /// <summary>Lumi could not be reached for a while; retrying waits for a network change, resume or Retry.</summary>
    Offline
}

public sealed class RemoteGatewaySignInException(string message) : HttpRequestException(message);

/// <summary>The desktop answered with a protocol this phone cannot use; retrying cannot help.</summary>
public sealed class RemoteProtocolMismatchException(string message) : Exception(message);

/// <summary>The PC's Lumi predates phone notifications.</summary>
public sealed class RemoteNotificationsUnsupportedException() : Exception("The PC does not offer notifications.");

/// <summary>
/// The phone's half of the Lumi remote protocol: request/response over HTTP plus a resilient
/// Server-Sent Events subscription for live push. Everything is funnelled through
/// <see cref="RemoteJsonContext"/> so a trimmed/AOT mobile head never needs reflection.
/// </summary>
public sealed partial class LumiRemoteClient : IAsyncDisposable
{
    internal static readonly TimeSpan DefaultRequestDeadline = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan OpeningResponseDeadline = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DefaultUploadDeadline = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan EventSilenceDeadline = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How long a dictation's last piece may wait for its words: the PC may still be loading the speech model, or
    /// decoding a long last phrase on a processor alone.
    /// </summary>
    internal static readonly TimeSpan VoiceFinishDeadline = TimeSpan.FromMinutes(2);
    internal const int MaxConcurrentMarkdownImageDownloads = 3;
    internal const long MarkdownImageCacheByteLimit = 256L * 1024 * 1024;
    private static string RequestTimeoutMessage => Strings.Get("RequestTimeout");
    private static readonly SemaphoreSlim MarkdownImageDownloadGate =
        new(MaxConcurrentMarkdownImageDownloads, MaxConcurrentMarkdownImageDownloads);
    private static readonly object MarkdownImageCacheSync = new();

    private readonly HttpClient _http;
    private readonly HttpMessageHandler _transport;
    internal PhoneDevTunnel? PhoneTunnel { get; }
    private readonly SemaphoreSlim _streamGate = new(1, 1);
    private readonly SemaphoreSlim _transcriptGate = new(1, 1);
    private readonly TimeSpan _requestDeadline;
    private readonly TimeSpan _commandConfirmationDeadline;
    private readonly TimeSpan _uploadDeadline;
    private readonly IRemoteRouteVerifier _routeVerifier;
    private readonly IRemoteDownloadStore? _downloadStore;
    private readonly TimeProvider _time;
    private readonly object _subscriptionRequestGate = new();

    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private string? _compatibleBaseUrl;
    private int _compatibleProtocolVersion;
    private HashSet<string> _capabilities = new(StringComparer.Ordinal);
    private RemoteEventSubscription _eventSubscription = new();
    // The scope a registered desktop stream is known to hold; an identical update is not re-sent.
    private RemoteEventSubscription? _confirmedSubscription;
    // The scope the current stream request carries. The desktop registers the stream only while it
    // builds the bootstrap, so this is confirmed when the bootstrap arrives, not when it is sent.
    private RemoteEventSubscription? _routeSubscription;
    private long _routeEpoch;
    private long _liveRouteEpoch = -1;
    private bool _postedSinceRoute;
    private CancellationTokenSource? _silenceDeadline;
    private bool _streamDesired;
    private long _streamGeneration;
    private long _lastFrameTimestamp;
    private long _receivedFrameCount;
    private volatile bool _hasCompatibleBootstrap;
    private bool _disposed;

    public bool SupportsScopedPayloads => _capabilities.Contains(RemoteProtocol.Capabilities.ScopedPayloadsV1);
    public bool SupportsDevices => _capabilities.Contains(RemoteProtocol.Capabilities.DevicesV1);
    internal bool OffersPairingApproval(RemoteHello hello) => SupportsDevices && hello.DiscoveryNetwork.HasValue;

    /// <summary>Another Lumi desktop, rather than a phone or browser: it pairs as a computer, one window at a time.</summary>
    public bool IsDesktop { get; init; }
    private readonly Guid _windowId = Guid.NewGuid();
    internal Guid? WindowId => IsDesktop ? _windowId : null;

    /// <summary>The Lumi this client paired with. Its address can change or pass to another computer.</summary>
    internal Guid? PairedHostId { get; private set; }

    public LumiRemoteClient(
        string deviceId,
        string deviceName,
        HttpMessageHandler? handler = null,
        IRemoteDownloadStore? downloadStore = null)
        : this(
            deviceId,
            deviceName,
            handler,
            DefaultRequestDeadline,
            DefaultUploadDeadline,
            downloadStore: downloadStore)
    {
    }

    internal LumiRemoteClient(
        string deviceId,
        string deviceName,
        HttpMessageHandler? handler,
        TimeSpan requestDeadline,
        TimeSpan uploadDeadline,
        IRemoteRouteVerifier? routeVerifier = null,
        TimeSpan? commandConfirmationDeadline = null,
        IRemoteDownloadStore? downloadStore = null,
        TimeProvider? time = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(requestDeadline, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(uploadDeadline, TimeSpan.Zero);

        DeviceId = deviceId;
        DeviceName = deviceName;
        _requestDeadline = requestDeadline;
        _commandConfirmationDeadline = commandConfirmationDeadline ?? requestDeadline;
        _uploadDeadline = uploadDeadline;
        _routeVerifier = routeVerifier ?? RemotePlatformServices.RouteVerifier;
        _downloadStore = downloadStore;
        _time = time ?? TimeProvider.System;
        Stats = new RemoteTransportStats(_time);

        _transport = handler ?? MobilePlatformServices.PhoneTunnels?.CreateHandler() ?? CreateDefaultHandler();
        PhoneTunnel = _transport as PhoneDevTunnel;
        _http = new HttpClient(
            new RouteGuardHandler(_transport, _routeVerifier, Stats),
            disposeHandler: true);

        // The SSE response never completes, so the overall timeout has to be infinite; per-request
        // deadlines are enforced with CancellationTokens instead.
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceIdHeader, deviceId);
    }

    internal static HttpClientHandler CreateDefaultHandler() => new()
    {
        AutomaticDecompression = DecompressionMethods.GZip,
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    };

    public string DeviceId { get; }

    public string DeviceName { get; }

    public string? BaseUrl { get; private set; }

    public string? Token { get; private set; }

    public RemoteLinkState State { get; private set; } = RemoteLinkState.Disconnected;

    public string? StateMessage { get; private set; }

    /// <summary>A protocol mismatch ends the attempt, unlike a transient error the client retries.</summary>
    internal bool RequiresUpdate { get; private set; }

    public int ConnectedProtocolVersion => _compatibleProtocolVersion;
    public bool SupportsScopedEvents =>
        _capabilities.Contains(RemoteProtocol.Capabilities.ScopedEventsV1);
    public bool SupportsInteractiveResponses =>
        _capabilities.Contains(RemoteProtocol.Capabilities.InteractiveResponsesV1);
    public bool SupportsCompactTranscript =>
        _capabilities.Contains(RemoteProtocol.Capabilities.CompactTranscriptV1);
    public bool SupportsWorkCards =>
        SupportsCompactTranscript && _capabilities.Contains(RemoteProtocol.Capabilities.WorkCardsV1);
    public bool SupportsFileSuggestions =>
        _capabilities.Contains(RemoteProtocol.Capabilities.FileSuggestionsV1);
    public bool SupportsConditionalTranscript =>
        _capabilities.Contains(RemoteProtocol.Capabilities.ConditionalTranscriptV1);
    public bool SupportsResumePing =>
        _capabilities.Contains(RemoteProtocol.Capabilities.ResumePingV1);
    public bool SupportsModelPins =>
        _capabilities.Contains(RemoteProtocol.Capabilities.ModelPinsV1);
    public bool SupportsMessageEditing =>
        _capabilities.Contains(RemoteProtocol.Capabilities.MessageEditingV1);
    public bool SupportsChatReadState =>
        _capabilities.Contains(RemoteProtocol.Capabilities.ChatReadStateV1);
    public bool SupportsPhoneNotifications =>
        _capabilities.Contains(RemoteProtocol.Capabilities.PhoneNotificationsV1);
    public bool SupportsExplorerPictures =>
        _capabilities.Contains(RemoteProtocol.Capabilities.ExplorerPicturesV1);
    public bool SupportsRunOptions =>
        _capabilities.Contains(RemoteProtocol.Capabilities.RunOptionsV1);
    public bool SupportsChatDefaults =>
        _capabilities.Contains(RemoteProtocol.Capabilities.ChatDefaultsV1);
    internal bool SupportsMyLumiSetup =>
        _capabilities.Contains(RemoteProtocol.Capabilities.CompanionSetupV1);
    public bool SupportsChatReferences =>
        _capabilities.Contains(RemoteProtocol.Capabilities.ChatReferencesV1);
    public bool SupportsSubChats =>
        _capabilities.Contains(RemoteProtocol.Capabilities.SubChatsV1);
    public bool SupportsChatFilters =>
        _capabilities.Contains(RemoteProtocol.Capabilities.ChatFiltersV1);
    internal bool SupportsBulkChatPause =>
        _capabilities.Contains(RemoteProtocol.Capabilities.BulkChatPauseV1);
    internal bool SupportsMarkAllRead =>
        _capabilities.Contains(RemoteProtocol.Capabilities.MarkAllReadV1);
    public bool SupportsVoice =>
        _capabilities.Contains(RemoteProtocol.Capabilities.VoiceInputV1);
    public bool SupportsRepliesAndComments =>
        _capabilities.Contains(RemoteProtocol.Capabilities.RepliesCommentsV1);
    public bool SupportsSideQuestions => _capabilities.Contains(RemoteProtocol.Capabilities.SideQuestionsV1);

    /// <summary>True once this host has proven a compatible protocol; a resume can skip the handshake.</summary>
    public bool HasCompatibleBootstrap => _hasCompatibleBootstrap;

    /// <summary>Only a confirmed connection can tell a subsequent visit how to request its first snapshot.</summary>
    internal string[]? StreamCapabilities => HasCompatibleBootstrap && SupportsScopedEvents && (!IsDesktop || SupportsDevices)
        ? [.. _capabilities] : null;

    /// <summary>True while a live event stream is wanted and its pump is running.</summary>
    public bool IsEventStreamActive => Volatile.Read(ref _streamDesired) && _streamTask is { IsCompleted: false };

    /// <summary>Time since the last live frame, or null before the first one.</summary>
    public TimeSpan? TimeSinceLastFrame
    {
        get
        {
            var timestamp = Interlocked.Read(ref _lastFrameTimestamp);
            return timestamp == 0 ? null : _time.GetElapsedTime(timestamp);
        }
    }

    /// <summary>Live frames received since this client was created, including pings.</summary>
    public long ReceivedFrameCount => Interlocked.Read(ref _receivedFrameCount);

    internal long EventStreamRouteEpoch => Volatile.Read(ref _routeEpoch);

    public RemoteTransportStats Stats { get; }

    /// <summary>Decides reconnect pauses. The app installs its connection supervisor here.</summary>
    public IRemoteReconnectPolicy ReconnectPolicy { get; set; } = FixedRetryPolicy.Instance;

    /// <summary>
    /// Snapshot sections the phone already holds, by version. Sent with each bootstrap so unchanged
    /// sections are not shipped again.
    /// </summary>
    public Func<IReadOnlyDictionary<string, string>>? KnownSnapshotSections { get; set; }

    /// <summary>Raised for every SSE frame. Handlers are invoked off the UI thread.</summary>
    public event Action<RemoteEventFrame>? FrameReceived;

    /// <summary>
    /// Raised for every SSE frame with a flag identifying the guaranteed first snapshot for that
    /// connection. Internal consumers use this to distinguish bootstrap from later catalog pushes.
    /// </summary>
    internal event Action<RemoteEventFrame, bool>? StreamFrameReceived;

    /// <summary>Raised whenever <see cref="State"/> changes.</summary>
    public event Action<RemoteLinkState, string?>? StateChanged;

    /// <summary>Raised off the UI thread when Lumi itself, not a tunnel in between, answered that a chat no longer exists.</summary>
    internal event Action<Guid>? ChatMissing;

    /// <summary>Where pictures brought from the PC are looked for first, and kept.</summary>
    internal PhoneCopy? Pictures { get; set; }

    public void Configure(string baseUrl, string? token, Guid? hostId = null)
    {
        PairedHostId = hostId;
        BaseUrl = NormalizeBaseUrl(baseUrl);
        Token = token;
        PhoneTunnel?.Configure(BaseUrl, token);
        lock (_subscriptionRequestGate)
        {
            _confirmedSubscription = null;
            _liveRouteEpoch = -1;
        }
        _hasCompatibleBootstrap = string.Equals(
            BaseUrl,
            _compatibleBaseUrl,
            StringComparison.OrdinalIgnoreCase)
            && IsSupportedProtocol(_compatibleProtocolVersion);
    }

    public static string NormalizeBaseUrl(string value)
    {
        var trimmed = (value ?? "").Trim().TrimEnd('/');
        if (trimmed.Length == 0)
            return "";

        var hadExplicitScheme =
            trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!hadExplicitScheme)
            trimmed = "http://" + trimmed;

        // A bare host means the well-known port. An explicit HTTPS origin must retain its default
        // port so browser-hosted Lumi works behind Tailscale Serve on 443.
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
               && uri.IsDefaultPort
               && (!hadExplicitScheme
                   || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            ? $"{uri.Scheme}://{uri.Host}:{RemoteProtocol.DefaultPort}"
            : trimmed;
    }

    public Task<RemoteHello?> HelloAsync(string baseUrl, CancellationToken cancellationToken) =>
        HelloAsync(baseUrl, cancellationToken, firstAttempt: false);

    internal Task SignInForPairingAsync(string origin, MobileConnectionLaunchRequest? invitation, CancellationToken ct)
    {
        if (PhoneTunnel is null || invitation?.BaseUrl != origin || invitation.Invitation is null)
            throw new InvalidOperationException(Strings.Get("TunnelScan"));
        return PhoneTunnel.SignInAsync(origin, invitation.Invitation, ct);
    }

    internal async Task<RemoteHello?> HelloAsync(string baseUrl, CancellationToken cancellationToken, bool firstAttempt)
    {
        var normalizedBaseUrl = NormalizeBaseUrl(baseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Get, normalizedBaseUrl + RemoteProtocol.Routes.Hello);
        ApplyAuth(request);
        var hello = await SendJsonAsync(
                request,
                RemoteJsonContext.Default.RemoteHello,
                cancellationToken,
                firstAttempt)
            .ConfigureAwait(false);
        if (hello is not null && IsCompatible(hello.ProtocolVersion, hello.Capabilities))
        {
            _compatibleBaseUrl = normalizedBaseUrl;
            _compatibleProtocolVersion = hello.ProtocolVersion;
            ApplyCapabilities(hello.Capabilities);
            if (string.Equals(BaseUrl, normalizedBaseUrl, StringComparison.OrdinalIgnoreCase))
                _hasCompatibleBootstrap = true;
        }
        else if (hello is not null)
        {
            InvalidateCompatibility(normalizedBaseUrl);
            SetState(
                RemoteLinkState.Error,
                Strings.Get("ProtocolRequired", RemoteProtocol.Version), requiresUpdate: true);
        }

        return hello;
    }

    public Task<RemotePairResponse> PairAsync(string baseUrl, string code, CancellationToken cancellationToken) =>
        ExchangePairingAsync(baseUrl, RemotePairMethod.Code, code, cancellationToken);

    internal async Task<RemotePairResponse> ExchangePairingAsync(
        string baseUrl, RemotePairMethod method, string value, CancellationToken cancellationToken)
    {
        var payload = new RemotePairRequest
        {
            DeviceId = DeviceId, DeviceName = DeviceName, Method = method,
            Code = method == RemotePairMethod.Code ? value : "",
            Ticket = method == RemotePairMethod.Code ? null : value,
            IsComputer = IsDesktop
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, NormalizeBaseUrl(baseUrl) + RemoteProtocol.Routes.Pair)
        {
            Content = JsonContent(payload, RemoteJsonContext.Default.RemotePairRequest)
        };

        using var deadline = CreateDeadline(cancellationToken, _requestDeadline);
        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            var body = await ReadLimitedStringAsync(
                    response.Content,
                    RemoteProtocol.MaxHandshakeJsonBytes,
                    deadline.Token)
                .ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize(body, RemoteJsonContext.Default.RemotePairResponse);
            cancellationToken.ThrowIfCancellationRequested();

            if (parsed is { Ok: false })
            {
                // The receiving computer may use a different language from the requester.
                parsed.Error = (method, response.StatusCode) switch
                {
                    (RemotePairMethod.Request, HttpStatusCode.TooManyRequests) => Strings.Get("PairRequestBusy"),
                    (RemotePairMethod.Request or RemotePairMethod.Wait, HttpStatusCode.Unauthorized) => Strings.Get("PairNotApproved"),
                    (RemotePairMethod.Invitation, HttpStatusCode.Unauthorized) => Strings.Get("PairInvitationExpired"),
                    _ => parsed.Error
                };
            }

            if (parsed is { Ok: true, Token: { Length: > 0 } token })
            {
                BaseUrl = NormalizeBaseUrl(baseUrl);
                Token = token;
                PairedHostId = parsed.HostId;
                PhoneTunnel?.Paired(BaseUrl, token);
            }

            return parsed ?? new RemotePairResponse { Error = Strings.Get("UnreadableResponse") };
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            return new RemotePairResponse { Error = RequestTimeoutMessage };
        }
        catch (RemoteGatewaySignInException ex)
        {
            SetState(RemoteLinkState.GatewaySignInRequired, ex.Message);
            return new RemotePairResponse { Error = ex.Message };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RemotePairResponse { Error = Describe(ex) };
        }
    }

    internal async Task<List<RemoteComputer>> GetComputersAsync(CancellationToken cancellationToken)
    {
        if (!SupportsDevices || BaseUrl is not { Length: > 0 })
            return [];

        // A tunnel search can outlast the ordinary request deadline. Tell the PC we can wait for
        // the whole search; a PC from before this option still returns its usual list.
        var tunnel = RemoteTunnelSignIn.IsOrigin(BaseUrl);
        var route = RemoteProtocol.Routes.Computers + (tunnel ? "?full=true" : "");
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + route);
        ApplyAuth(request);
        return await SendJsonAsync(request, RemoteJsonContext.Default.ListRemoteComputer, cancellationToken, isSideRequest: true,
                timeout: tunnel ? RemoteProtocol.TunnelDiscoveryDeadline + TimeSpan.FromSeconds(5) : null)
            .ConfigureAwait(false) ?? throw new InvalidOperationException(StateMessage ?? Strings.Get("CantReachLumi"));
    }

    public Task<RemoteSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken) =>
        GetSnapshotAsync(known: null, cancellationToken);

    /// <summary>
    /// Fetches the snapshot. Sections named in <paramref name="known"/> at their current version
    /// come back empty and are listed in <see cref="RemoteSnapshot.UnchangedSections"/>.
    /// </summary>
    public Task<RemoteSnapshot?> GetSnapshotAsync(
        IReadOnlyDictionary<string, string>? known,
        CancellationToken cancellationToken,
        RemoteEventSubscription? scope = null) =>
        GetSnapshotAsync(known, cancellationToken, scope, refreshAgentModels: false);

    internal async Task<RemoteSnapshot?> GetSnapshotAsync(
        IReadOnlyDictionary<string, string>? known,
        CancellationToken cancellationToken,
        RemoteEventSubscription? scope,
        bool refreshAgentModels)
    {
        var query = new List<string>();
        if (refreshAgentModels)
            query.Add("refreshAgentModels=true");
        if (scope is { ScopedPayloads: true })
        {
            query.Add("scoped=true");
            if (scope.IncludeChatList)
                query.Add("chats=true");
            if (scope.IncludeLibrary)
                query.Add("library=true");
            if (scope.IncludeLaunchpad)
                query.Add("launchpad=true");
        }
        if (known is { Count: > 0 }
            && RemoteProtocol.SnapshotSections.FormatKnown(known) is { Length: > 0 } knownQuery)
            query.Add($"known={Uri.EscapeDataString(knownQuery)}");

        var route = RemoteProtocol.Routes.Snapshot + (query.Count > 0 ? $"?{string.Join('&', query)}" : "");
        var snapshot = await GetAsync(
                route,
                RemoteJsonContext.Default.RemoteSnapshot,
                cancellationToken)
            .ConfigureAwait(false);
        if (snapshot is null)
            return null;
        if (!IsCompatible(snapshot.ProtocolVersion, snapshot.Capabilities))
        {
            _hasCompatibleBootstrap = false;
            SetState(
                RemoteLinkState.Error,
                Strings.Get("ProtocolRequired", RemoteProtocol.Version), requiresUpdate: true);
            return null;
        }

        _compatibleBaseUrl = BaseUrl;
        _compatibleProtocolVersion = snapshot.ProtocolVersion;
        ApplyCapabilities(snapshot.Capabilities);
        _hasCompatibleBootstrap = true;
        SetState(RemoteLinkState.Connected, null);
        return snapshot;
    }

    public Task<RemoteChatPage?> GetChatsAsync(
        int offset,
        int limit,
        string? query,
        Guid? projectId,
        CancellationToken cancellationToken) =>
        GetChatsAsync(offset, limit, query, projectId, default, cancellationToken);

    /// <param name="projectsFor">Asks how many chats of each project match this filter, too.</param>
    internal Task<RemoteChatFilterOptions?> GetChatFilterOptionsAsync(
        Guid? projectId, RemoteChatFilter? projectsFor, CancellationToken cancellationToken)
    {
        var route = $"{RemoteProtocol.Routes.Chats}?filters=true";
        if (projectId is { } id)
            route += $"&projectId={id}";
        if (projectsFor is { } filter)
            route += "&projects=true" + TagsAndStatus(filter);
        return GetAsync(route, RemoteJsonContext.Default.RemoteChatFilterOptions, cancellationToken);
    }

    internal Task<RemoteChatPage?> GetChatsAsync(
        int offset, int limit, string? query, Guid? projectId, RemoteChatFilter filter, CancellationToken cancellationToken)
    {
        var route =
            $"{RemoteProtocol.Routes.Chats}?offset={Math.Max(0, offset)}" +
            $"&limit={Math.Clamp(limit, 1, RemoteProtocol.MaxChatPageSize)}";
        if (!string.IsNullOrWhiteSpace(query))
            route += $"&q={Uri.EscapeDataString(query.Trim())}";
        if (projectId is { } id)
            route += $"&projectId={id}";
        if (SupportsChatFilters)
        {
            route += TagsAndStatus(filter);
            if (filter.GroupByStatus)
                route += "&groupBy=status";
            if (filter.Retain is { } retained)
                route += $"&retain={retained}";
        }

        return GetAsync(route, RemoteJsonContext.Default.RemoteChatPage, cancellationToken);
    }

    private static string TagsAndStatus(RemoteChatFilter filter) =>
        (filter.TagIds is { Count: > 0 } tags ? $"&tagIds={string.Join(",", tags)}" : "")
        + (filter.Status is { } status ? $"&status={status}" : "");

    public Task<RemoteLibraryItem?> GetLibraryItemAsync(
        string resource,
        string identifier,
        CancellationToken cancellationToken) =>
        GetAsync(
            $"{RemoteProtocol.Routes.LibraryItem}?resource={Uri.EscapeDataString(resource)}" +
            $"&identifier={Uri.EscapeDataString(identifier)}",
            RemoteJsonContext.Default.RemoteLibraryItem,
            cancellationToken);

    public bool SupportsGitChanges => _capabilities.Contains(RemoteProtocol.Capabilities.GitChangesV1);

    /// <summary>What changed where a chat works. A new chat has only its project.</summary>
    public Task<RemoteGitChanges?> GetGitChangesAsync(Guid chatId, Guid? newChatProject, CancellationToken cancellationToken) =>
        SupportsGitChanges
            ? GetAsync($"{RemoteProtocol.Routes.GitChanges}?{GitPlace(chatId, newChatProject)}",
                RemoteJsonContext.Default.RemoteGitChanges, cancellationToken)
            : Task.FromResult<RemoteGitChanges?>(null);

    public Task<RemoteGitDiff?> GetGitDiffAsync(
        Guid chatId, Guid? newChatProject, string scopeId, string path, CancellationToken cancellationToken) =>
        SupportsGitChanges
            ? GetAsync($"{RemoteProtocol.Routes.GitDiff}?{GitPlace(chatId, newChatProject)}" +
                $"&scopeId={Uri.EscapeDataString(scopeId)}&path={Uri.EscapeDataString(path)}",
                RemoteJsonContext.Default.RemoteGitDiff, cancellationToken)
            : Task.FromResult<RemoteGitDiff?>(null);

    private static string GitPlace(Guid chatId, Guid? newChatProject) =>
        newChatProject is { } project ? $"projectId={project}" : $"chatId={chatId}";

    public bool SupportsChatHeader => _capabilities.Contains(RemoteProtocol.Capabilities.ChatHeaderV1);

    /// <summary>One part of what a chat's header opens. A card that can't be read says nothing about the connection.</summary>
    public async Task<RemoteChatDetails?> GetChatDetailsAsync(
        Guid chatId, string part, bool refresh, IReadOnlyCollection<string> openTasks, CancellationToken cancellationToken)
    {
        if (!SupportsChatHeader || BaseUrl is not { Length: > 0 })
            return null;

        var route = $"{RemoteProtocol.Routes.ChatDetails}?chatId={chatId}&part={part}";
        if (refresh)
            route += "&refresh=true";
        if (openTasks.Count > 0)
            route += $"&open={Uri.EscapeDataString(string.Join(',', openTasks))}";
        return await GetChatDetailsAsync(route, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Where a new chat in a project would work. A PC that can't tell says nothing.</summary>
    public async Task<RemoteCheckout?> GetProjectCheckoutAsync(Guid projectId, CancellationToken cancellationToken) =>
        SupportsChatHeader && BaseUrl is { Length: > 0 }
        && await GetChatDetailsAsync(
            $"{RemoteProtocol.Routes.ChatDetails}?projectId={projectId}&part={RemoteChatDetails.CheckoutPart}", cancellationToken)
            .ConfigureAwait(false) is { } details
            ? details.Checkout
            : null;

    public bool SupportsWorkspace => _capabilities.Contains(RemoteProtocol.Capabilities.WorkspaceV1);

    /// <summary>A chat's Workspace, or what one of its rows opens (<see cref="IRemoteChatDetailsSink.GetWorkspaceAsync"/>).</summary>
    public async Task<RemoteChatDetails?> GetWorkspaceAsync(
        Guid chatId, string part, string? item, string? known, CancellationToken cancellationToken)
    {
        if (!SupportsWorkspace || BaseUrl is not { Length: > 0 })
            return null;

        var route = $"{RemoteProtocol.Routes.ChatDetails}?chatId={chatId}&part={part}";
        if (item is not null)
            route += $"&item={Uri.EscapeDataString(item)}";
        if (known is not null)
            route += $"&known={Uri.EscapeDataString(known)}";
        return await GetChatDetailsAsync(route, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RemoteChatDetails?> GetChatDetailsAsync(string route, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + route);
        ApplyAuth(request);
        return await SendJsonAsync(request, RemoteJsonContext.Default.RemoteChatDetails, cancellationToken, isSideRequest: true)
            .ConfigureAwait(false);
    }

    internal async Task<string> AskSideQuestionAsync(SideQuestion question, Action<string> chunk, CancellationToken token)
    {
        if (!SupportsSideQuestions || BaseUrl is not { Length: > 0 } url || string.IsNullOrEmpty(Token))
            throw new InvalidOperationException("The PC is not available for side questions.");

        using var request = new HttpRequestMessage(HttpMethod.Post, url + RemoteProtocol.Routes.SideQuestion)
        {
            Content = JsonContent(question, RemoteJsonContext.Default.SideQuestion)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        ApplyAuth(request);
        using var deadline = CreateDeadline(token, _requestDeadline);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        var frames = new RemoteEventFrame.Reader();
        string? answer = null;
        await ReadEventLinesAsync(stream, line =>
        {
            if (frames.Push(line) is not { } frame)
                return;
            switch (frame.Event)
            {
                case SideQuestion.Delta:
                    chunk(JsonSerializer.Deserialize(frame.Data, RemoteJsonContext.Default.String) ?? "");
                    break;
                case SideQuestion.Answer:
                    answer = JsonSerializer.Deserialize(frame.Data, RemoteJsonContext.Default.String);
                    break;
                case SideQuestion.Blocked:
                    throw new Lumi.ViewModels.SideQuestionBlockedException();
                case SideQuestion.Error:
                    throw new InvalidOperationException("The PC could not answer the side question.");
            }
        }, token, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return answer ?? throw new EndOfStreamException("The PC disconnected before finishing its answer.");
    }

    public async Task<string?> FindPromptCompletionAsync(string prefix, Guid? projectId, CancellationToken cancellationToken)
    {
        if (!_capabilities.Contains(RemoteProtocol.Capabilities.PromptCompletionV1) || BaseUrl is not { Length: > 0 })
            return null;

        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + RemoteProtocol.Routes.PromptCompletion)
        {
            Content = JsonContent(new RemotePromptCompletion(prefix, projectId), RemoteJsonContext.Default.RemotePromptCompletion)
        };
        ApplyAuth(request);
        return await SendJsonAsync(request, RemoteJsonContext.Default.String, cancellationToken).ConfigureAwait(false);
    }

    public Task<RemoteFileSuggestions?> GetFileSuggestionsAsync(
        Guid? chatId,
        Guid? projectId,
        string query,
        CancellationToken cancellationToken)
    {
        if (!SupportsFileSuggestions)
            return Task.FromResult<RemoteFileSuggestions?>(null);

        var route =
            $"{RemoteProtocol.Routes.FileSuggestions}?q={Uri.EscapeDataString(query.Trim())}";
        if (chatId is { } resolvedChatId && resolvedChatId != Guid.Empty)
            route += $"&chatId={resolvedChatId}";
        else if (projectId is { } resolvedProjectId)
            route += $"&projectId={resolvedProjectId}";

        return GetAsync(
            route,
            RemoteJsonContext.Default.RemoteFileSuggestions,
            cancellationToken);
    }

    public Task<RemoteTranscript?> GetTranscriptAsync(Guid chatId, CancellationToken cancellationToken) =>
        GetTranscriptAsync(chatId, beforeMessageIndex: null, cancellationToken);

    /// <summary>
    /// Fetches one bounded transcript window. Transcript requests are serialized through the entire
    /// body read and JSON deserialization so reconnect/pairing bursts can never materialize multiple
    /// large responses at once.
    /// </summary>
    public async Task<RemoteTranscript?> GetTranscriptAsync(
        Guid chatId,
        int? beforeMessageIndex,
        CancellationToken cancellationToken)
        => await GetTranscriptAsync(
            chatId,
            beforeMessageIndex,
            RemoteProtocol.TranscriptWindowRawMessageLimit,
            cancellationToken);

    public async Task<RemoteTranscript?> GetTranscriptAsync(
        Guid chatId,
        int? beforeMessageIndex,
        int maxItems,
        CancellationToken cancellationToken)
        => await GetTranscriptAsync(chatId, beforeMessageIndex, maxItems, knownVersion: null, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Fetches one transcript window. For the latest window, <paramref name="knownVersion"/> names the
    /// projection the phone already shows; an identical one returns <see cref="RemoteTranscript.IsUnchanged"/>.
    /// Otherwise the rows of <paramref name="held"/>, a window of the chat the phone already has, are left out of the
    /// answer and put back here.
    /// </summary>
    public async Task<RemoteTranscript?> GetTranscriptAsync(
        Guid chatId,
        int? beforeMessageIndex,
        int maxItems,
        string? knownVersion,
        CancellationToken cancellationToken,
        bool scoped = false,
        string? knownStatusDetails = null,
        RemoteTranscript? held = null)
    {
        await _transcriptGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var route = $"{RemoteProtocol.Routes.Transcript}?chatId={chatId}";
            if (beforeMessageIndex is { } before)
                route += $"&beforeMessageIndex={before}";
            var maximum = SupportsCompactTranscript
                ? RemoteProtocol.CompactTranscriptWindowVisibleItemLimit
                : RemoteProtocol.TranscriptWindowRawMessageLimit;
            route += $"&limit={Math.Clamp(maxItems, 1, maximum)}";
            if (SupportsCompactTranscript)
                route += SupportsWorkCards ? "&mode=compact&work=cards" : "&mode=compact";
            if (SupportsScopedPayloads && scoped)
            {
                route += "&scoped=true";
                if (knownStatusDetails is { Length: > 0 and <= 32 })
                    route += $"&status={Uri.EscapeDataString(knownStatusDetails)}";
            }
            if (beforeMessageIndex is null
                && SupportsConditionalTranscript
                && knownVersion is { Length: > 0 and <= RemoteProtocol.MaxTranscriptVersionLength })
            {
                route += $"&known={Uri.EscapeDataString(knownVersion)}";
            }

            var baseline = scoped && beforeMessageIndex is null && SupportsScopedPayloads && knownVersion is not null
                           && held?.ChatId == chatId
                ? new RemoteTranscriptBaseline(held, SupportsWorkCards)
                : null;
            void NotFound() => ChatMissing?.Invoke(chatId);
            var transcript = await GetAsync(
                    route + baseline?.Query,
                    RemoteJsonContext.Default.RemoteTranscript,
                    cancellationToken,
                    NotFound)
                .ConfigureAwait(false);
            if (transcript is not null && RemoteTranscriptBaseline.IsNeededFor(transcript)
                && baseline?.TryRestore(transcript) != true)
            {
                Trace.TraceWarning("[Mobile] The transcript delta did not match its baseline; fetching the complete window.");
                transcript = await GetAsync(
                    route,
                    RemoteJsonContext.Default.RemoteTranscript,
                    cancellationToken,
                    NotFound)
                    .ConfigureAwait(false);
            }
            if (transcript is not null)
                Stats.RecordTranscript(transcript.IsUnchanged);
            return transcript;
        }
        finally
        {
            _transcriptGate.Release();
        }
    }

    public Task<List<RemoteSource>?> GetSourcesAsync(Guid chatId, Guid messageId, CancellationToken cancellationToken) =>
        GetAsync($"{RemoteProtocol.Routes.Sources}?chatId={chatId}&messageId={messageId}",
            RemoteJsonContext.Default.ListRemoteSource, cancellationToken, isSideRequest: true);

    /// <summary>What a card of Lumi's work holds, or one of its steps whole.</summary>
    public Task<RemoteActivityDetails?> GetActivityDetailsAsync(
        Guid chatId,
        string cardId,
        string? stepId,
        CancellationToken cancellationToken) =>
        GetAsync(ActivityRoute(chatId, cardId, stepId), RemoteJsonContext.Default.RemoteActivityDetails, cancellationToken);

    /// <summary>What a step changed in a file, or a turn in the one at this place of its list. Only a PC with work cards tells.</summary>
    public async Task<RemoteFileDiff?> GetFileDiffAsync(
        Guid chatId,
        string cardId,
        string? stepId,
        int place,
        CancellationToken cancellationToken)
    {
        if (!SupportsWorkCards)
            return null;
        var details = await GetAsync(
            $"{ActivityRoute(chatId, cardId, stepId)}&diff={place}",
            RemoteJsonContext.Default.RemoteActivityDetails,
            cancellationToken).ConfigureAwait(false);
        return details?.Diff;
    }

    private string ActivityRoute(Guid chatId, string cardId, string? stepId)
    {
        var route = $"{RemoteProtocol.Routes.Activity}?chatId={chatId}&activityId={Uri.EscapeDataString(cardId)}";
        if (SupportsWorkCards)
            route += "&work=cards";
        else if (SupportsScopedPayloads && stepId is null)
            route += "&summary=true";
        if (SupportsWorkCards && stepId is not null)
            route += $"&step={Uri.EscapeDataString(stepId)}";
        return route;
    }

    public async Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command, CancellationToken cancellationToken)
    {
        command.ProtocolVersion = IsSupportedProtocol(_compatibleProtocolVersion)
            ? _compatibleProtocolVersion
            : RemoteProtocol.Version;
        if (string.IsNullOrWhiteSpace(command.RequestId))
            command.RequestId = Guid.NewGuid().ToString("N");
        var requestId = command.RequestId;

        if (BaseUrl is not { Length: > 0 })
        {
            return new RemoteCommandResult
            {
                Error = Strings.Get("NotConnectedToDesktop"),
                RequestId = requestId
            };
        }
        if (!_hasCompatibleBootstrap)
        {
            return new RemoteCommandResult
            {
                Error = Strings.Get("WaitingCompatibleDesktop"),
                RequestId = requestId
            };
        }

        var firstAttempt = await SendCommandAttemptAsync(
                command,
                requestId,
                _requestDeadline,
                cancellationToken)
            .ConfigureAwait(false);
        var result = firstAttempt.Result;
        if (firstAttempt.IsAuthoritative
            || firstAttempt.IsGatewaySignInFailure
            || command.Action == RemoteProtocol.Actions.RevokeDevice)
            return result;
        if (cancellationToken.IsCancellationRequested)
        {
            // Losing a canceled request's acknowledgement is not proof of rejection.
            result.IsOutcomeUnknown = true;
            return result;
        }

        // The desktop owns remote commands after accepting their request ID. A phone can time out
        // while the original command is still opening a large chat or reconnecting Copilot; retrying
        // the same ID does not send twice — it joins the server's existing task and retrieves the
        // authoritative result instead of showing a false "not sent" error.
        var confirmation = await SendCommandAttemptAsync(
                command,
                requestId,
                _commandConfirmationDeadline,
                cancellationToken)
            .ConfigureAwait(false);
        if (confirmation.IsAuthoritative)
            return confirmation.Result;

        // The server may still own and complete the original request. Keep the typed timeout and
        // request ID so the ViewModel can retry the same idempotent command instead of sending a
        // second logical message after a transient confirmation failure.
        return new RemoteCommandResult
        {
            Error = confirmation.Result.Error ?? result.Error ?? RequestTimeoutMessage,
            RequestId = requestId,
            IsTimeout = result.IsTimeout,
            IsOutcomeUnknown = true
        };
    }

    private async Task<CommandAttempt> SendCommandAttemptAsync(
        RemoteCommand command,
        string requestId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + RemoteProtocol.Routes.Command)
        {
            Content = JsonContent(command, RemoteJsonContext.Default.RemoteCommand)
        };
        ApplyAuth(request);

        using var deadline = CreateDeadline(cancellationToken, timeout);
        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            var body = await ReadLimitedStringAsync(
                    response.Content,
                    RemoteProtocol.MaxCommandResponseJsonBytes,
                    deadline.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                return new CommandAttempt(new RemoteCommandResult
                {
                    Error = Strings.Get("NoLongerPaired"),
                    RequestId = requestId
                }, IsAuthoritative: true);
            }

            var result = JsonSerializer.Deserialize(body, RemoteJsonContext.Default.RemoteCommandResult);
            if (result is null)
            {
                return new CommandAttempt(new RemoteCommandResult
                {
                    Error = Strings.Get("UnreadableResponse"),
                    RequestId = requestId
                }, IsAuthoritative: false);
            }

            var echoedRequestId = result.RequestId;
            result.RequestId ??= requestId;
            return new CommandAttempt(
                result,
                IsAuthoritative: string.Equals(
                    echoedRequestId,
                    requestId,
                    StringComparison.Ordinal));
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            return new CommandAttempt(new RemoteCommandResult
            {
                Error = RequestTimeoutMessage,
                RequestId = requestId,
                IsTimeout = true
            }, IsAuthoritative: false);
        }
        catch (RemoteGatewaySignInException ex)
        {
            SetState(RemoteLinkState.GatewaySignInRequired, ex.Message);
            return new CommandAttempt(new RemoteCommandResult
            {
                Error = ex.Message,
                RequestId = requestId
            }, IsAuthoritative: false, IsGatewaySignInFailure: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CommandAttempt(new RemoteCommandResult
            {
                Error = Describe(ex),
                RequestId = requestId
            }, IsAuthoritative: false);
        }
    }

    private readonly record struct CommandAttempt(
        RemoteCommandResult Result,
        bool IsAuthoritative,
        bool IsGatewaySignInFailure = false);

    internal void MarkProtocolCompatibleForTests(
        int protocolVersion = RemoteProtocol.Version,
        bool scopedEvents = true,
        bool fileSuggestions = false,
        bool modelPins = false,
        bool explorerPictures = false,
        bool runOptions = false)
    {
        _compatibleBaseUrl = BaseUrl;
        _compatibleProtocolVersion = protocolVersion;
        _capabilities = new HashSet<string>(StringComparer.Ordinal);
        if (scopedEvents)
            _capabilities.Add(RemoteProtocol.Capabilities.ScopedEventsV1);
        if (fileSuggestions)
            _capabilities.Add(RemoteProtocol.Capabilities.FileSuggestionsV1);
        if (modelPins)
            _capabilities.Add(RemoteProtocol.Capabilities.ModelPinsV1);
        if (explorerPictures)
            _capabilities.Add(RemoteProtocol.Capabilities.ExplorerPicturesV1);
        if (runOptions)
            _capabilities.Add(RemoteProtocol.Capabilities.RunOptionsV1);
        _hasCompatibleBootstrap = true;
    }

    private static bool IsSupportedProtocol(int protocolVersion) =>
        RemoteProtocol.IsCompatibleVersion(protocolVersion);

    private bool IsCompatible(int version, List<string> capabilities) =>
        IsSupportedProtocol(version) && RemoteProtocol.HasRequiredCapabilities(capabilities)
        && (!IsDesktop || capabilities.Contains(RemoteProtocol.Capabilities.DevicesV1));

#if DEBUG
    /// <summary>The design preview has no PC to say what it supports, so it names the features it shows.</summary>
    internal void UsePreviewCapabilities(params string[] capabilities) => ApplyCapabilities(capabilities);
#endif

    /// <summary>
    /// What the PC supported when this phone last reached it, so the app opens looking as it did. Nothing is sent on its
    /// account: the handshake says what the PC supports now.
    /// </summary>
    internal void RestoreCapabilities(IEnumerable<string> capabilities)
    {
        if (!_hasCompatibleBootstrap)
            ApplyCapabilities(capabilities);
    }

    private void ApplyCapabilities(IEnumerable<string>? capabilities)
    {
        _capabilities = capabilities is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(
                capabilities.Where(static capability => !string.IsNullOrWhiteSpace(capability)),
                StringComparer.Ordinal);
    }

    private void InvalidateCompatibility(string baseUrl)
    {
        var matchesConfiguredHost = string.Equals(
            BaseUrl,
            baseUrl,
            StringComparison.OrdinalIgnoreCase);
        var matchesCompatibleHost = string.Equals(
            _compatibleBaseUrl,
            baseUrl,
            StringComparison.OrdinalIgnoreCase);
        if (!matchesConfiguredHost && !matchesCompatibleHost)
            return;

        _compatibleBaseUrl = null;
        _compatibleProtocolVersion = 0;
        ApplyCapabilities(null);
        _hasCompatibleBootstrap = false;
    }

    private string BuildEventsRoute(out long routeEpoch)
    {
        var subscription = Volatile.Read(ref _eventSubscription);
        var query = new List<string>
        {
            $"generation={subscription.Generation}",
            $"foreground={subscription.IsForeground.ToString().ToLowerInvariant()}",
            $"chats={subscription.IncludeChatList.ToString().ToLowerInvariant()}",
            $"library={subscription.IncludeLibrary.ToString().ToLowerInvariant()}",
            $"compact={subscription.CompactTranscript.ToString().ToLowerInvariant()}"
        };
        if (subscription.ChatId is { } chatId && chatId != Guid.Empty)
            query.Add($"chatId={chatId}");
        if (subscription.WindowId is { } windowId)
            query.Add($"windowId={windowId}");
        if (subscription.StreamIntervalMs > 0)
            query.Add($"streamMs={subscription.StreamIntervalMs}");
        if (subscription.CompactStatus)
            query.Add("compactStatus=true");
        if (subscription.ChatRowPatches)
            query.Add("rowPatches=true");
        if (subscription.IsChatCovered)
            query.Add("covered=true");
        if (subscription.ScopedPayloads)
            query.Add("scoped=true");
        if (subscription.LoadUnfilteredChatList)
            query.Add("loadChats=true");
        if (subscription.IncludeLaunchpad)
            query.Add("launchpad=true");
        if (subscription.OpenWork is { } openWork)
            query.Add($"work={Uri.EscapeDataString(string.Join(',', openWork))}");
        if (subscription.TranscriptInterest != RemoteTranscriptInterest.Latest)
            query.Add($"transcript={subscription.TranscriptInterest}");
        if (KnownSnapshotSections?.Invoke() is { Count: > 0 } known
            && RemoteProtocol.SnapshotSections.FormatKnown(known) is { Length: > 0 } knownQuery)
        {
            query.Add($"known={Uri.EscapeDataString(knownQuery)}");
        }

        lock (_subscriptionRequestGate)
        {
            _routeSubscription = subscription.Copy();
            _routeEpoch++;
            _postedSinceRoute = false;
            _confirmedSubscription = null;
            routeEpoch = _routeEpoch;
        }

        return $"{RemoteProtocol.Routes.Events}?{string.Join('&', query)}";
    }

    /// <summary>
    /// The stream's bootstrap proves the desktop registered it with the route's scope, unless an
    /// update was posted while it registered: that one may or may not have reached it.
    /// </summary>
    private void ConfirmRouteSubscription(long routeEpoch)
    {
        lock (_subscriptionRequestGate)
        {
            if (routeEpoch != _routeEpoch)
                return;

            _liveRouteEpoch = routeEpoch;
            _confirmedSubscription = _postedSinceRoute ? null : _routeSubscription?.Copy();
        }
    }

    private static RemoteEventSubscription CopySubscription(RemoteEventSubscription subscription) =>
        subscription.Copy();

    private bool TryStoreEventSubscription(RemoteEventSubscription subscription)
    {
        while (true)
        {
            var current = Volatile.Read(ref _eventSubscription);
            if (subscription.Generation < current.Generation)
                return false;

            var replacement = CopySubscription(subscription);
            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref _eventSubscription, replacement, current),
                    current))
            {
                if (current.IsForeground != replacement.IsForeground)
                    RearmSilenceDeadline();
                return true;
            }
        }
    }

    /// <summary>
    /// Downloads an announced file or a file attached to the user message at the given index.
    /// A host with a download store keeps it there unless
    /// <paramref name="preferLocalFile"/> asks for a file in this app's temporary folder, which a preview
    /// reads from.
    /// </summary>
    public Task<string?> DownloadProducedFileAsync(
        Guid chatId,
        Guid messageId,
        string fileName,
        CancellationToken cancellationToken,
        bool preferLocalFile = false,
        int? attachmentIndex = null)
    {
        var route = FileRoute(chatId, messageId, attachmentIndex);
        var desktop = preferLocalFile && IsDesktop && SupportsFilePreview;
        return DownloadFileAsync(desktop ? route + "&desktop=1" : route, chatId, messageId, fileName, preferLocalFile,
            cancellationToken, desktop ? RemoteProtocol.MaxDesktopPreviewBytes : RemoteProtocol.MaxDownloadBytes);
    }

    internal bool SupportsFilePreview => _capabilities.Contains(RemoteProtocol.Capabilities.FilePreviewV1);

    private static string FileRoute(Guid chatId, Guid id, int? index, bool workspace = false) =>
        $"{RemoteProtocol.Routes.File}?chatId={chatId}&{(workspace ? "workspaceFileId" : "messageId")}={id}"
        + (index is null ? "" : FormattableString.Invariant($"&attachmentIndex={index}"));

    internal Task<string?> DownloadWorkspaceFileAsync(Guid chatId, Guid id, string name, CancellationToken token)
    {
        var route = FileRoute(chatId, id, index: null, workspace: true);
        var desktop = IsDesktop && SupportsFilePreview;
        return DownloadFileAsync(desktop ? route + "&desktop=1" : route, chatId, id, name, preferLocalFile: true, token,
            desktop ? RemoteProtocol.MaxDesktopPreviewBytes : RemoteProtocol.MaxDownloadBytes);
    }

    internal Task<RemoteFileAssets?> ReadFileAssetsAsync(Guid chatId, Guid messageId, int? index, CancellationToken token, bool workspace = false) =>
        GetAsync(FileRoute(chatId, messageId, index, workspace) + "&assets=1", RemoteJsonContext.Default.RemoteFileAssets, token,
            isSideRequest: true);

    internal Task<string?> DownloadBrowserFileAsync(Guid chatId, RemoteBrowserDownload file, CancellationToken token) =>
        DownloadFileAsync($"{RemoteProtocol.Routes.BrowserDownload}?chatId={chatId}&id={file.Id}",
            chatId, file.Id, file.Name, preferLocalFile: true, token);

    private async Task<string?> DownloadFileAsync(string route, Guid chatId, Guid messageId, string fileName,
        bool preferLocalFile, CancellationToken cancellationToken, long maxBytes = RemoteProtocol.MaxDownloadBytes)
    {
        if (BaseUrl is not { Length: > 0 })
            return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + route);
        ApplyAuth(request);
        using var deadline = CreateDeadline(cancellationToken, _uploadDeadline);
        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await ReadLimitedStringAsync(
                        response.Content,
                        RemoteProtocol.MaxCommandResponseJsonBytes,
                        deadline.Token)
                    .ConfigureAwait(false);
                SetRequestFailure(DescribeHttpFailure(response, body));
                return null;
            }

            if (response.Content.Headers.ContentLength is { } declared
                && declared > maxBytes)
            {
                SetRequestFailure(Strings.Get("ProducedFileTooLarge"));
                return null;
            }

            var folder = Path.Combine(Path.GetTempPath(), "LumiMobile", "downloads");
            Directory.CreateDirectory(folder);
            var safeName = SafeDownloadFileName(fileName);
            var suffix = $"-{safeName}";
            if (preferLocalFile)
            {
                // The preview keeps the display name separately; the cache name must fit Android's byte limit.
                var extension = Path.GetExtension(safeName);
                suffix = extension.Length <= 16 ? extension : "";
            }
            var target = Path.Combine(folder, $"{Guid.NewGuid():N}{suffix}");

            await using var source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            if (_downloadStore is not null && !preferLocalFile)
            {
                return await _downloadStore.StoreAsync(
                        "produced-files",
                        $"{chatId:N}-{messageId:N}-{fileName}",
                        fileName,
                        response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                        source,
                        maxBytes,
                        deadline.Token)
                    .ConfigureAwait(false);
            }

            await using var destination = new FileStream(
                target,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.Asynchronous);
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            long total = 0;
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), deadline.Token)
                        .ConfigureAwait(false);
                    if (read == 0)
                        break;
                    total += read;
                    if (total > maxBytes)
                        throw new InvalidDataException(Strings.Get("ProducedFileDownloadLimit"));
                    await destination.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                destination.Close();
                File.Delete(target);
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return target;
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            SetState(RemoteLinkState.Error, RequestTimeoutMessage);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetExceptionFailure(ex);
            return null;
        }
    }

    public async Task<string?> DownloadMarkdownImageAsync(
        Guid chatId,
        Guid messageId,
        int imageIndex,
        string fileName,
        CancellationToken cancellationToken)
    {
        if (BaseUrl is not { Length: > 0 })
            return null;

        if (_downloadStore is not null)
        {
            return await DownloadMarkdownImageToStoreAsync(
                    chatId,
                    messageId,
                    imageIndex,
                    fileName,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var folder = PictureFolder;
        Directory.CreateDirectory(folder);
        var safeName = SafeDownloadFileName(fileName);
        var target = Path.Combine(
            folder,
            // By pairing: two PCs can hold copies of one chat, and a PC's pictures leave with it.
            $"{PhoneCopy.PictureFilesOf(Token ?? "")}{chatId:N}-{messageId:N}-{imageIndex}-{safeName}");
        if (TryUseCachedMarkdownImage(target))
            return target;

        using var deadline = CreateDeadline(cancellationToken, _uploadDeadline);
        try
        {
            await MarkdownImageDownloadGate
                .WaitAsync(deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            return null;
        }
        try
        {
            if (TryUseCachedMarkdownImage(target))
                return target;

            PruneMarkdownImageCache(
                folder,
                DateTime.UtcNow.AddDays(-1),
                MarkdownImageCacheByteLimit);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{BaseUrl}{RemoteProtocol.Routes.MarkdownImage}" +
                $"?chatId={chatId}&messageId={messageId}&imageIndex={imageIndex}");
            ApplyAuth(request);
            var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
            try
            {
                if (await ReadKeptPictureAsync(chatId, messageId, imageIndex).ConfigureAwait(false) is { } kept)
                {
                    await File.WriteAllBytesAsync(temporary, kept.Bytes, deadline.Token).ConfigureAwait(false);
                    File.Move(temporary, target, overwrite: true);
                    return target;
                }

                using var response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                    return null;
                }
                if (!response.IsSuccessStatusCode
                    || response.Content.Headers.ContentLength is > RemoteProtocol.MaxMarkdownImageBytes)
                {
                    return null;
                }

                await using var source = await response.Content
                    .ReadAsStreamAsync(deadline.Token)
                    .ConfigureAwait(false);
                await using var destination = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    64 * 1024,
                    FileOptions.Asynchronous);
                var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                long total = 0;
                try
                {
                    while (true)
                    {
                        var read = await source
                            .ReadAsync(buffer.AsMemory(0, buffer.Length), deadline.Token)
                            .ConfigureAwait(false);
                        if (read == 0)
                            break;
                        total += read;
                        if (total > RemoteProtocol.MaxMarkdownImageBytes)
                            return null;
                        await destination
                            .WriteAsync(buffer.AsMemory(0, read), deadline.Token)
                            .ConfigureAwait(false);
                    }
                }

                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await destination.FlushAsync(deadline.Token).ConfigureAwait(false);
                destination.Close();
                try
                {
                    File.Move(temporary, target);
                }
                catch (IOException) when (File.Exists(target))
                {
                    File.Delete(temporary);
                }
                PruneMarkdownImageCache(
                    folder,
                    DateTime.UtcNow.AddDays(-1),
                    MarkdownImageCacheByteLimit,
                    target);
                if (Pictures is { IsKept: true } && total <= PhoneCopy.MaxPictureBytes)
                {
                    Pictures.StorePicture(
                        PhoneCopy.PictureName(chatId, messageId, InlinePlace(imageIndex)),
                        response.Content.Headers.ContentType?.MediaType ?? "",
                        await File.ReadAllBytesAsync(target, deadline.Token).ConfigureAwait(false));
                }
                return target;
            }
            catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
            {
                return null;
            }
            catch (RemoteGatewaySignInException ex)
            {
                SetState(RemoteLinkState.GatewaySignInRequired, ex.Message);
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.TraceWarning($"[Mobile] Inline image download failed: {ex}");
                return null;
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        finally
        {
            MarkdownImageDownloadGate.Release();
        }
    }

    private async Task<string?> DownloadMarkdownImageToStoreAsync(
        Guid chatId,
        Guid messageId,
        int imageIndex,
        string fileName,
        CancellationToken cancellationToken)
    {
        var key = $"{chatId:N}-{messageId:N}-{imageIndex}";
        if (_downloadStore!.TryGet("markdown-images", key) is { Length: > 0 } cached)
            return cached;

        using var deadline = CreateDeadline(cancellationToken, _uploadDeadline);
        try
        {
            await MarkdownImageDownloadGate.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            return null;
        }

        try
        {
            if (_downloadStore.TryGet("markdown-images", key) is { Length: > 0 } stored)
                return stored;

            if (await ReadKeptPictureAsync(chatId, messageId, imageIndex).ConfigureAwait(false) is { } kept)
            {
                return await PresentAsync(kept.Bytes, kept.Tag.Length > 0 ? kept.Tag : "application/octet-stream")
                    .ConfigureAwait(false);
            }

            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{BaseUrl}{RemoteProtocol.Routes.MarkdownImage}" +
                $"?chatId={chatId}&messageId={messageId}&imageIndex={imageIndex}");
            ApplyAuth(request);
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                return null;
            }
            if (!response.IsSuccessStatusCode
                || response.Content.Headers.ContentLength is > RemoteProtocol.MaxMarkdownImageBytes)
            {
                return null;
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            var bytes = await ReadPictureBytesAsync(response.Content, deadline.Token).ConfigureAwait(false);
            if (bytes is null)
                return null;
            Pictures?.StorePicture(PhoneCopy.PictureName(chatId, messageId, InlinePlace(imageIndex)), contentType, bytes);
            return await PresentAsync(bytes, contentType).ConfigureAwait(false);

            async Task<string> PresentAsync(byte[] picture, string type)
            {
                using var content = new MemoryStream(picture, writable: false);
                return await _downloadStore.StoreAsync("markdown-images", key, fileName, type, content,
                    RemoteProtocol.MaxMarkdownImageBytes, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            return null;
        }
        catch (RemoteGatewaySignInException ex)
        {
            SetState(RemoteLinkState.GatewaySignInRequired, ex.Message);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning($"[Mobile] Inline image download failed: {ex}");
            return null;
        }
        finally
        {
            MarkdownImageDownloadGate.Release();
        }
    }

    private static string PictureFolder => Path.Combine(Path.GetTempPath(), "LumiMobile", "markdown-images");

    /// <summary>Deletes the files made for showing these pairings' pictures, which otherwise stay for a day.</summary>
    internal static void DeletePictureFiles(IEnumerable<string> pairingTokens)
    {
        if (!Directory.Exists(PictureFolder))
            return;

        foreach (var file in pairingTokens.SelectMany(token =>
                     Directory.EnumerateFiles(PictureFolder, PhoneCopy.PictureFilesOf(token) + "*")))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"[Mobile] A picture file could not be deleted: {ex.Message}");
            }
        }
    }

    private static string InlinePlace(int imageIndex) => string.Create(CultureInfo.InvariantCulture, $"inline\n{imageIndex}");

    private Task<PhoneCopyContent?> ReadKeptPictureAsync(Guid chatId, Guid messageId, int imageIndex) =>
        Pictures?.ReadPictureAsync(PhoneCopy.PictureName(chatId, messageId, InlinePlace(imageIndex)))
        ?? Task.FromResult<PhoneCopyContent?>(null);

    /// <summary>A picture's bytes, or null when it is larger than any the phone shows.</summary>
    private static async Task<byte[]?> ReadPictureBytesAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var picture = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    return picture.ToArray();
                if (picture.Length + read > RemoteProtocol.MaxMarkdownImageBytes)
                    return null;
                picture.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void ReleaseMarkdownImages(
        Guid chatId,
        Guid messageId,
        IReadOnlyList<RemoteInlineImage> images)
    {
        if (_downloadStore is null)
            return;

        foreach (var image in images)
        {
            _downloadStore.Release(
                "markdown-images",
                $"{chatId:N}-{messageId:N}-{image.Index}");
        }
    }

    /// <summary>
    /// The picture of one option in an answer's explorer: the PC finds it (the option's own image, else
    /// its link's preview), so the phone never reads the pages an answer links to. Null when it has none.
    /// </summary>
    public async Task<byte[]?> DownloadExplorerPictureAsync(
        Guid chatId,
        Guid messageId,
        string blockId,
        string itemId,
        CancellationToken cancellationToken)
    {
        if (BaseUrl is not { Length: > 0 } || !SupportsExplorerPictures)
            return null;

        var pictureName = PhoneCopy.PictureName(chatId, messageId, $"explorer\n{blockId}\n{itemId}");
        if (Pictures is { } pictures && await pictures.ReadPictureAsync(pictureName).ConfigureAwait(false) is { } kept)
            return kept.Bytes;

        using var deadline = CreateDeadline(cancellationToken, _uploadDeadline);
        try
        {
            // Pictures share the image downloads' slots, so they never crowd out the phone's other requests.
            await MarkdownImageDownloadGate.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{BaseUrl}{RemoteProtocol.Routes.ExplorerPicture}?chatId={chatId}&messageId={messageId}" +
                $"&blockId={Uri.EscapeDataString(blockId)}&itemId={Uri.EscapeDataString(itemId)}");
            ApplyAuth(request);
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                return null;
            }
            if (!response.IsSuccessStatusCode
                || response.Content.Headers.ContentLength is > RemoteProtocol.MaxMarkdownImageBytes)
            {
                return null;
            }

            var picture = await ReadPictureBytesAsync(response.Content, deadline.Token).ConfigureAwait(false);
            if (picture is not null)
                Pictures?.StorePicture(pictureName, response.Content.Headers.ContentType?.MediaType ?? "", picture);
            return picture;
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            return null;
        }
        catch (RemoteGatewaySignInException ex)
        {
            SetState(RemoteLinkState.GatewaySignInRequired, ex.Message);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning($"[Mobile] Explorer picture download failed: {ex}");
            return null;
        }
        finally
        {
            MarkdownImageDownloadGate.Release();
        }
    }

    private static bool TryUseCachedMarkdownImage(string path)
    {
        lock (MarkdownImageCacheSync)
        {
            try
            {
                if (!File.Exists(path))
                    return false;
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    internal static void PruneMarkdownImageCache(
        string folder,
        DateTime cutoffUtc,
        long maxBytes,
        string? preservedPath = null)
    {
        lock (MarkdownImageCacheSync)
        {
            List<FileInfo> files;
            try
            {
                files = Directory.EnumerateFiles(folder)
                    .Select(path => new FileInfo(path))
                    .Where(file => file.Exists)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            foreach (var file in files)
            {
                if (file.LastWriteTimeUtc >= cutoffUtc
                    || PathsEqual(file.FullName, preservedPath))
                {
                    continue;
                }

                TryDelete(file);
            }

            var retained = files
                .Where(file => file.Exists
                               && !file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => file.LastWriteTimeUtc)
                .ToList();
            var total = retained.Sum(file => file.Length);
            foreach (var file in retained)
            {
                if (total <= maxBytes)
                    break;
                if (PathsEqual(file.FullName, preservedPath))
                    continue;
                var length = file.Length;
                if (TryDelete(file))
                    total -= length;
            }
        }

        static bool PathsEqual(string path, string? other) =>
            other is not null
            && string.Equals(
                path,
                other,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal);

        static bool TryDelete(FileInfo file)
        {
            try
            {
                file.Delete();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Sends a file to the PC and returns where it landed, so a message can point Lumi at it.
    ///
    /// <para>Takes a <see cref="ReadOnlyMemory{T}"/> rather than an array so the caller's read buffer
    /// can be passed straight through; on a phone a needless copy of a 64 MB file is the difference
    /// between working and being killed by the OS.</para>
    /// </summary>
    public Task<RemoteUploadResponse> UploadAsync(
        string fileName,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken) =>
        UploadToAsync(RemoteProtocol.Routes.Upload, fileName, content, cancellationToken);

    internal Task<RemoteUploadResponse> UploadBrowserFileAsync(Guid chatId, Guid field, string fileName,
        ReadOnlyMemory<byte> content, CancellationToken token) =>
        UploadToAsync($"{RemoteProtocol.Routes.Upload}?chatId={chatId}&browserField={field}", fileName, content, token);

    private async Task<RemoteUploadResponse> UploadToAsync(string route, string fileName, ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        if (BaseUrl is not { Length: > 0 })
            return new RemoteUploadResponse { Error = Strings.Get("NotConnectedToDesktop") };

        if (content.Length > RemoteProtocol.MaxUploadBytes)
            return new RemoteUploadResponse { Error = Strings.Get("FileTooLargeToSend") };

        using var deadline = CreateDeadline(cancellationToken, _uploadDeadline);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + route)
            {
                Content = new ReadOnlyMemoryContent(content)
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Headers.TryAddWithoutValidation(
                RemoteProtocol.UploadFileNameHeader,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.GetFileName(fileName))));
            ApplyAuth(request);

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            var body = await ReadLimitedStringAsync(
                    response.Content,
                    RemoteProtocol.MaxCommandResponseJsonBytes,
                    deadline.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                return new RemoteUploadResponse { Error = Strings.Get("NoLongerPaired") };
            }

            return JsonSerializer.Deserialize(body, RemoteJsonContext.Default.RemoteUploadResponse)
                   ?? new RemoteUploadResponse { Error = Strings.Get("UnreadableResponse") };
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            return new RemoteUploadResponse { Error = RequestTimeoutMessage };
        }
        catch (RemoteGatewaySignInException ex)
        {
            SetState(RemoteLinkState.GatewaySignInRequired, ex.Message);
            return new RemoteUploadResponse { Error = ex.Message };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RemoteUploadResponse { Error = Describe(ex) };
        }
    }

    /// <summary>
    /// Sends a piece of a dictation: the audio recorded since the last piece (<see cref="RemoteVoice"/>). The PC
    /// transcribes while the user speaks, so only the last piece waits: for the words still being said.
    /// </summary>
    public async Task<RemoteVoiceResult> SendVoiceAsync(
        Guid session,
        int sequence,
        ReadOnlyMemory<byte> audio,
        bool final,
        CancellationToken cancellationToken)
    {
        if (BaseUrl is not { Length: > 0 })
            return new RemoteVoiceResult { IsUnreachable = true, Message = Strings.Get("NotConnectedToDesktop") };

        var query = $"{RemoteVoice.Query.Session}={session:N}&{RemoteVoice.Query.Sequence}="
                    + sequence.ToString(CultureInfo.InvariantCulture)
                    + (final ? $"&{RemoteVoice.Query.Final}=1" : "");
        using var deadline = CreateDeadline(cancellationToken, final ? VoiceFinishDeadline : _requestDeadline);
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post, $"{BaseUrl}{RemoteProtocol.Routes.Voice}?{query}")
            {
                Content = new ReadOnlyMemoryContent(audio)
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            ApplyAuth(request);

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            var body = await ReadLimitedStringAsync(
                    response.Content,
                    RemoteProtocol.MaxCommandResponseJsonBytes,
                    deadline.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                return new RemoteVoiceResult { Error = RemoteVoice.Errors.Failed, Message = Strings.Get("NoLongerPaired") };
            }
            if (!response.IsSuccessStatusCode)
                return new RemoteVoiceResult { IsUnreachable = true, Message = DescribeHttpFailure(response, body) };

            return JsonSerializer.Deserialize(body, RemoteJsonContext.Default.RemoteVoiceResult)
                   ?? new RemoteVoiceResult { IsUnreachable = true, Message = Strings.Get("UnreadableResponse") };
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            return new RemoteVoiceResult { IsUnreachable = true, Message = RequestTimeoutMessage };
        }
        catch (RemoteGatewaySignInException ex)
        {
            SetState(RemoteLinkState.GatewaySignInRequired, ex.Message);
            return new RemoteVoiceResult { IsUnreachable = true, Message = ex.Message };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RemoteVoiceResult { IsUnreachable = true, Message = Describe(ex) };
        }
    }

    /// <summary>Tells the PC to throw a dictation away. Best effort: a PC that doesn't hear forgets it soon anyway.</summary>
    public async Task CancelVoiceAsync(Guid session, CancellationToken cancellationToken)
    {
        if (BaseUrl is not { Length: > 0 })
            return;

        using var deadline = CreateDeadline(cancellationToken, _requestDeadline);
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{BaseUrl}{RemoteProtocol.Routes.Voice}?{RemoteVoice.Query.Session}={session:N}&{RemoteVoice.Query.Cancel}=1")
            {
                Content = new ReadOnlyMemoryContent(ReadOnlyMemory<byte>.Empty)
            };
            ApplyAuth(request);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceInformation($"[Mobile] The PC didn't hear that a dictation was discarded: {ex.Message}");
        }
    }

    /// <summary>Starts (or restarts) the push subscription. Safe to call repeatedly.</summary>
    public Task StartEventStreamAsync(RemoteEventSubscription? subscription = null) =>
        StartEventStreamAsync(subscription, skippedHandshake: false);

    internal Task StartEventStreamAsync(RemoteEventSubscription? subscription, bool skippedHandshake) =>
        StartEventStreamCoreAsync(subscription, expectedGeneration: null, skippedHandshake);

    private async Task StartEventStreamCoreAsync(
        RemoteEventSubscription? subscription,
        long? expectedGeneration,
        bool skippedHandshake = false)
    {
        await _streamGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;

            if (expectedGeneration is { } expected)
            {
                if (!_streamDesired || expected != _streamGeneration)
                    return;
            }
            else
            {
                _streamDesired = true;
                _streamGeneration++;
            }
            await StopEventStreamCoreAsync().ConfigureAwait(false);

            if (BaseUrl is not { Length: > 0 } || Token is not { Length: > 0 })
                return;

            if (subscription is not null)
                TryStoreEventSubscription(subscription);
            _streamCts = new CancellationTokenSource();

            // Capture the token before handing it to the pump: the lambda must not read the field,
            // which a concurrent Stop/Dispose nulls out from under it.
            var token = _streamCts.Token;
            _streamTask = Task.Run(() => RunEventStreamAsync(token, skippedHandshake));
        }
        finally
        {
            _streamGate.Release();
        }
    }

    internal void StageEventSubscription(RemoteEventSubscription subscription) =>
        TryStoreEventSubscription(subscription);

    public Task UpdateEventSubscriptionAsync(
        RemoteEventSubscription subscription,
        CancellationToken cancellationToken = default) =>
        UpdateEventSubscriptionAsync(subscription, cancellationToken, restartOnFailure: true);

    internal async Task<bool> UpdateEventSubscriptionAsync(
        RemoteEventSubscription subscription,
        CancellationToken cancellationToken,
        bool restartOnFailure)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (!TryStoreEventSubscription(subscription))
            return true; // A newer scope already owns the update.
        var streamGeneration = Volatile.Read(ref _streamGeneration);
        if (!_hasCompatibleBootstrap
            || !SupportsScopedEvents
            || BaseUrl is not { Length: > 0 }
            || Token is not { Length: > 0 })
        {
            return false;
        }

        // Repeating a scope the desktop's registered stream already holds only wakes both radios.
        // A scope sent before that stream is registered, or one whose request may not have been
        // applied, is not trusted; while this request travels, nothing is, so a quick return to the
        // previous scope is sent too. Generations stay monotonic either way.
        long sentRouteEpoch;
        bool sentToLiveStream;
        lock (_subscriptionRequestGate)
        {
            if (_confirmedSubscription is { } confirmed && confirmed.HasSameScope(subscription))
                return true;
            _confirmedSubscription = null;
            _postedSinceRoute = true;
            sentRouteEpoch = _routeEpoch;
            sentToLiveStream = _liveRouteEpoch == _routeEpoch;
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            BaseUrl + RemoteProtocol.Routes.Subscription)
        {
            Content = JsonContent(subscription, RemoteJsonContext.Default.RemoteEventSubscription)
        };
        ApplyAuth(request);
        using var deadline = CreateDeadline(cancellationToken, _requestDeadline);
        var restartStream = false;
        var delivered = false;
        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                Trace.TraceWarning($"[Mobile] Subscription update failed: {(int)response.StatusCode}");
                restartStream = true;
            }
            else
            {
                delivered = true;
            }
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            Trace.TraceWarning("[Mobile] Subscription update timed out.");
            restartStream = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (RemoteGatewaySignInException ex)
        {
            SetState(RemoteLinkState.GatewaySignInRequired, ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning($"[Mobile] Subscription update failed: {ex.Message}");
            restartStream = true;
        }
        finally
        {
            lock (_subscriptionRequestGate)
            {
                if (sentRouteEpoch == _routeEpoch
                         && subscription.Generation == Volatile.Read(ref _eventSubscription).Generation)
                {
                    // Only the newest scope is confirmed: the desktop ignores older generations, so an
                    // older request answered while a newer one travels says nothing about its scope.
                    _confirmedSubscription = delivered && sentToLiveStream && _liveRouteEpoch == sentRouteEpoch
                        ? subscription.Copy()
                        : null;
                }
            }
        }

        if (restartOnFailure && restartStream && !cancellationToken.IsCancellationRequested && !_disposed && _streamDesired)
        {
            var latest = Volatile.Read(ref _eventSubscription);
            if (latest.Generation == subscription.Generation)
            {
                await StartEventStreamCoreAsync(latest, streamGeneration)
                    .ConfigureAwait(false);
            }
        }

        return delivered;
    }

    public Task StopEventStreamAsync() => StopEventStreamAsync(expected: null);

    internal Task<bool> TryStopSilentEventStreamAsync(long routeEpoch, long frameCount) =>
        StopEventStreamAsync((routeEpoch, frameCount));

    private async Task<bool> StopEventStreamAsync((long RouteEpoch, long FrameCount)? expected)
    {
        await _streamGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return false;

            Task stop;
            if (expected is { } probe)
            {
                lock (_subscriptionRequestGate)
                {
                    if (!IsEventStreamActive || _routeEpoch != probe.RouteEpoch)
                        return false;
                    // A frame from the kept stream proves liveness, not that the gateway let
                    // the foreground subscription through. Replace that route without replaying the POST.
                    if (State != RemoteLinkState.GatewaySignInRequired
                        && (State != RemoteLinkState.Connected || ReceivedFrameCount != probe.FrameCount))
                        return false;

                    // Begin cancellation while route creation is excluded, so the probe can only
                    // stop the kept stream, never an attempt the pump already started in its place.
                    stop = StopDesiredStreamAsync();
                }
            }
            else
            {
                stop = StopDesiredStreamAsync();
            }

            await stop.ConfigureAwait(false);
            lock (_subscriptionRequestGate)
            {
                _confirmedSubscription = null;
                _liveRouteEpoch = -1;
            }
            SetState(RemoteLinkState.Disconnected, null);
            return true;
        }
        finally
        {
            _streamGate.Release();
        }
    }

    private Task StopDesiredStreamAsync()
    {
        _streamDesired = false;
        _streamGeneration++;
        return StopEventStreamCoreAsync();
    }

    private async Task StopEventStreamCoreAsync()
    {
        var cts = _streamCts;
        var task = _streamTask;
        _streamCts = null;
        _streamTask = null;

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already torn down by a concurrent stop.
            }
        }

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }

        // Dispose only after the pump has exited: the in-flight HTTP request holds a registration on
        // this source's token, and disposing underneath it throws ObjectDisposedException.
        cts?.Dispose();
    }

    private async Task RunEventStreamAsync(CancellationToken cancellationToken, bool skippedHandshake)
    {
        var failures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            var connected = false;
            try
            {
                SetState(RemoteLinkState.Connecting, null);
                await PumpEventsAsync(
                        () =>
                        {
                            connected = true;
                            Stats.RecordStreamConnected();
                            ReconnectPolicy.OnConnected();
                        },
                        cancellationToken,
                        firstAttempt: skippedHandshake && failures == 0)
                    .ConfigureAwait(false);

                // A clean end-of-stream means the desktop closed the connection: reconnect promptly.
                SetState(RemoteLinkState.Disconnected, Strings.Get("ConnectionClosed"));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                return;
            }
            catch (RemoteGatewaySignInException ex)
            {
                SetState(RemoteLinkState.GatewaySignInRequired, ex.Message);
                return;
            }
            catch (RemoteProtocolMismatchException ex)
            {
                // Retrying cannot change the desktop's version; wait for a resume or Retry instead.
                SetState(RemoteLinkState.Error, ex.Message, requiresUpdate: true);
                return;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[Mobile] Event stream failed: {ex.Message}");
                Stats.RecordStreamFailed();
                SetState(RemoteLinkState.Error, Describe(ex));
            }

            // A connection that reached Live starts a new streak: its first retry is the quickest.
            failures = connected ? 1 : failures + 1;
            var delay = ReconnectPolicy.NextDelay(failures);
            if (delay is null)
                SetState(RemoteLinkState.Offline, StateMessage);

            try
            {
                await ReconnectPolicy.WaitAsync(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task PumpEventsAsync(Action onBootstrap, CancellationToken cancellationToken, bool firstAttempt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + BuildEventsRoute(out var routeEpoch));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        ApplyAuth(request);

        using var connectionDeadline = CreateDeadline(cancellationToken, _requestDeadline);
        var frames = new RemoteEventFrame.Reader();
        var awaitingBootstrapSnapshot = true;
        try
        {
            using var response = await SendForHeadersAsync(request, connectionDeadline.Token, firstAttempt)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new UnauthorizedAccessException();
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(connectionDeadline.Token)
                .ConfigureAwait(false);
            await ReadEventLinesAsync(stream, ConsumeLine, connectionDeadline.Token).ConfigureAwait(false);
            connectionDeadline.Token.ThrowIfCancellationRequested();
            if (awaitingBootstrapSnapshot)
                throw new InvalidDataException(Strings.Get("ConnectionClosedBeforeBootstrap"));
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, connectionDeadline))
        {
            throw new TimeoutException(RequestTimeoutMessage);
        }

        void ConsumeLine(string line)
        {
            if (frames.Push(line) is not { } frame)
                return;

            Interlocked.Exchange(ref _lastFrameTimestamp, _time.GetTimestamp());
            Interlocked.Increment(ref _receivedFrameCount);
            Stats.RecordFrame(frame.Event, frame.Data.Length);
            if (frame.Event == RemoteProtocol.Events.Ping)
                PhoneTunnel?.MaintainAccess();
            if (awaitingBootstrapSnapshot)
            {
                if (frame.Event != RemoteProtocol.Events.Snapshot
                    || JsonSerializer.Deserialize(
                           frame.Data,
                           RemoteJsonContext.Default.RemoteSnapshot) is not { } snapshot
                    || snapshot.IsPartial)
                {
                    _hasCompatibleBootstrap = false;
                    throw new InvalidDataException(Strings.Get("InvalidBootstrap"));
                }

                if (!IsCompatible(snapshot.ProtocolVersion, snapshot.Capabilities))
                {
                    InvalidateCompatibility(BaseUrl ?? "");
                    throw new RemoteProtocolMismatchException(
                        Strings.Get("ProtocolRequired", RemoteProtocol.Version));
                }

                // Headers alone don't prove the connection works. Only a valid bootstrap ends the
                // connection deadline; from then on the stream uses its normal silence deadline.
                connectionDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                _compatibleBaseUrl = BaseUrl;
                _compatibleProtocolVersion = snapshot.ProtocolVersion;
                ApplyCapabilities(snapshot.Capabilities);
                _hasCompatibleBootstrap = true;
                awaitingBootstrapSnapshot = false;
                Stats.RecordBootstrap(snapshot.UnchangedSections?.Count ?? 0);
                ConfirmRouteSubscription(routeEpoch);
                SetState(RemoteLinkState.Connected, null);
                onBootstrap();
                StreamFrameReceived?.Invoke(frame, true);
                FrameReceived?.Invoke(frame);
                return;
            }

            StreamFrameReceived?.Invoke(frame, false);
            FrameReceived?.Invoke(frame);
        }
    }

    private async Task ReadEventLinesAsync(
        Stream stream,
        Action<string> consumeLine,
        CancellationToken cancellationToken,
        TimeSpan? fixedSilenceDeadline = null)
    {
        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 16 * 1024,
            leaveOpen: true);
        var buffer = ArrayPool<char>.Shared.Rent(4096);
        var line = new StringBuilder();
        // One silence timer per stream, re-armed before each read, instead of a new linked source
        // and timer for every chunk of a busy stream.
        using var silence = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, silence.Token);
        // A fixed deadline belongs to a stream of its own; only the live stream follows the subscription.
        if (fixedSilenceDeadline is null)
        {
            lock (_subscriptionRequestGate)
                _silenceDeadline = silence;
        }
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                silence.CancelAfter(fixedSilenceDeadline ?? SilenceDeadline);
                int read;
                try
                {
                    read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), deadline.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(Strings.Get("LiveConnectionTimeout"));
                }

                if (read == 0)
                    break;

                for (var index = 0; index < read; index++)
                {
                    var character = buffer[index];
                    if (character == '\n')
                    {
                        if (line.Length > 0 && line[^1] == '\r')
                            line.Length--;
                        var text = line.ToString();
                        if (Encoding.UTF8.GetByteCount(text) > RemoteProtocol.MaxSseLineBytes)
                            throw new InvalidDataException(Strings.Get("SseLineTooLarge"));
                        consumeLine(text);
                        line.Clear();
                        continue;
                    }

                    if (line.Length >= RemoteProtocol.MaxSseLineBytes)
                        throw new InvalidDataException(Strings.Get("SseLineTooLarge"));
                    line.Append(character);
                }
            }

            if (line.Length > 0)
                throw new InvalidDataException(Strings.Get("SseLineUnterminated"));
        }
        finally
        {
            lock (_subscriptionRequestGate)
            {
                if (ReferenceEquals(_silenceDeadline, silence))
                    _silenceDeadline = null;
            }

            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The desktop pings a foreground phone every minute, so silence means a dead link. It writes
    /// nothing to a backgrounded phone on purpose; that silence must not end a kept stream.
    /// </summary>
    private TimeSpan SilenceDeadline =>
        Volatile.Read(ref _eventSubscription).IsForeground ? EventSilenceDeadline : Timeout.InfiniteTimeSpan;

    /// <summary>
    /// Opens the notification stream (<see cref="RemoteProtocol.Routes.Notifications"/>) and reads it
    /// until it ends. <paramref name="opened"/> runs once the desktop accepted it; frames arrive off the
    /// UI thread. A stream silent past <see cref="RemoteProtocol.NotificationSilenceDeadline"/> is
    /// treated as dead.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">This phone is no longer paired.</exception>
    /// <exception cref="RemoteNotificationsUnsupportedException">The PC's Lumi has no notification stream.</exception>
    public async Task ReadNotificationStreamAsync(
        Action<RemoteEventFrame> onFrame,
        Action? opened,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        if (BaseUrl is not { Length: > 0 } baseUrl || Token is not { Length: > 0 })
            throw new UnauthorizedAccessException();

        using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + RemoteProtocol.Routes.Notifications);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        ApplyAuth(request);

        using var connectionDeadline = CreateDeadline(cancellationToken, _requestDeadline);
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectionDeadline.Token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException();
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new RemoteNotificationsUnsupportedException();
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(connectionDeadline.Token).ConfigureAwait(false);
        connectionDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
        opened?.Invoke();
        var frames = new RemoteEventFrame.Reader();
        await ReadEventLinesAsync(
                stream,
                line =>
                {
                    if (frames.Push(line) is { } frame)
                    {
                        if (frame.Event == RemoteProtocol.Events.Ping)
                            PhoneTunnel?.MaintainAccess();
                        onFrame(frame);
                    }
                },
                cancellationToken,
                RemoteProtocol.NotificationSilenceDeadline)
            .ConfigureAwait(false);
    }

    private void RearmSilenceDeadline()
    {
        lock (_subscriptionRequestGate)
        {
            try
            {
                _silenceDeadline?.CancelAfter(SilenceDeadline);
            }
            catch (ObjectDisposedException)
            {
                // The stream ended while the subscription changed.
            }
        }
    }

    private async Task<T?> GetAsync<T>(
        string route, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken, Action? notFound = null, bool isSideRequest = false)
    {
        if (BaseUrl is not { Length: > 0 })
            return default;

        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + route);
        ApplyAuth(request);
        return await SendJsonAsync(request, typeInfo, cancellationToken, notFound: notFound, isSideRequest: isSideRequest).ConfigureAwait(false);
    }

    // After sleep a request can sit on a dead path even though a new connection would work.
    // Only shorten the first wait for headers, never the bootstrap body or the next attempt.
    // The browser may be restoring its gateway session before returning headers.
    private async Task<HttpResponseMessage> SendForHeadersAsync(
        HttpRequestMessage request, CancellationToken cancellationToken, bool firstAttempt)
    {
        // Only the desktop runs the tunnel CLI here. A paired phone already has its grant.
        if (!firstAttempt || OperatingSystem.IsBrowser() || _requestDeadline <= OpeningResponseDeadline
            || IsDesktop && request.RequestUri is { } uri && RemoteTunnelSignIn.IsOrigin(uri.GetLeftPart(UriPartial.Authority)))
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

        using var budget = new CancellationTokenSource(OpeningResponseDeadline, _time);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, opening.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, budget))
        {
            Trace.TraceWarning($"[Mobile] No response headers on first {request.RequestUri?.AbsolutePath} attempt.");
            throw new TimeoutException(RequestTimeoutMessage);
        }
    }

    /// <param name="isSideRequest">Its failure says nothing about the live connection, which stays as it is.</param>
    private async Task<T?> SendJsonAsync<T>(
        HttpRequestMessage request,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken,
        bool firstAttempt = false,
        Action? notFound = null,
        bool isSideRequest = false,
        TimeSpan? timeout = null)
    {
        using var deadline = CreateDeadline(cancellationToken, timeout ?? _requestDeadline);
        try
        {
            using var response = await SendForHeadersAsync(request, deadline.Token, firstAttempt)
                .ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                SetState(RemoteLinkState.Unauthorized, Strings.Get("NoLongerPaired"));
                return default;
            }

            var body = await ReadLimitedStringAsync(
                    response.Content,
                    GetResponseLimit(request.RequestUri?.AbsolutePath),
                    deadline.Token)
                .ConfigureAwait(false);
            Stats.RecordResponseBytes(request.RequestUri?.AbsolutePath ?? "", body.Length);
            if (!response.IsSuccessStatusCode)
            {
                // A tunnel answers 404 too, for a PC it can't reach; that says nothing about what the PC has.
                if (response.StatusCode == HttpStatusCode.NotFound
                    && response.Headers.Contains(RemoteProtocol.ServerResponseHeader))
                    notFound?.Invoke();
                SetRequestFailure(DescribeHttpFailure(response, body));
                return default;
            }

            if (State == RemoteLinkState.Connected)
                StateMessage = null;
            return JsonSerializer.Deserialize(body, typeInfo);
        }
        catch (OperationCanceledException) when (IsDeadlineCancellation(cancellationToken, deadline))
        {
            if (State == RemoteLinkState.Connected)
                StateMessage = RequestTimeoutMessage;
            else
                SetState(RemoteLinkState.Error, RequestTimeoutMessage);
            return default;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (isSideRequest && ex is not RemoteGatewaySignInException)
                SetRequestFailure(Describe(ex));
            else
                SetExceptionFailure(ex);
            return default;
        }
    }

    private static readonly HttpRequestOptionsKey<Guid> ExpectedHost = new("Lumi.ExpectedHost");

    private void ApplyAuth(HttpRequestMessage request)
    {
        if (Token is { Length: > 0 } token)
        {
            if (request.RequestUri is not { } uri || uri.GetLeftPart(UriPartial.Authority) != new Uri(BaseUrl!).GetLeftPart(UriPartial.Authority))
                throw new InvalidOperationException(Strings.Get("InvalidPcAddress"));
            if (PairedHostId is { } hostId && MayReachAnotherComputer(uri))
                request.Options.Set(ExpectedHost, hostId);
            request.Headers.TryAddWithoutValidation(RemoteProtocol.DeviceTokenHeader, token);
        }
    }

    /// <summary>
    /// A new connection to a LAN address, which the network may have handed to another computer. Tailscale and
    /// HTTPS addresses stay with their computer, and a browser only ever talks to the one that served its page.
    /// </summary>
    private bool MayReachAnotherComputer(Uri address) =>
        !OperatingSystem.IsBrowser() && address.Scheme == Uri.UriSchemeHttp
        && IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip) && !RemoteProtocol.IsTailscaleAddress(ip)
        && (State != RemoteLinkState.Connected || address.AbsolutePath is RemoteProtocol.Routes.Hello
            or RemoteProtocol.Routes.Events or RemoteProtocol.Routes.Notifications);

    private static StringContent JsonContent<T>(T value, JsonTypeInfo<T> typeInfo) =>
        new(JsonSerializer.Serialize(value, typeInfo), Encoding.UTF8, "application/json");

    internal static async Task<string> ReadLimitedStringAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } declared && declared > maxBytes)
            throw new InvalidDataException(Strings.Get("ResponseProtocolLimit", maxBytes));

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream(Math.Min(maxBytes, 64 * 1024));
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;
                if (output.Length + read > maxBytes)
                    throw new InvalidDataException(Strings.Get("ResponseProtocolLimit", maxBytes));
                output.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int GetResponseLimit(string? path) => path switch
    {
        RemoteProtocol.Routes.Hello or RemoteProtocol.Routes.Pair => RemoteProtocol.MaxHandshakeJsonBytes,
        RemoteProtocol.Routes.Snapshot => RemoteProtocol.MaxSnapshotJsonBytes,
        RemoteProtocol.Routes.Chats => RemoteProtocol.MaxChatsJsonBytes,
        RemoteProtocol.Routes.LibraryItem => RemoteProtocol.MaxLibraryItemJsonBytes,
        RemoteProtocol.Routes.FileSuggestions => RemoteProtocol.MaxFileSuggestionsJsonBytes,
        RemoteProtocol.Routes.File => RemoteFileAssets.MaxJsonBytes,
        RemoteProtocol.Routes.PromptCompletion => RemotePromptCompletion.MaxJsonBytes,
        RemoteProtocol.Routes.GitChanges or RemoteProtocol.Routes.GitDiff => RemoteProtocol.MaxGitJsonBytes,
        RemoteProtocol.Routes.ChatDetails => RemoteProtocol.MaxChatDetailsJsonBytes,
        RemoteProtocol.Routes.Sources => RemoteProtocol.MobileTranscriptJsonByteLimit,
        // An opened fold holds as much of a turn as a transcript can.
        RemoteProtocol.Routes.Transcript or RemoteProtocol.Routes.Activity => RemoteProtocol.MobileTranscriptJsonByteLimit + 64 * 1024,
        _ => RemoteProtocol.MaxCommandResponseJsonBytes
    };

    private static string SafeDownloadFileName(string fileName)
    {
        var leaf = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(leaf))
            return "lumi-file";

        var invalid = Path.GetInvalidFileNameChars();
        return new string(leaf.Select(character => invalid.Contains(character) ? '_' : character).ToArray());
    }

    private sealed class ReadOnlyMemoryContent(ReadOnlyMemory<byte> content) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(content).AsTask();

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken) =>
            stream.WriteAsync(content, cancellationToken).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = content.Length;
            return true;
        }

    }

    private sealed class RouteGuardHandler(
        HttpMessageHandler innerHandler,
        IRemoteRouteVerifier routeVerifier,
        RemoteTransportStats stats) : DelegatingHandler(innerHandler)
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri is { } uri)
            {
                RemoteRouteSecurity.EnsureTrusted(uri, routeVerifier);
                stats.RecordRequest(uri.AbsolutePath);
                if (request.Options.TryGetValue(ExpectedHost, out var hostId))
                    return SendToKnownComputerAsync(request, hostId, cancellationToken);
            }

            return base.SendAsync(request, cancellationToken);
        }

        // Asks who answers before sending the stored pairing there. This catches an address that moved
        // to another Lumi; it does not protect against someone listening on an untrusted LAN.
        private async Task<HttpResponseMessage> SendToKnownComputerAsync(
            HttpRequestMessage request, Guid hostId, CancellationToken cancellationToken)
        {
            using var probe = new HttpRequestMessage(HttpMethod.Get, new Uri(request.RequestUri!, RemoteProtocol.Routes.Hello));
            stats.RecordRequest(RemoteProtocol.Routes.Hello);
            using var reply = await base.SendAsync(probe, cancellationToken).ConfigureAwait(false);
            reply.EnsureSuccessStatusCode();
            var body = await ReadLimitedStringAsync(reply.Content, RemoteProtocol.MaxHandshakeJsonBytes, cancellationToken)
                .ConfigureAwait(false);
            if (JsonSerializer.Deserialize(body, RemoteJsonContext.Default.RemoteHello)?.HostId != hostId)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { RequestMessage = request };
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private static CancellationTokenSource CreateDeadline(
        CancellationToken cancellationToken,
        TimeSpan deadline)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(deadline);
        return linked;
    }

    private static bool IsDeadlineCancellation(
        CancellationToken callerToken,
        CancellationTokenSource deadline) =>
        !callerToken.IsCancellationRequested && deadline.IsCancellationRequested;

    private void SetState(RemoteLinkState state, string? message, bool requiresUpdate = false)
    {
        if (State == state && StateMessage == message && RequiresUpdate == requiresUpdate)
            return;

        State = state;
        StateMessage = message;
        RequiresUpdate = requiresUpdate;
        StateChanged?.Invoke(state, message);
    }

    private void SetExceptionFailure(Exception exception) =>
        SetState(
            exception is RemoteGatewaySignInException
                ? RemoteLinkState.GatewaySignInRequired
                : RemoteLinkState.Error,
            Describe(exception));

    private void SetRequestFailure(string message)
    {
        // A route-level 404/500 does not mean the live SSE transport disconnected. Preserve the
        // healthy link state while still exposing the request error to the caller/state machine.
        if (State == RemoteLinkState.Connected)
        {
            StateMessage = message;
            return;
        }

        SetState(RemoteLinkState.Error, message);
    }

    private string Describe(Exception ex) => ex switch
    {
        RemoteGatewaySignInException => ex.Message,
        HttpRequestException when PhoneTunnel is { IsPaired: true } => Strings.Get("CantReachHost", Strings.Get("YourPc")),
        HttpRequestException => Strings.Get("CantReachLumi"),
        TaskCanceledException => RequestTimeoutMessage,
        _ => ex.Message
    };

    private static string DescribeHttpFailure(HttpResponseMessage response, string body)
    {
        try
        {
            if (JsonSerializer.Deserialize(
                    body,
                    RemoteJsonContext.Default.RemoteCommandResult) is { Error.Length: > 0 } error)
            {
                return RemoteProtocol.TruncateForMobile(
                           error.Error,
                           RemoteProtocol.MobileStatusTextLimit)
                       ?? error.Error;
            }
        }
        catch (JsonException)
        {
            // Fall through to the status-based message.
        }

        var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase)
            ? ""
            : $" ({response.ReasonPhrase})";
        return Strings.Get("HttpResponseError", (int)response.StatusCode, reason);
    }

    public async ValueTask DisposeAsync()
    {
        await _streamGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;

            _disposed = true;
            await StopEventStreamCoreAsync().ConfigureAwait(false);
            SetState(RemoteLinkState.Disconnected, null);
        }
        finally
        {
            _streamGate.Release();
        }

        // A caller should cancel its lifetime first (MobileShell does), but wait for the guarded
        // deserialize boundary before disposing HttpClient so teardown cannot race an active read.
        await _transcriptGate.WaitAsync().ConfigureAwait(false);
        _transcriptGate.Release();

        _http.Dispose();
    }
}
