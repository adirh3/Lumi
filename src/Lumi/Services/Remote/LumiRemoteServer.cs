using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Services.Remote;

/// <summary>
/// Exposes this Lumi desktop to the Lumi mobile app over the local network.
/// </summary>
/// <remarks>
/// Security model, in order of defence:
/// <list type="number">
/// <item>Opt-in. The listener only starts when <see cref="UserSettings.RemoteAccessEnabled"/> is on.</item>
/// <item>Pairing. The owner allows a request, or a device presents the short-lived code or phone
/// invitation shown on this screen, once, for a long-lived random token.</item>
/// <item>Token auth. Every non-handshake request needs that token, compared in constant time.</item>
/// <item>User-selected transport. Tailscale sockets are verified against the local Tailscale
/// interface; private-LAN callers are accepted only after the user selects Local Wi-Fi.</item>
/// </list>
/// </remarks>
public sealed partial class LumiRemoteServer : IAsyncDisposable
{
    internal const int MaxTrackedCommandRequestsPerDevice = 512;
    internal const int MaxTrackedCommandRequestsTotal = 4096;
    internal static readonly TimeSpan MobileUploadRetention = TimeSpan.FromDays(7);
    internal static readonly TimeSpan CommandResultRetention = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan IncompleteCommandRetention = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan NetworkChangeRefreshDelay = TimeSpan.FromMilliseconds(750);

    private readonly DataStore _dataStore;
    private readonly RemoteWorkCards _workCards;
    private readonly RemoteFinishedTurns _finishedTurns;
    private readonly MainViewModel _main;
    private readonly RemoteCommandRouter _router;
    private readonly RemoteHttpListener _listener;
    private readonly RemoteWebAppHandler _webApp;
    private readonly RemoteDevTunnelHost _devTunnel = new();
    private readonly RemoteTailscaleServe _tailscaleServe;
    private readonly PhoneNotificationCenter _phoneNotifications;
    private readonly RemoteVoiceDictation _voice;
    private readonly FileSearchService _fileSearchService = new();
    private readonly Func<IReadOnlySet<IPAddress>> _tailscaleAddressProvider;
    private readonly ConcurrentDictionary<Guid, RemoteEventClient> _streams = new();
    private readonly CancellationTokenSource _cts = new();
    private volatile string _instanceId = "";
    private readonly object _deviceAuthorizationGate = new();
    private readonly object _commandGate = new();
    private readonly object _tailscaleAddressGate = new();
    private readonly SemaphoreSlim _uploadGate = new(1, 1);
    private readonly SemaphoreSlim _tunnelAccessGate = new(1, 1);
    private readonly Dictionary<string, (RemoteDevTunnelState Host, RemoteTunnelAccess Access, DateTimeOffset IssuedAt)> _deviceTunnelAccess = [];
    private readonly Dictionary<CommandDedupKey, CommandDedupEntry> _commandRequests = [];
    private IReadOnlySet<IPAddress> _tailscaleAddresses = new HashSet<IPAddress>();
    private IPAddress? _selectedLocalNetworkAddress;
    private readonly SemaphoreSlim _networkPolicyGate = new(1, 1);

    private RemoteEventHub? _hub;
    private RemoteDiscoveryResponder? _discovery;
    private Timer? _networkChangeRefreshTimer;
    private bool _isWatchingNetworkChanges;
    private FileStream? _serverOwnershipLock;
    private readonly bool _ownsPersistentSecurityState;
    private volatile bool _securityStateReady;
    private volatile bool _isRunning;
    private volatile bool _disposed;

    /// <summary>Where a chat's transcript is: its stored history before the live messages, if loaded.</summary>
    private sealed record TranscriptSource(bool IsLoaded, int HistoryCount, long TailStartSeq = long.MaxValue);

    private sealed record TranscriptCapture(
        Chat Chat,
        IReadOnlyList<ChatMessage>? LoadedMessages,
        TranscriptSource Source,
        RemoteChatStatus Status,
        bool ShowReasoning,
        bool ShowToolCalls,
        long Revision,
        string RevisionEpoch,
        string WorkingDirectory,
        IReadOnlySet<string> RunningBackgroundToolCallIds,
        string? TranscriptVersion = null,
        int UnacknowledgedTailCount = 0,
        bool IsUnchanged = false,
        AgentRuntime? Runtime = null,
        bool CanTakeBackSteers = false);

    private sealed record ActivityCapture(
        Chat Chat,
        IReadOnlyList<ChatMessage>? LoadedMessages,
        TranscriptSource Source,
        string WorkingDirectory,
        IReadOnlySet<string> RunningBackgroundToolCallIds,
        bool IsWorking);

    private sealed record FileMessageCapture(Chat? Chat, RemoteAttachmentFiles.Entry? File,
        RemoteAttachmentFiles.Entry[]? Uploads = null);
    private sealed record MarkdownImageCapture(
        Chat? Chat,
        string? Content,
        string? Role,
        IReadOnlyList<ChatMessage>? LoadedMessages);

    public LumiRemoteServer(DataStore dataStore, MainViewModel main)
        : this(dataStore, main, GetVerifiedTailscaleAddresses)
    {
    }

    internal LumiRemoteServer(
        DataStore dataStore,
        MainViewModel main,
        Func<IReadOnlySet<IPAddress>> tailscaleAddressProvider,
        IDesktopPresenceProbe? presence = null,
        WebPushSender? webPush = null,
        RemoteTailscaleServe? tailscaleServe = null)
    {
        _dataStore = dataStore;
        _workCards = new RemoteWorkCards(dataStore);
        _finishedTurns = new RemoteFinishedTurns(dataStore);
        _main = main;
        _tailscaleAddressProvider = tailscaleAddressProvider;
        _tailscaleServe = tailscaleServe ?? new RemoteTailscaleServe();
        _router = new RemoteCommandRouter(dataStore, main);
        _listener = new RemoteHttpListener(HandleAsync, PreflightRequest);
        _webApp = new RemoteWebAppHandler(RemoteWebAssetProvider.TryCreate());
        _phoneNotifications = new PhoneNotificationCenter(dataStore, main, () => _hub, presence, webPush: webPush);
        _phoneNotifications.ListenersChanged += OnPhoneNotificationListenersChanged;
        // Phones dictate in the language the PC's voice typing remembers.
        _voice = new RemoteVoiceDictation(() => dataStore.Data.Settings.VoiceLanguage);
        _devTunnel.StateChanged += OnDevTunnelStateChanged;
        _tailscaleServe.StateChanged += OnTailscaleHttpsStateChanged;
        _ownsPersistentSecurityState = !dataStore.UsesPersistentStorage || TryAcquireServerOwnership();
        _securityStateReady = !dataStore.UsesPersistentStorage;
    }

    public int Port { get; private set; }
    internal RemoteEventHub? EventHub => _hub;
    internal string InstanceId => _instanceId;
    internal PhoneNotificationCenter PhoneNotifications => _phoneNotifications;

    /// <summary>Paired devices that can hear notifications now: a stream is open, or the browser subscribed.</summary>
    public IReadOnlySet<string> NotificationDeviceIds => _phoneNotifications.ListeningDeviceIds;

    /// <summary>Sends a test notification to every phone that can hear one.</summary>
    internal Task<PhoneNotificationTestResult> SendTestNotificationAsync() =>
        _phoneNotifications.SendTestAsync(deviceId: null);

    /// <summary>The PC's phone-notification settings changed.</summary>
    public void PhoneNotificationSettingsChanged() => _phoneNotifications.OnSettingsChanged();

    private void OnPhoneNotificationListenersChanged() => StateChanged?.Invoke();

    public bool IsRunning
    {
        get => _isRunning;
        private set => _isRunning = value;
    }
    public string? StartError { get; private set; }

    public bool CanManageSecurityState => _ownsPersistentSecurityState;
    public bool IsSecurityStateReady => _securityStateReady;
    public bool IsWebAppAvailable => _webApp.IsAvailable;
    internal bool HasAndroidInstaller => _webApp.HasAndroidInstaller
        && (!_dataStore.Data.Settings.RemoteUseDevTunnel || _webApp.HasAndroidSignIn);
    public bool IsDevTunnelStarting => _devTunnel.State.IsStarting;
    public bool IsDevTunnelSigningIn => _devTunnel.State.IsSigningIn;
    public bool IsDevTunnelReconnecting => _devTunnel.State.IsReconnecting;
    public bool RequiresDevTunnelSignIn => _devTunnel.State.RequiresSignIn;
    public bool RequiresDevTunnelSignInReset => _devTunnel.State.RequiresSignInReset;
    public string? DevTunnelSignInUrl => _devTunnel.State.SignIn?.Url;
    public string? DevTunnelSignInCode => _devTunnel.State.SignIn?.Code;
    public string? DevTunnelAccount => _devTunnel.State.Account;
    public string? DevTunnelOrigin => _devTunnel.State.Origin;
    public string? DevTunnelError => _devTunnel.State.Error;
    public string? DevTunnelSetupMessage => _devTunnel.State.SetupMessage;
    public bool RequiresDevTunnelInstallConfirmation => _devTunnel.State.RequiresInstallConfirmation;

    public void RespondToDevTunnelInstallConfirmation(bool approved) =>
        _devTunnel.RespondToInstallConfirmation(approved);

    public void RestartDevTunnel(bool signIn = false, bool useDeviceCode = false, bool resetSignIn = false)
    {
        if (!IsRunning || _disposed || !_dataStore.Data.Settings.RemoteUseDevTunnel)
            return;
        if (resetSignIn && (!signIn || !RequiresDevTunnelSignInReset))
            return;
        var port = Port;
        _devTunnel.Start(port, EnsureDevTunnelId(),
            (id, ct) => PersistDevTunnelRouteAsync(id, port, ct), signIn, useDeviceCode, resetSignIn);
    }

    public void CancelDevTunnelSetup() => _devTunnel.CancelSetup();

    public bool IsTailscaleAvailable => VerifiedTailscaleAddresses.Count > 0;
    internal IReadOnlySet<IPAddress> VerifiedTailscaleAddresses => Volatile.Read(ref _tailscaleAddresses);
    internal RemoteTailscaleHttpsState TailscaleHttps => CanUseTailscaleHttps ? _tailscaleServe.State : new();

    private bool UsesTailscale =>
        _dataStore.Data.Settings is
            { RemoteAccessEnabled: true, RemoteUseDevTunnel: false, RemoteAllowInsecureLan: false };

    private bool CanUseTailscaleHttps => IsRunning && !_disposed && IsTailscaleAvailable && UsesTailscale;

    private bool IsCurrentRun(string epoch) =>
        IsRunning && !_disposed && _instanceId == epoch;

    private bool IsCurrentTailscaleRun(string epoch) =>
        IsCurrentRun(epoch) && UsesTailscale;

    internal Task CheckTailscaleHttpsAsync(bool enable = false) =>
        CanUseTailscaleHttps ? _tailscaleServe.CheckAsync(Port, enable) : Task.CompletedTask;

    internal void DisableTailscaleHttps()
    {
        SetTailscaleHttpsPreference(false);
        _tailscaleServe.Stop();
    }

    private void SetTailscaleHttpsPreference(bool enabled)
    {
        if (_dataStore.Data.Settings.RemoteTailscaleHttpsEnabled == enabled)
            return;
        _dataStore.Data.Settings.RemoteTailscaleHttpsEnabled = enabled;
        _dataStore.MarkRemoteSecurityChanged();
        _ = PersistTailscaleHttpsFlagAsync();
    }

    private async Task PersistTailscaleHttpsFlagAsync()
    {
        try
        {
            await _dataStore.SaveAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[Remote] Could not save Tailscale HTTPS setting: {ex.Message}");
        }
    }

    internal bool HasTrackedCommandRequest(string deviceId, string requestId)
    {
        lock (_commandGate)
            return _commandRequests.ContainsKey(new CommandDedupKey(deviceId, requestId));
    }

    internal IPAddress? SelectedLocalNetworkAddress =>
        Volatile.Read(ref _selectedLocalNetworkAddress);

    /// <summary>The currently selected phone-reachable endpoint.</summary>
    public IReadOnlyList<string> ListenAddresses
    {
        get
        {
            if (_dataStore.Data.Settings.RemoteUseDevTunnel)
                return DevTunnelOrigin is { } origin ? [origin] : [];

            if (_dataStore.Data.Settings.RemoteAllowInsecureLan)
            {
                return SelectedLocalNetworkAddress is { } local
                    ? [$"http://{local}:{Port}"]
                    : [];
            }

            return _tailscaleAddresses
                .Where(static address => address.AddressFamily == AddressFamily.InterNetwork)
                .Select(address => $"http://{address}:{Port}")
                .ToList();
        }
    }

    public IReadOnlyList<string> WebAppAddresses =>
        IsWebAppAvailable
            ? TailscaleHttps.Origin is { } origin
                ? [MobileOnboardingLinks.BuildWebAppUrl(origin), .. ListenAddresses.Select(MobileOnboardingLinks.BuildWebAppUrl)]
                : ListenAddresses.Select(MobileOnboardingLinks.BuildWebAppUrl).ToList()
            : [];

    public event Action? StateChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (!_ownsPersistentSecurityState || _disposed)
            return;

        await _dataStore.RefreshRemoteSecurityFromDiskAsync(cancellationToken).ConfigureAwait(false);
        if (_dataStore.Data.Settings is { RemoteAccessEnabled: true, RemoteUseDevTunnel: true }
            && !RemoteDevTunnelHost.IsValidProfileTunnelId(_dataStore.Data.Settings.RemoteDevTunnelId))
        {
            EnsureDevTunnelId();
            await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        }
        _securityStateReady = true;
        StateChanged?.Invoke();

        if (_dataStore.Data.Settings.RemoteAccessEnabled)
            Start();
    }

    public void Start()
    {
        if (IsRunning || _disposed)
            return;

        if (!_ownsPersistentSecurityState)
            return;
        if (!_securityStateReady)
            return;

        StartError = null;
        var instanceId = Guid.NewGuid().ToString("N");
        lock (_tailscaleAddressGate)
            _instanceId = instanceId;
        var configured = _dataStore.Data.Settings.RemoteAccessPort;
        var port = configured > 0 ? configured : RemoteProtocol.DefaultPort;
        EnsurePrivateDirectory(GetMobileUploadRoot());

        try
        {
            try
            {
                Listen(port);
            }
            catch (SocketException) when (configured <= 0)
            {
                // The per-profile ownership lock rules out another Lumi process. An unrelated
                // process may still own the default port, so fall back to an advertised ephemeral one.
                Listen(0);
            }
        }
        catch (SocketException ex)
        {
            Trace.TraceWarning($"[Remote] Could not listen on the saved Lumi port {port}: {ex.Message}");
            StartError = Loc.Get("Remote_ListenerPortInUse", port);
            StateChanged?.Invoke();
            return;
        }

        Port = _listener.Port;
        RefreshSelectedLocalNetworkAddress();
        if (_dataStore.Data.Settings.RemoteHostId == Guid.Empty)
        {
            _dataStore.Data.Settings.RemoteHostId = Guid.NewGuid();
            _dataStore.MarkRemoteSecurityChanged();
        }
        EnsureWebPushKey();
        _hub = new RemoteEventHub(
            _dataStore,
            _main,
            () => _main.ChatVM.NewChatModels,
            instanceId);
        RefreshDiscovery();
        lock (_tailscaleAddressGate)
            IsRunning = true;
        AttachPhoneNotifications(instanceId);
        if (_dataStore.Data.Settings.RemoteUseDevTunnel)
            RestartDevTunnel();
        WatchNetworkChanges();
        StateChanged?.Invoke();
        _ = InitializeRuntimeStateAsync(instanceId);
    }

    private void Listen(int port)
    {
        if (_dataStore.Data.Settings.RemoteUseDevTunnel)
            _listener.StartOnLocalhost(port);
        else
            _listener.Start(port);
    }

    /// <summary>
    /// The notification center follows the chats on the UI thread. Startup starts the server from a
    /// background continuation, so that start hands the center over to the UI thread.
    /// </summary>
    private void AttachPhoneNotifications(string epoch)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            _phoneNotifications.Attach(epoch);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            // A Stop (or a later Start) that ran meanwhile owns the center now.
            if (IsRunning && _instanceId == epoch)
                _phoneNotifications.Attach(epoch);
        });
    }

    internal string EnsureDevTunnelId()
    {
        if (RemoteDevTunnelHost.IsValidProfileTunnelId(_dataStore.Data.Settings.RemoteDevTunnelId))
            return _dataStore.Data.Settings.RemoteDevTunnelId;

        _dataStore.Data.Settings.RemoteDevTunnelId = RemoteDevTunnelHost.CreateProfileTunnelId();
        _dataStore.MarkRemoteSecurityChanged();
        return _dataStore.Data.Settings.RemoteDevTunnelId;
    }

    /// <summary>
    /// Gives the profile its Web Push key the first time phone access starts. Browsers subscribe with
    /// its public half, and registering a subscription saves both.
    /// </summary>
    internal void EnsureWebPushKey()
    {
        if (WebPush.PublicKeyOf(_dataStore.Data.Settings.RemoteWebPushKey) is not null)
            return;

        _dataStore.Data.Settings.RemoteWebPushKey = WebPush.CreateKey();
        _dataStore.MarkRemoteSecurityChanged();
    }

    internal async Task PersistDevTunnelRouteAsync(
        string tunnelId, int port, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(
                _dataStore.Data.Settings.RemoteDevTunnelId,
                tunnelId,
                StringComparison.Ordinal)
            || _dataStore.Data.Settings.RemoteAccessPort != port)
        {
            _dataStore.Data.Settings.RemoteDevTunnelId = tunnelId;
            _dataStore.Data.Settings.RemoteAccessPort = port;
            _dataStore.MarkRemoteSecurityChanged();
        }

        try
        {
            await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[Remote] Could not save the Dev Tunnel route: {ex.Message}");
            throw new InvalidOperationException(Loc.Get("Remote_DevTunnelSaveFailed", ex.Message), ex);
        }
    }

    public void Stop()
    {
        StartError = null;
        bool wasRunning;
        lock (_tailscaleAddressGate)
        {
            wasRunning = IsRunning;
            IsRunning = false;
        }
        InvalidatePairing();
        if (!wasRunning)
        {
            StateChanged?.Invoke();
            return;
        }
        _devTunnel.Stop();
        _tailscaleServe.Stop();
        StopWatchingNetworkChanges();
        _discovery?.Dispose();
        _discovery = null;

        foreach (var stream in _streams.Values)
            stream.Dispose();
        _streams.Clear();
        _voice.EndSessions();
        EndBrowserSessions();

        if (Dispatcher.UIThread.CheckAccess())
            _phoneNotifications.Detach();
        else
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsRunning)
                    _phoneNotifications.Detach();
            });

        _hub?.Dispose();
        _hub = null;
        _listener.Dispose();
        StateChanged?.Invoke();
    }

    private void OnDevTunnelStateChanged()
    {
        if (DevTunnelOrigin is null)
        {
            EndBrowserSessions();
            lock (_deviceAuthorizationGate)
                _deviceTunnelAccess.Clear();
            foreach (var stream in _streams.Values)
                stream.Dispose();
        }
        StateChanged?.Invoke();
    }

    private void OnTailscaleHttpsStateChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnTailscaleHttpsStateChanged);
            return;
        }

        if (TailscaleHttps.IsManagedByLumi)
            SetTailscaleHttpsPreference(true);
        StateChanged?.Invoke();
    }

    public void RefreshNetworkPolicy()
    {
        InvalidatePairing();
        if (!IsRunning)
            return;

        _ = RefreshNetworkPolicyAsync();
    }

    internal void RefreshDevices()
    {
        if (IsRunning)
            RefreshDiscovery();
        StateChanged?.Invoke();
    }

    // The beacon reads the current name on each request. Only the windows need notifying.
    internal void NotifyDeviceNameChanged() => StateChanged?.Invoke();

    private async Task InitializeRuntimeStateAsync(string epoch)
    {
        try
        {
            var cancellationToken = _cts.Token;
            await Task.WhenAll(
                    RefreshTailscaleAddressesAsync(cancellationToken, epoch),
                    Task.Run(
                        () => CleanupStaleMobileUploads(GetMobileUploadRoot(), DateTimeOffset.UtcNow),
                        cancellationToken))
                .ConfigureAwait(false);

            if (!IsCurrentRun(epoch))
                return;

            if (_dataStore.Data.Settings.RemoteTailscaleHttpsEnabled)
                _ = CheckTailscaleHttpsAsync(enable: true);
            StateChanged?.Invoke();

            // Tailscale can become ready after Lumi without another OS address-change event.
            for (var seconds = 2; seconds <= 32 && IsCurrentTailscaleRun(epoch) && !IsTailscaleAvailable; seconds *= 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
                await RefreshNetworkAddressesNowAsync(cancellationToken, startupRetryEpoch: epoch).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Remote] Background initialization failed: {ex.Message}");
        }
    }

    private async Task RefreshNetworkPolicyAsync()
    {
        var entered = false;
        try
        {
            await _networkPolicyGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            entered = true;
            if (!IsRunning || _disposed)
                return;

            RefreshDiscovery();
            EndBrowserSessions();
            foreach (var stream in _streams.Values)
                stream.Dispose();
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        finally
        {
            if (entered)
                _networkPolicyGate.Release();
        }
    }

    internal async Task RefreshNetworkAddressesNowAsync(
        CancellationToken cancellationToken = default, string? startupRetryEpoch = null)
    {
        await _networkPolicyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var epoch = startupRetryEpoch ?? _instanceId;
            if (startupRetryEpoch is not null)
            {
                if (!IsCurrentTailscaleRun(epoch) || IsTailscaleAvailable)
                    return;
            }
            else if (!IsCurrentRun(epoch))
            {
                return;
            }

            var tailscaleChanged = await RefreshTailscaleAddressesAsync(
                    cancellationToken,
                    epoch,
                    requireTailscaleMode: startupRetryEpoch is not null)
                .ConfigureAwait(false);
            if (startupRetryEpoch is not null ? !IsCurrentTailscaleRun(epoch) : !IsCurrentRun(epoch))
                return;

            var localChanged = RefreshSelectedLocalNetworkAddress();
            if (IsCurrentRun(epoch) && _dataStore.Data.Settings.RemoteUseDevTunnel
                && DevTunnelOrigin is not null)
            {
                RestartDevTunnel();
                return;
            }
            if ((!tailscaleChanged && !localChanged) || !IsCurrentRun(epoch))
                return;

            if (tailscaleChanged)
            {
                if (!IsTailscaleAvailable)
                    _tailscaleServe.Stop();
                else if (_dataStore.Data.Settings.RemoteTailscaleHttpsEnabled)
                    _ = CheckTailscaleHttpsAsync(enable: true);
            }
            RefreshDiscovery();
            EndBrowserSessions();
            foreach (var stream in _streams.Values)
                stream.Dispose();
            StateChanged?.Invoke();
        }
        finally
        {
            _networkPolicyGate.Release();
        }
    }

    private void WatchNetworkChanges()
    {
        if (_isWatchingNetworkChanges)
            return;

        _networkChangeRefreshTimer = new Timer(
            _ => _ = RefreshNetworkAddressesAfterChangeAsync(),
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _isWatchingNetworkChanges = true;
    }

    private void StopWatchingNetworkChanges()
    {
        if (_isWatchingNetworkChanges)
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _isWatchingNetworkChanges = false;
        }

        _networkChangeRefreshTimer?.Dispose();
        _networkChangeRefreshTimer = null;
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (!IsRunning || _disposed)
            return;

        try
        {
            _networkChangeRefreshTimer?.Change(
                NetworkChangeRefreshDelay,
                Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) when (_disposed || !IsRunning)
        {
        }
    }

    private async Task RefreshNetworkAddressesAfterChangeAsync()
    {
        try
        {
            await RefreshNetworkAddressesNowAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Remote] Network address refresh failed: {ex.Message}");
        }
    }

    private void RefreshDiscovery()
    {
        _discovery?.Dispose();
        _discovery = null;
        if (_dataStore.Data.Settings is not { IsDiscoverable: true, DeviceNetwork: RemoteNetwork.LocalNetwork }
            || SelectedLocalNetworkAddress is not { } localAddress)
        {
            return;
        }

        _discovery = new RemoteDiscoveryResponder(
            _instanceId,
            localAddress,
            () => Port,
            () => _dataStore.Data.Settings.DeviceDisplayName,
            () => _dataStore.Data.Settings.UserName ?? "") { HasWebApp = IsWebAppAvailable };
        _discovery.Start();
    }

    // ── Request handling ────────────────────────────────────────────────────────────────────

    private RemoteHttpPreflightResult PreflightRequest(
        RemoteHttpRequest request,
        EndPoint? remoteEndPoint,
        EndPoint? localEndPoint)
    {
        if (_dataStore.Data.Settings.RemoteUseDevTunnel
            && !RemoteDevTunnelHost.IsAllowedOrigin(request.Header("Origin"), DevTunnelOrigin))
        {
            return RemoteHttpPreflightResult.Reject(
                403, Loc.Remote_PrivateDevTunnelRequired);
        }

        if (!IsAllowedHost(request, localEndPoint))
        {
            return RemoteHttpPreflightResult.Reject(
                403,
                Loc.Remote_LocalHostRequired);
        }

        if (!IsAllowedCaller(
                remoteEndPoint,
                localEndPoint,
                _dataStore.Data.Settings.RemoteAllowInsecureLan,
                _tailscaleAddresses,
                SelectedLocalNetworkAddress,
                _dataStore.Data.Settings.RemoteUseDevTunnel))
        {
            return RemoteHttpPreflightResult.Reject(
                403,
                Loc.Remote_TrustedConnectionRequired);
        }

        var path = request.Path.TrimEnd('/');
        if (path.Length == 0)
            path = "/";

        if (RemoteWebAppHandler.IsApiDocumentNavigation(request))
            return RemoteHttpPreflightResult.Allow(0);

        if (path is RemoteProtocol.Routes.Hello or RemoteProtocol.Routes.Pair
            || string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            return RemoteHttpPreflightResult.Allow(RemoteProtocol.MaxHandshakeJsonBytes);
        }

        if (RemoteWebAppHandler.IsWebPath(path))
            return RemoteHttpPreflightResult.Allow(0);

        // The signed-in browser carries a proof, not the phone's device token.
        if (path == RemoteProtocol.Routes.TunnelSignIn)
            return RemoteHttpPreflightResult.Allow(0);

        // A web app cannot send custom headers on an upgrade. Only the single-use grant
        // issued by the authenticated ticket route can authorize this bodyless request.
        if (path == RemoteProtocol.Routes.BrowserLive && IsPendingBrowserUpgrade(request))
            return RemoteHttpPreflightResult.Allow(0);

        if (!TryAuthorize(request, out _))
            return RemoteHttpPreflightResult.Reject(401, Loc.Remote_PairDeviceFirst);

        if (path is RemoteProtocol.Routes.TunnelAccess or RemoteProtocol.Routes.BrowserTicket)
            return RemoteHttpPreflightResult.Allow(0);

        if (path == RemoteProtocol.Routes.Upload)
        {
            if (request.ContentLength is < 0 or > RemoteProtocol.MaxUploadBytes)
                return RemoteHttpPreflightResult.Reject(413, Loc.Remote_UploadTooLarge);
            if (request.Header(RemoteProtocol.UploadFileNameHeader) is not { Length: > 0 } encodedName)
                return RemoteHttpPreflightResult.Reject(400, Loc.Remote_FileNameRequired);
            if (encodedName.Length > 8 * 1024)
                return RemoteHttpPreflightResult.Reject(400, Loc.Remote_FileNameTooLarge);
            return RemoteHttpPreflightResult.Allow(RemoteProtocol.MaxUploadBytes, streamBody: true);
        }

        if (path == RemoteProtocol.Routes.Voice)
        {
            if (request.ContentLength is < 0 or > RemoteVoice.MaxChunkBytes)
                return RemoteHttpPreflightResult.Reject(413, Loc.Remote_RequestBodyTooLarge);
            return RemoteHttpPreflightResult.Allow(RemoteVoice.MaxChunkBytes, rawBody: true);
        }

        return RemoteHttpPreflightResult.Allow(RemoteHttpListener.GetRequestBodyLimit(path));
    }

    private async Task HandleAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (_dataStore.Data.Settings.RemoteUseDevTunnel
                && !RemoteDevTunnelHost.IsAllowedOrigin(context.Request.Header("Origin"), DevTunnelOrigin))
            {
                await WriteErrorAsync(
                        context, 403, Loc.Remote_PrivateDevTunnelRequired,
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (!IsAllowedHost(context.Request, context.LocalEndPoint))
            {
                await WriteErrorAsync(
                        context,
                        403,
                        Loc.Remote_LocalHostRequired,
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (string.Equals(context.Request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                await context.WriteTextAsync("", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!IsAllowedCaller(
                    context.RemoteEndPoint,
                    context.LocalEndPoint,
                    _dataStore.Data.Settings.RemoteAllowInsecureLan,
                    _tailscaleAddresses,
                    SelectedLocalNetworkAddress,
                    _dataStore.Data.Settings.RemoteUseDevTunnel))
            {
                await WriteErrorAsync(
                        context,
                        403,
                        Loc.Remote_TrustedConnectionRequired,
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var path = context.Request.Path.TrimEnd('/');
            if (path.Length == 0)
                path = "/";

            if (RemoteWebAppHandler.IsApiDocumentNavigation(context.Request))
            {
                await context.WriteRedirectAsync("/app/", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (RemoteWebAppHandler.IsWebPath(path))
            {
                await _webApp.HandleAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            switch (path)
            {
                case RemoteProtocol.Routes.Hello:
                    await HandleHelloAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
            }

            if (!_securityStateReady)
            {
                await WriteErrorAsync(context, 503, Loc.Remote_PhoneSecurityLoading, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (path == RemoteProtocol.Routes.Pair)
            {
                await HandlePairAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (path == RemoteProtocol.Routes.TunnelSignIn)
            {
                await HandleTunnelAccessAsync(context, null, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (path == RemoteProtocol.Routes.BrowserLive)
            {
                await HandleLiveBrowserAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!TryAuthorize(context.Request, out var device))
            {
                await WriteErrorAsync(context, 401, Loc.Remote_PairDeviceFirst, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            _dataStore.TouchRemotePairedDevice(device.DeviceId, DateTimeOffset.Now);

            if (device.IsComputer && path is RemoteProtocol.Routes.TunnelAccess or RemoteProtocol.Routes.Notifications
                    or RemoteProtocol.Routes.Computers or RemoteProtocol.Routes.BrowserTicket or RemoteProtocol.Routes.BrowserDownload)
            {
                await WriteErrorAsync(context, 403, Loc.Get("Hub_NotAllowed"), cancellationToken).ConfigureAwait(false);
                return;
            }

            switch (path)
            {
                case RemoteProtocol.Routes.BrowserTicket:
                    await HandleBrowserTicketAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.BrowserDownload:
                    await HandleBrowserDownloadAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Computers:
                    // The phone's list of computers comes from the network its connected computer is on.
                    var computers = _dataStore.Data.Settings.IsDiscoverable
                        ? await HubDiscovery.FindAsync(_dataStore.Data.Settings, _instanceId, cancellationToken, forPhone: true).ConfigureAwait(false)
                        : [];
                    await context.WriteJsonAsync(
                        JsonSerializer.Serialize(computers, RemoteJsonContext.Default.ListRemoteComputer),
                        cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.TunnelAccess:
                    await HandleTunnelAccessAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Snapshot:
                    await HandleSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Chats:
                    await HandleChatsAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.LibraryItem:
                    await HandleLibraryItemAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.FileSuggestions:
                    await HandleFileSuggestionsAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.SideQuestion:
                    await HandleSideQuestionAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.PromptCompletion:
                    await HandlePromptCompletionAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.GitChanges:
                case RemoteProtocol.Routes.GitDiff:
                    await HandleGitReadAsync(context, path == RemoteProtocol.Routes.GitDiff, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Transcript:
                    await HandleTranscriptAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Activity:
                    await HandleActivityAsync(context, cancellationToken).ConfigureAwait(false);
                    break;
                case RemoteProtocol.Routes.ChatDetails:
                    await HandleChatDetailsAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Sources:
                    await HandleSourcesAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.File:
                    await HandleFileAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.MarkdownImage:
                    await HandleMarkdownImageAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.ExplorerPicture:
                    await HandleExplorerPictureAsync(context, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Command:
                    await HandleCommandAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Upload:
                    await HandleUploadAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Voice:
                    await HandleVoiceAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Subscription:
                    await HandleSubscriptionAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Events:
                    await HandleEventsAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                case RemoteProtocol.Routes.Notifications:
                    await HandleNotificationsAsync(context, device, cancellationToken).ConfigureAwait(false);
                    return;
                default:
                    await WriteErrorAsync(context, 404, Loc.Get("Remote_UnknownRoute", path), cancellationToken)
                        .ConfigureAwait(false);
                    return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning($"[Remote] Request failed: {ex}");
            try
            {
#if DEBUG
                await WriteErrorAsync(context, 500, ex.ToString(), cancellationToken).ConfigureAwait(false);
#else
                await WriteErrorAsync(context, 500, ex.Message, cancellationToken).ConfigureAwait(false);
#endif
            }
            catch (Exception writeException) when (writeException is System.IO.IOException or ObjectDisposedException)
            {
                // Client already gone.
            }
        }
    }

    private async Task<RemoteGitScope?> CaptureGitScopeAsync(Guid chatId) => await Dispatcher.UIThread.InvokeAsync(() =>
    {
        var chat = _dataStore.Data.Chats.FirstOrDefault(item => item.Id == chatId);
        var owner = RemoteProjector.ResolveChatOwner(_main, chatId);
        if (owner?.CurrentChat?.Id == chatId)
            chat = owner.CurrentChat;
        return chat is null ? null : RemoteGitChangesService.CaptureScope(_dataStore, chat);
    });

    private async Task<RemoteGitScope?> CaptureProjectScopeAsync(Guid projectId) => await Dispatcher.UIThread.InvokeAsync(() =>
        _dataStore.Data.Projects.Exists(project => project.Id == projectId)
            ? RemoteGitChangesService.CaptureScope(_dataStore, new Chat { Id = Guid.Empty, ProjectId = projectId })
            : null);

    private async Task HandleChatDetailsAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        var part = context.Request.QueryValue("part");
        // A new chat has only its project, and only where it would work.
        var projectId = part == RemoteChatDetails.CheckoutPart && Guid.TryParse(context.Request.QueryValue("projectId"), out var project)
            ? project : (Guid?)null;
        if (!Guid.TryParse(context.Request.QueryValue("chatId"), out var chatId) && projectId is null)
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentRequired", "chatId"), cancellationToken).ConfigureAwait(false);
            return;
        }

        RemoteChatDetails? details = null;
        if (part != RemoteChatDetails.CheckoutPart)
        {
            var refresh = context.Request.QueryValue("refresh") == "true";
            var open = context.Request.QueryValue("open")?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
            details = await Dispatcher.UIThread.InvokeAsync(
                () => _router.ReadChatDetailsAsync(
                    chatId,
                    part,
                    refresh,
                    open,
                    cancellationToken,
                    context.Request.QueryValue("item"),
                    context.Request.QueryValue("known"))).ConfigureAwait(false);
        }
        else if (await (projectId is { } id ? CaptureProjectScopeAsync(id) : CaptureGitScopeAsync(chatId)).ConfigureAwait(false) is { } scope)
        {
            details = new RemoteChatDetails
            {
                ChatId = chatId,
                Checkout = await RemoteGitChangesService.GetCheckoutAsync(scope, cancellationToken).ConfigureAwait(false)
            };
        }

        if (details is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ChatNotFound, cancellationToken).ConfigureAwait(false);
            return;
        }

        await context.WriteJsonAsync(
            JsonSerializer.Serialize(details, RemoteJsonContext.Default.RemoteChatDetails), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleGitReadAsync(
        RemoteHttpContext context, bool isDiff, CancellationToken cancellationToken)
    {
        if (!string.Equals(context.Request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            await WriteErrorAsync(context, 405, Loc.Remote_GitGetOnly, cancellationToken);
            return;
        }
        // A new chat has only its project.
        var hasChat = Guid.TryParse(context.Request.QueryValue("chatId"), out var chatId) && chatId != Guid.Empty;
        if (!Guid.TryParse(context.Request.QueryValue("projectId"), out var projectId) && !hasChat)
        {
            await WriteErrorAsync(context, 400, Loc.Remote_ExplicitChatRequired, cancellationToken);
            return;
        }
        Task<RemoteGitScope?> CaptureAsync() => hasChat ? CaptureGitScopeAsync(chatId) : CaptureProjectScopeAsync(projectId);
        var scope = await CaptureAsync();
        if (scope is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ChatNotFound, cancellationToken);
            return;
        }
        var filePath = context.Request.QueryValue("path");
        if (isDiff && (string.IsNullOrWhiteSpace(filePath) || filePath.Length > 2048))
        {
            await WriteErrorAsync(context, 400, Loc.Remote_GitFilePathRequired, cancellationToken);
            return;
        }
        if (isDiff && !string.Equals(scope.ScopeId, context.Request.QueryValue("scopeId"), StringComparison.Ordinal))
        {
            await WriteErrorAsync(context, 409, Loc.Remote_GitWorkspaceChanged, cancellationToken);
            return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        request.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var json = isDiff
                ? JsonSerializer.Serialize(
                    await RemoteGitChangesService.GetDiffAsync(scope, filePath!, request.Token).ConfigureAwait(false),
                    RemoteJsonContext.Default.RemoteGitDiff)
                : JsonSerializer.Serialize(
                    await RemoteGitChangesService.GetChangesAsync(scope, request.Token).ConfigureAwait(false),
                    RemoteJsonContext.Default.RemoteGitChanges);
            if ((await CaptureAsync())?.ScopeId != scope.ScopeId)
            {
                await WriteErrorAsync(context, 409, Loc.Remote_GitWorkspaceChanged, cancellationToken);
                return;
            }
            if (Encoding.UTF8.GetByteCount(json) > RemoteProtocol.MaxGitJsonBytes)
            {
                await WriteErrorAsync(context, 413, Loc.Remote_GitResponseTooLarge, cancellationToken);
                return;
            }
            await context.WriteJsonAsync(json, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            await WriteErrorAsync(context, 400, Loc.Remote_GitInvalidFile, cancellationToken);
        }
        catch (System.IO.FileNotFoundException ex)
        {
            await WriteErrorAsync(context, 404, ex.Message, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await WriteErrorAsync(context, 408, Loc.Remote_GitInspectionTimedOut, cancellationToken);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            await WriteErrorAsync(context, 500, Loc.Remote_GitReadFailed, cancellationToken);
        }
    }

    private async Task HandleHelloAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        var settings = _dataStore.Data.Settings;
        var hello = new RemoteHello
        {
            Capabilities = RemoteProjector.ServerCapabilities(_dataStore),
            InstanceId = _instanceId,
            HostId = settings.RemoteHostId,
            HostName = settings.DeviceDisplayName,
            UserName = settings.UserName ?? "",
            AppVersion = typeof(LumiRemoteServer).Assembly.GetName().Version?.ToString() ?? "",
            IsPaired = TryAuthorize(context.Request, out _),
            DiscoveryNetwork = settings.IsDiscoverable ? settings.DeviceNetwork : null,
            WebAppOrigin = settings.IsDiscoverable && IsWebAppAvailable
                ? TailscaleHttps.Origin ?? ListenAddresses.FirstOrDefault()
                : null
        };

        await context.WriteJsonAsync(
            JsonSerializer.Serialize(hello, RemoteJsonContext.Default.RemoteHello),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTunnelAccessAsync(
        RemoteHttpContext context, RemotePairedDevice? device, CancellationToken cancellationToken)
    {
        if (context.Request.Method != "POST")
        {
            await context.WriteEmptyAsync(405,
                new Dictionary<string, string> { ["Allow"] = "POST", ["Cache-Control"] = "no-store" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        var host = _devTunnel.State;
        if (!_dataStore.Data.Settings.RemoteUseDevTunnel || host.IssueConnectAccess is not { } issue
            || host.Origin is null || !string.Equals(context.Request.Header("Origin"), host.Origin, StringComparison.OrdinalIgnoreCase))
        {
            await WriteErrorAsync(context, 403, Loc.Remote_PrivateDevTunnelRequired, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Only the private sign-in page can take this path. It can carry a grant back to a
        // particular invitation or pairing, but can't read the grant or approve a new phone.
        string? proof = null;
        string? invitation = null;
        if (device is null)
        {
            proof = context.Request.Header(RemoteTunnelSignIn.ProofHeader);
            var now = DateTimeOffset.UtcNow;
            invitation = PhoneInvitation;
            if (!RemoteTunnelSignIn.Matches(host.Origin, invitation, proof, now))
            {
                invitation = null;
                device = _dataStore.SnapshotRemotePairedDevices().FirstOrDefault(candidate =>
                    !candidate.IsComputer && RemoteTunnelSignIn.Matches(host.Origin, candidate.Token, proof, now));
                if (device is null)
                {
                    await WriteErrorAsync(context, 401, Loc.Remote_PairDeviceFirst, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
        }

        bool Authorized() => device is not null ? IsDeviceAuthorizedLocked(device)
            : AcceptsNewDevices && MatchesPairingTicket(invitation!, PhoneInvitation);

        // One extra cache slot for the QR on screen. A grant belongs to the tunnel, not the device.
        var cacheKey = device?.DeviceId ?? "";
        RemoteTunnelAccess? access = null;
        bool authorized;
        await _tunnelAccessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_deviceAuthorizationGate)
            {
                authorized = Authorized();
                if (_deviceTunnelAccess.TryGetValue(cacheKey, out var cached) && ReferenceEquals(cached.Host, host)
                    && cached.IssuedAt > DateTimeOffset.UtcNow.AddMinutes(-1) && cached.Access.ExpiresAt > DateTimeOffset.UtcNow)
                    access = cached.Access;
            }
            if (authorized && ReferenceEquals(host, _devTunnel.State) && access is null)
            {
                access = await issue(cancellationToken).ConfigureAwait(false);
                // Issuance can outlive a revocation, re-pair, or a change of tunnel.
                lock (_deviceAuthorizationGate)
                {
                    authorized = Authorized();
                    if (authorized && ReferenceEquals(host, _devTunnel.State))
                        _deviceTunnelAccess[cacheKey] = (host, access, DateTimeOffset.UtcNow);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException or HttpRequestException)
        {
            Trace.TraceWarning($"[Remote] Could not issue a Dev Tunnel connect credential ({ex.GetType().Name}).");
            await WriteErrorAsync(context, 503, Loc.Remote_PrivateDevTunnelRequired, cancellationToken).ConfigureAwait(false);
            return;
        }
        finally
        {
            _tunnelAccessGate.Release();
        }
        if (!authorized)
            await WriteErrorAsync(context, 401, Loc.Remote_PairDeviceFirst, cancellationToken).ConfigureAwait(false);
        else if (access is null || !ReferenceEquals(host, _devTunnel.State) || !_dataStore.Data.Settings.RemoteUseDevTunnel)
            await WriteErrorAsync(context, 403, Loc.Remote_PrivateDevTunnelRequired, cancellationToken).ConfigureAwait(false);
        else if (proof is not null)
        {
            var reply = RemoteTunnelSignIn.Protect(access, device?.Token ?? invitation!, proof);
            await context.WriteJsonAsync(JsonSerializer.Serialize(reply, RemoteJsonContext.Default.String), cancellationToken)
                .ConfigureAwait(false);
        }
        else
            await context.WriteJsonAsync(JsonSerializer.Serialize(access, RemoteJsonContext.Default.RemoteTunnelAccess), cancellationToken)
                .ConfigureAwait(false);
    }

    private async Task HandleSnapshotAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        var scoped = context.Request.QueryValue("scoped") == "true";
        var snapshot = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // The default model picker requests the models without the launchpad. Changes follow on the stream.
            if (context.Request.QueryValue("refreshAgentModels") == "true")
                _ = _main.ChatVM.RefreshAgentModelsAsync();
            return RemoteProjector.BuildSnapshot(_dataStore, _main, _main.ChatVM.NewChatModels,
                includeChatList: !scoped || context.Request.QueryValue("chats") == "true",
                scoped: scoped,
                includeLaunchpad: context.Request.QueryValue("launchpad") == "true",
                libraryCatalogOnly: scoped && context.Request.QueryValue("library") != "true");
        });
        RemoteContentVersions.ApplySectionVersions(
            snapshot,
            RemoteProtocol.SnapshotSections.ParseKnown(context.Request.QueryValue("known")));
        var json = JsonSerializer.Serialize(snapshot, RemoteJsonContext.Default.RemoteSnapshot);
        if (Encoding.UTF8.GetByteCount(json) > RemoteProtocol.MaxSnapshotJsonBytes)
        {
            await WriteErrorAsync(context, 507, Loc.Remote_SnapshotTooLarge, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await context.WriteJsonAsync(
            json,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleChatsAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        var offset = ParseBoundedInt(context.Request.QueryValue("offset"), 0, 0, int.MaxValue);
        var limit = ParseBoundedInt(
            context.Request.QueryValue("limit"),
            RemoteProtocol.ChatPageSize,
            1,
            RemoteProtocol.MaxChatPageSize);
        var query = context.Request.QueryValue("q");
        var projectId = Guid.TryParse(context.Request.QueryValue("projectId"), out var parsedProjectId)
            ? parsedProjectId
            : (Guid?)null;
        var tags = new List<Guid>();
        if (context.Request.QueryValue("tagIds") is { Length: > 0 } ids)
        {
            foreach (var value in ids.Split(','))
            {
                if (!Guid.TryParse(value, out var id))
                {
                    await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentInvalid", "tagIds"), cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                tags.Add(id);
            }
        }
        ChatFilterStatus? status = null;
        if (context.Request.QueryValue("status") is { Length: > 0 } requested)
        {
            if (!Enum.TryParse<ChatFilterStatus>(requested, true, out var parsed) || !Enum.IsDefined(parsed))
            {
                await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentInvalid", "status"), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            status = parsed;
        }
        var filter = new ChatListFilter([.. tags], status);
        if (context.Request.QueryValue("filters") == "true")
        {
            var countsProjects = context.Request.QueryValue("projects") == "true";
            var choices = await Dispatcher.UIThread.InvokeAsync(() =>
                RemoteProjector.BuildChatFilterOptions(_dataStore, projectId, countsProjects ? filter : null));
            await context.WriteJsonAsync(JsonSerializer.Serialize(choices, RemoteJsonContext.Default.RemoteChatFilterOptions),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var groupByStatus = context.Request.QueryValue("groupBy") == "status";
        Guid? retained = status is ChatFilterStatus.Unread or ChatFilterStatus.NeedsYou
            && Guid.TryParse(context.Request.QueryValue("retain"), out var opened) ? opened : null;
        var page = await Dispatcher.UIThread.InvokeAsync(() =>
            RemoteProjector.BuildChatPage(_dataStore, _main, offset, limit, query, projectId, filter, groupByStatus, retained));
        await context.WriteJsonAsync(
            JsonSerializer.Serialize(page, RemoteJsonContext.Default.RemoteChatPage),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleLibraryItemAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        var resource = (context.Request.QueryValue("resource") ?? "").Trim().ToLowerInvariant();
        var identifier = context.Request.QueryValue("identifier");
        if (!Guid.TryParse(identifier, out var id))
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentRequired", "identifier"), cancellationToken).ConfigureAwait(false);
            return;
        }

        var item = await Dispatcher.UIThread.InvokeAsync(() => BuildLibraryItem(resource, id));
        if (item is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_LibraryItemNotFound, cancellationToken).ConfigureAwait(false);
            return;
        }

        var json = JsonSerializer.Serialize(item, RemoteJsonContext.Default.RemoteLibraryItem);
        if (Encoding.UTF8.GetByteCount(json) > RemoteProtocol.MaxLibraryItemJsonBytes)
        {
            await WriteErrorAsync(context, 413, Loc.Remote_LibraryItemTooLarge, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await context.WriteJsonAsync(json, cancellationToken).ConfigureAwait(false);
    }

    private RemoteLibraryItem? BuildLibraryItem(string resource, Guid id) => resource switch
    {
        RemoteProtocol.Resources.Projects => _dataStore.Data.Projects
            .Where(item => item.Id == id)
            .Select(item => new RemoteLibraryItem
            {
                Resource = resource,
                Identifier = item.Id.ToString(),
                Name = item.Name,
                Body = item.Instructions,
                WorkingDirectory = item.WorkingDirectory
            })
            .FirstOrDefault(),
        RemoteProtocol.Resources.Skills => _dataStore.Data.Skills
            .Where(item => item.Id == id)
            .Select(item => new RemoteLibraryItem
            {
                Resource = resource,
                Identifier = item.Id.ToString(),
                Name = item.Name,
                Description = item.Description,
                Body = item.Content,
                Glyph = item.IconGlyph
            })
            .FirstOrDefault(),
        RemoteProtocol.Resources.Lumis => _dataStore.Data.Agents
            .Where(item => item.Id == id)
            .Select(item => new RemoteLibraryItem
            {
                Resource = resource,
                Identifier = item.Id.ToString(),
                Name = item.Name,
                Description = item.Description,
                Body = item.SystemPrompt,
                Glyph = item.IconGlyph
            })
            .FirstOrDefault(),
        RemoteProtocol.Resources.Memories => _dataStore.Data.Memories
            .Where(item => item.Id == id)
            .Select(item => new RemoteLibraryItem
            {
                Resource = resource,
                Identifier = item.Id.ToString(),
                Name = item.Key,
                Description = item.Category,
                Body = item.Content
            })
            .FirstOrDefault(),
        RemoteProtocol.Resources.Mcps => _dataStore.Data.McpServers
            .Where(item => item.Id == id)
            .Select(item => new RemoteLibraryItem
            {
                Resource = resource,
                Identifier = item.Id.ToString(),
                Name = item.Name,
                Description = item.Description,
                Body = item.Command ?? item.Url
            })
            .FirstOrDefault(),
        RemoteProtocol.Resources.Jobs => _dataStore.SnapshotBackgroundJobs()
            .Where(item => item.Id == id)
            .Select(item => new RemoteLibraryItem
            {
                Resource = resource,
                Identifier = item.Id.ToString(),
                Name = item.Name,
                Description = item.Description,
                Body = item.Prompt
            })
            .FirstOrDefault(),
        _ => null
    };

    private async Task HandleFileAsync(RemoteHttpContext context, RemotePairedDevice device, CancellationToken cancellationToken)
    {
        var wantsAssets = context.Request.QueryValue("assets") == "1";
        if (wantsAssets && !device.IsComputer)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ProducedFileUnavailable, cancellationToken).ConfigureAwait(false);
            return;
        }

        var workspaceFile = context.Request.QueryValue("workspaceFileId");
        if (!Guid.TryParse(context.Request.QueryValue("chatId"), out var chatId)
            || !Guid.TryParse(workspaceFile ?? context.Request.QueryValue("messageId"), out var messageId))
        {
            await WriteErrorAsync(context, 400, Loc.Remote_ChatMessageArgumentsRequired, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        int? attachmentIndex = null;
        if (context.Request.QueryValue("attachmentIndex") is { } indexText)
        {
            if (workspaceFile is not null || !int.TryParse(indexText, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var index)
                || index >= RemoteProtocol.MobileAttachmentCountLimit)
            {
                await WriteErrorAsync(context, 404, Loc.Remote_ProducedFileUnavailable, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            attachmentIndex = index;
        }

        var capture = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
            if (chat is null)
                return new FileMessageCapture(null, null);

            if (workspaceFile is not null)
            {
                var offered = RemoteWorkspaceProjector.PageFor(_main.ChatVM, chat)?.FindFile(messageId);
                return new FileMessageCapture(chat, offered is null ? null : new RemoteAttachmentFiles.Entry(offered));
            }

            var owner = RemoteProjector.ResolveChatOwner(_main, chatId);
            var message = owner?.CurrentChat?.Id == chatId
                ? owner.Messages
                    .Select(item => item.Message)
                    .FirstOrDefault(message => message.Id == messageId)
                : chat.Messages.FirstOrDefault(message => message.Id == messageId);
            return CaptureFile(chat, message, attachmentIndex);
        });

        if (capture.Chat is not { } chat)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ChatNotFound, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (workspaceFile is null && capture.File is null
            && await _dataStore.FindStoredMessageAsync(chatId, messageId, cancellationToken).ConfigureAwait(false)
                is { Message: var stored })
        {
            capture = CaptureFile(chat, stored, attachmentIndex);
        }

        var entry = capture.File;
        var path = entry?.Path;
        var isMobileUpload = entry is { IsMobileUpload: true };
        if (string.IsNullOrWhiteSpace(path) || (!isMobileUpload && !File.Exists(path)))
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ProducedFileUnavailable, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var file = new FileInfo(path);
        if (isMobileUpload && (!RemoteAttachmentFiles.IsRegularUpload(file) || !file.Exists))
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ProducedFileUnavailable, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var isImageAttachment = attachmentIndex.HasValue
            && (RemoteMarkdownImages.HasImageExtension(path)
                || entry?.DisplayName is { } displayName && RemoteMarkdownImages.HasImageExtension(displayName));
        var maxBytes = isImageAttachment ? RemoteProtocol.MaxMarkdownImageBytes
            : device.IsComputer && (wantsAssets || context.Request.QueryValue("desktop") == "1") ? RemoteProtocol.MaxDesktopPreviewBytes
            : RemoteProtocol.MaxDownloadBytes;
        if (file.Length > maxBytes)
        {
            await WriteErrorAsync(context, 413, Loc.Remote_ProducedFileTooLarge, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await using var stream = new FileStream(
            file.FullName,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > maxBytes)
        {
            await WriteErrorAsync(context, 413, Loc.Remote_ProducedFileTooLarge, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (isImageAttachment)
        {
            using var codec = SkiaSharp.SKCodec.Create(new SkiaSharp.SKManagedStream(stream, disposeManagedStream: false));
            if (codec?.EncodedFormat is not (SkiaSharp.SKEncodedImageFormat.Png or SkiaSharp.SKEncodedImageFormat.Jpeg
                or SkiaSharp.SKEncodedImageFormat.Gif or SkiaSharp.SKEncodedImageFormat.Bmp or SkiaSharp.SKEncodedImageFormat.Webp))
            {
                await WriteErrorAsync(context, 404, Loc.Remote_ProducedFileUnavailable, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            stream.Position = 0;
        }

        if (wantsAssets)
        {
            var assets = await ReadPreviewAssetsAsync(chat, file, stream, capture.Uploads, cancellationToken).ConfigureAwait(false);
            if (assets is null)
            {
                await WriteErrorAsync(context, 404, Loc.Remote_ProducedFileUnavailable, cancellationToken).ConfigureAwait(false);
                return;
            }
            await context.WriteJsonAsync(JsonSerializer.Serialize(assets, RemoteJsonContext.Default.RemoteFileAssets),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await context.WriteFileAsync(stream, stream.Length, file.Name, cancellationToken).ConfigureAwait(false);
    }

    private static FileMessageCapture CaptureFile(Chat chat, ChatMessage? message, int? attachmentIndex)
    {
        if (attachmentIndex is not { } index)
            return new(chat, message is not null && string.Equals(message.ToolName, "announce_file", StringComparison.OrdinalIgnoreCase)
                && RemoteProjector.ExtractJsonField(message.Content, "filePath") is { } announced
                ? new RemoteAttachmentFiles.Entry(announced)
                : null);

        if (message is not { Role: "user" })
            return new(chat, null);

        var (_, mobileFiles) = RemoteUserMessageContent.Parse(message.Content, message.Author);
        var entries = RemoteAttachmentFiles.Enumerate(message, mobileFiles).Take(RemoteProtocol.MobileAttachmentCountLimit).ToArray();
        if (index >= entries.Length || !entries[index].TryResolve(out var path))
            return new(chat, null);
        var entry = entries[index] with { Path = path };
        return new(chat, entry, entry.IsMobileUpload ? entries : null);
    }

    private async Task HandlePromptCompletionAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        var request = string.Equals(context.Request.Method, "POST", StringComparison.Ordinal)
            ? Deserialize(context.Request.Body, RemoteJsonContext.Default.RemotePromptCompletion)
            : null;
        if (request is null || !RemotePromptCompletion.CanComplete(request.Prefix))
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentInvalid", "prefix"), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var lookup = await Dispatcher.UIThread.InvokeAsync(() =>
            request.ProjectId is { } projectId && _dataStore.Data.Projects.All(project => project.Id != projectId)
                ? null
                : _dataStore.FindPromptCompletionAsync(request.Prefix, request.ProjectId, cancellationToken),
            DispatcherPriority.Background, cancellationToken);
        if (lookup is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ProjectNotFound, cancellationToken).ConfigureAwait(false);
            return;
        }

        var completion = await lookup.ConfigureAwait(false);
        await context.WriteJsonAsync(JsonSerializer.Serialize(completion ?? "", RemoteJsonContext.Default.String),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleFileSuggestionsAsync(
        RemoteHttpContext context,
        CancellationToken cancellationToken)
    {
        var query = (context.Request.QueryValue("q") ?? "").Trim();
        if (query.Length > RemoteProtocol.MobileStatusValueLimit)
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentTooLong", "q"), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var rawChatId = context.Request.QueryValue("chatId");
        var rawProjectId = context.Request.QueryValue("projectId");
        if (!string.IsNullOrWhiteSpace(rawChatId)
            && !Guid.TryParse(rawChatId, out _))
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentInvalid", "chatId"), cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        if (!string.IsNullOrWhiteSpace(rawProjectId)
            && !Guid.TryParse(rawProjectId, out _))
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentInvalid", "projectId"), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var chatId = Guid.TryParse(rawChatId, out var parsedChatId)
            ? parsedChatId
            : (Guid?)null;
        var projectId = Guid.TryParse(rawProjectId, out var parsedProjectId)
            ? parsedProjectId
            : (Guid?)null;

        var resolution = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Chat? chat = null;
            if (chatId is { } explicitChatId)
            {
                chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == explicitChatId);
                if (chat is null)
                    return (Directory: (string?)null, Error: Loc.Remote_ChatNotFound);
            }
            else if (projectId is { } explicitProjectId
                     && _dataStore.Data.Projects.All(candidate => candidate.Id != explicitProjectId))
            {
                return (Directory: (string?)null, Error: Loc.Remote_ProjectNotFound);
            }

            var directory = ResolveFileSuggestionDirectory(
                _dataStore,
                chat,
                projectId);
            if (directory is null)
                return (Directory: (string?)null, Error: Loc.Remote_ProjectFolderUnavailable);

            return (Directory: (string?)directory, Error: (string?)null);
        });

        if (resolution.Directory is null)
        {
            await WriteErrorAsync(context, 404, resolution.Error ?? Loc.Remote_SearchLocationNotFound, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var suggestions = BuildFileSuggestions(
            _fileSearchService,
            resolution.Directory,
            query,
            cancellationToken);
        await context.WriteJsonAsync(
                JsonSerializer.Serialize(
                    suggestions,
                    RemoteJsonContext.Default.RemoteFileSuggestions),
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static RemoteFileSuggestions BuildFileSuggestions(
        FileSearchService searchService,
        string directory,
        string query,
        CancellationToken cancellationToken)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var isProjectDirectory = !string.Equals(
            Path.GetFullPath(directory),
            Path.GetFullPath(userProfile),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
        if (!isProjectDirectory && query.Length == 0)
            return new RemoteFileSuggestions();

        var maxDepth = isProjectDirectory ? 10 : 4;
        var results = searchService.Search(
            directory,
            query,
            maxResults: 20,
            maxDepth,
            cancellationToken);
        return new RemoteFileSuggestions
        {
            Items =
            [
                .. results.Select(result =>
                {
                    var fileName = Path.GetFileName(result.RelativePath);
                    var parentPath = Path.GetDirectoryName(result.RelativePath);
                    return new RemoteChip
                    {
                        Name = RemoteProtocol.TruncateForMobile(
                                   string.IsNullOrWhiteSpace(fileName)
                                       ? result.RelativePath
                                       : fileName,
                                   RemoteProtocol.MobileFileNameLimit)
                               ?? "",
                        Glyph = "📄",
                        Description = RemoteProtocol.TruncateForMobile(
                            string.IsNullOrWhiteSpace(parentPath)
                                ? null
                                : parentPath.Replace('\\', '/'),
                            RemoteProtocol.MobileMetadataTextLimit),
                        Value = RemoteProtocol.TruncateForMobile(
                            result.FullPath,
                            RemoteProtocol.MobilePathLimit)
                    };
                })
            ]
        };
    }

    internal static string? ResolveFileSuggestionDirectory(
        DataStore dataStore,
        Chat? chat,
        Guid? projectId)
    {
        var effectiveProjectId = chat?.ProjectId ?? projectId;
        var project = effectiveProjectId is { } scopedProjectId
            ? dataStore.Data.Projects.FirstOrDefault(candidate => candidate.Id == scopedProjectId)
            : null;
        if (chat?.WorktreePath is { Length: > 0 } explicitWorktreePath
            && !Directory.Exists(explicitWorktreePath))
        {
            return null;
        }

        var hasWorktree = chat?.WorktreePath is { Length: > 0 } worktreePath
                          && Directory.Exists(worktreePath);
        var hasProjectDirectory = project?.WorkingDirectory is { Length: > 0 } projectDirectory
                                  && Directory.Exists(projectDirectory);
        if (effectiveProjectId is not null && !hasWorktree && !hasProjectDirectory)
            return null;

        return ChatViewModel.ResolveEffectiveWorkingDirectory(
            dataStore,
            effectiveProjectId,
            chat?.WorktreePath);
    }

    private async Task HandleMarkdownImageAsync(
        RemoteHttpContext context,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.Request.QueryValue("chatId"), out var chatId)
            || !Guid.TryParse(context.Request.QueryValue("messageId"), out var messageId)
            || !int.TryParse(
                context.Request.QueryValue("imageIndex"),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var imageIndex)
            || imageIndex < 0)
        {
            await WriteErrorAsync(
                    context,
                    400,
                    Loc.Remote_InlineImageArgumentsRequired,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var capture = await CaptureImageMessageAsync(chatId, messageId, cancellationToken).ConfigureAwait(false);
        if (capture is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ChatNotFound, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var content = capture.Content;
        var role = capture.Role;
        var authorizedPaths = await GetAuthorizedImagePathsAsync(chatId, capture, cancellationToken).ConfigureAwait(false);

        var advertised = string.Equals(
                             role,
                             "assistant",
                             StringComparison.OrdinalIgnoreCase)
                         && RemoteMarkdownImageFiles
                             .BuildDescriptors(content, authorizedPaths)?
                             .Take(RemoteProtocol.MobileInlineImageCountLimit)
                             .Any(image => image.Index == imageIndex) == true;
        if (!advertised)
        {
            await WriteErrorAsync(
                    context,
                    404,
                    Loc.Remote_InlineImageUnavailable,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (RemoteMarkdownImageFiles.TryResolveReferencedRemoteUri(
                content,
                imageIndex,
                out var remoteUri))
        {
            try
            {
                var download = await StrataMarkdown.DownloadPublicMarkdownImageAsync(
                        remoteUri,
                        cancellationToken)
                    .ConfigureAwait(false);
                await using var remoteStream = new MemoryStream(download.Content, writable: false);
                await context.WriteStreamAsync(
                        remoteStream,
                        download.Content.LongLength,
                        download.ContentType,
                        new Dictionary<string, string>
                        {
                            ["Cache-Control"] = "private, max-age=86400",
                            ["X-Content-Type-Options"] = "nosniff"
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or OperationCanceledException)
            {
                await WriteErrorAsync(
                        context,
                        ex is InvalidDataException ? 413 : 404,
                        Loc.Remote_RemoteInlineImageLoadFailed,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            return;
        }

        if (!RemoteMarkdownImageFiles.TryResolveReferencedPath(
                content,
                imageIndex,
                authorizedPaths,
                out var path)
            || !File.Exists(path))
        {
            await WriteErrorAsync(
                    context,
                    404,
                    Loc.Remote_InlineImageUnavailable,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var file = new FileInfo(path);
        if (file.Length > RemoteProtocol.MaxMarkdownImageBytes)
        {
            await WriteErrorAsync(
                    context,
                    413,
                    Loc.Remote_InlineImageTooLarge,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await using var stream = new FileStream(
            file.FullName,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await context.WriteFileAsync(
                stream,
                file.Length,
                file.Name,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The message a phone asks a picture of: its text and role, live or stored, and the chat's loaded
    /// messages, which can make local pictures showable. Null when the chat is gone.
    /// </summary>
    private async Task<MarkdownImageCapture?> CaptureImageMessageAsync(
        Guid chatId,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        var capture = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
            if (chat is null)
                return new MarkdownImageCapture(null, null, null, null);

            var owner = RemoteProjector.ResolveChatOwner(_main, chatId);
            IReadOnlyList<ChatMessage>? messages =
                owner?.CurrentChat?.Id == chatId
                    ? owner.Messages.Select(item => item.Message).ToList()
                    : chat.Messages.Count > 0
                        ? chat.Messages
                        : null;
            var message = messages?.FirstOrDefault(candidate =>
                candidate.Id == messageId);
            return new MarkdownImageCapture(
                chat,
                message?.Content,
                message?.Role,
                messages?.Select(CloneMessageForRemote).ToList());
        });

        if (capture.Chat is null)
            return null;
        if ((capture.Content is null || capture.Role is null)
            && await _dataStore.FindStoredMessageAsync(chatId, messageId, cancellationToken).ConfigureAwait(false)
                is { Message: var stored })
        {
            capture = capture with
            {
                Content = capture.Content ?? stored.Content,
                Role = capture.Role ?? stored.Role
            };
        }
        return capture;
    }

    private Task<IReadOnlySet<string>> GetAuthorizedImagePathsAsync(
        Guid chatId,
        MarkdownImageCapture capture,
        CancellationToken cancellationToken) =>
        _dataStore.PersistsTranscripts
            ? GetAuthorizedImagePathsAsync(chatId, capture.LoadedMessages, cancellationToken)
            : Task.FromResult(RemoteMarkdownImageFiles.BuildAuthorizedPaths(capture.LoadedMessages ?? []));

    /// <summary>
    /// The picture of one option in an answer's explorer, found here so the phone never reads the
    /// pages its options link to. The option is named by its answer, block and id, never by address.
    /// </summary>
    private async Task HandleExplorerPictureAsync(
        RemoteHttpContext context,
        CancellationToken cancellationToken)
    {
        var blockId = context.Request.QueryValue("blockId");
        var itemId = context.Request.QueryValue("itemId");
        if (!Guid.TryParse(context.Request.QueryValue("chatId"), out var chatId)
            || !Guid.TryParse(context.Request.QueryValue("messageId"), out var messageId)
            || string.IsNullOrEmpty(blockId)
            || string.IsNullOrEmpty(itemId))
        {
            await WriteErrorAsync(context, 400, Loc.Remote_InlineImageArgumentsRequired, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var capture = await CaptureImageMessageAsync(chatId, messageId, cancellationToken).ConfigureAwait(false);
        if (capture is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ChatNotFound, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var picture = FindExplorerItem(capture, blockId, itemId) is { } item
            ? await FindExplorerPictureAsync(chatId, capture, item, cancellationToken).ConfigureAwait(false)
            : null;
        if (picture is not { } found)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_InlineImageUnavailable, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await using var stream = new MemoryStream(found.Content, writable: false);
        await context.WriteStreamAsync(
                stream,
                found.Content.LongLength,
                found.ContentType,
                new Dictionary<string, string>
                {
                    ["Cache-Control"] = "private, max-age=86400",
                    ["X-Content-Type-Options"] = "nosniff"
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The option an answer's explorer shows, or null when the answer shows no such option.</summary>
    private static InteractiveExplorerItem? FindExplorerItem(MarkdownImageCapture capture, string blockId, string itemId)
    {
        if (capture.Content is not { } content || capture.Role is not { } role)
            return null;
        try
        {
            return InteractiveResponseState.FindDefinition(new ChatMessage { Role = role, Content = content }, blockId)
                is InteractiveExplorer explorer
                ? explorer.Items.FirstOrDefault(item => item.Id == itemId)
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The option's picture as the desktop's explorer shows it: its own image (a web picture, or a local
    /// one the chat made showable), else its link's preview while previews are on.
    /// </summary>
    private async Task<MarkdownImageDownload?> FindExplorerPictureAsync(
        Guid chatId,
        MarkdownImageCapture capture,
        InteractiveExplorerItem item,
        CancellationToken cancellationToken)
    {
        if (item.Image is { Length: > 0 } image)
        {
            if (RemoteMarkdownImageFiles.TryResolvePublicUri(image, out var remote))
            {
                if (await TryDownloadPublicPictureAsync(remote, cancellationToken).ConfigureAwait(false) is { } own)
                    return own;
            }
            else if (RemoteMarkdownImageFiles.TryResolveAuthorizedPath(
                         image,
                         await GetAuthorizedImagePathsAsync(chatId, capture, cancellationToken).ConfigureAwait(false),
                         out var path)
                     && await TryReadLocalPictureAsync(path, cancellationToken).ConfigureAwait(false) is { } local)
            {
                return local;
            }
        }

        if (!StrataInteractiveBlock.ShowsLinkPreviews
            || await StrataMarkdown.GetLinkPreviewImageAsync(item.Url).ConfigureAwait(false) is not { } preview
            || !RemoteMarkdownImageFiles.TryResolvePublicUri(preview, out var previewUri))
        {
            return null;
        }
        return await TryDownloadPublicPictureAsync(previewUri, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<MarkdownImageDownload?> TryDownloadPublicPictureAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        try
        {
            return await StrataMarkdown.DownloadPublicMarkdownImageAsync(uri, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException
                                   || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<MarkdownImageDownload?> TryReadLocalPictureAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > RemoteProtocol.MaxMarkdownImageBytes)
                return null;
            return new MarkdownImageDownload(
                await File.ReadAllBytesAsync(file.FullName, cancellationToken).ConfigureAwait(false),
                RemoteMarkdownImages.ImageContentType(file.FullName) ?? "application/octet-stream");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task HandleTranscriptAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.Request.QueryValue("chatId"), out var chatId))
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentRequired", "chatId"), cancellationToken).ConfigureAwait(false);
            return;
        }

        int? beforeMessageIndex = null;
        if (context.Request.QueryValue("beforeMessageIndex") is { } beforeValue)
        {
            if (!int.TryParse(
                    beforeValue,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var parsedBefore)
                || parsedBefore <= 0)
            {
                await WriteErrorAsync(
                    context,
                    400,
                    Loc.Remote_InvalidBeforeMessageIndex,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            beforeMessageIndex = parsedBefore;
        }

        var compact = string.Equals(
            context.Request.QueryValue("mode"),
            "compact",
            StringComparison.OrdinalIgnoreCase);
        var workCards = compact && context.Request.QueryValue("work") == "cards" ? _workCards : null;
        var maxMessages = ResolveTranscriptWindowLimit(
            context.Request.QueryValue("limit"),
            beforeMessageIndex,
            compact);
        var knownVersion = beforeMessageIndex is null
                           && context.Request.QueryValue("known") is { Length: > 0 and <= RemoteProtocol.MaxTranscriptVersionLength } known
            ? known
            : null;
        var scoped = context.Request.QueryValue("scoped") == "true";

        // Capture the chat's live tail on the UI thread, then page the persisted history off it.
        // The owner supplies a reply still streaming outside that tail, not the desktop display list.
        var capture = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
            if (chat is null)
                return null;

            var owner = RemoteProjector.ResolveChatOwner(_main, chatId);
            var (liveMessages, unacknowledgedTailCount) = GetLiveTranscript(chat, owner);
            var settings = _dataStore.Data.Settings;
            var workingDirectory = ChatViewModel.ResolveEffectiveWorkingDirectory(
                _dataStore,
                chat.ProjectId,
                chat.WorktreePath);
            var runningBackgroundToolCallIds =
                (owner ?? _main.ChatVM).GetRunningBackgroundShellIds(chatId);
            var status = RemoteProjector.BuildStatus(_dataStore, owner ?? _main.ChatVM, chat, workCards is not null);
            var canTakeBackSteers = RemoteProjector.ResolveSteerOwner(_main, chatId) is not null;
            if (scoped)
            {
                status.DetailsVersion = RemoteContentVersions.StatusDetails(status);
                if (status.DetailsVersion == context.Request.QueryValue("status"))
                    RemoteContentVersions.OmitStatusDetails(status);
            }

            // Only the latest window is versioned; history pages are immutable reads by cursor.
            string? version = null;
            if (beforeMessageIndex is null && _hub is { } hub)
            {
                version = RemoteContentVersions.ComputeTranscriptVersion(
                    _instanceId,
                    hub.GetChatVersion(chatId),
                    chat,
                    liveMessages,
                    unacknowledgedTailCount,
                    compact,
                    maxMessages,
                    settings.ShowReasoning,
                    settings.ShowToolCalls,
                    workingDirectory,
                    runningBackgroundToolCallIds,
                    status,
                    workCards is not null,
                    canTakeBackSteers);
                if (string.Equals(version, knownVersion, StringComparison.Ordinal))
                {
                    // The phone already renders exactly this projection: skip the clone, the
                    // projection and the body, and send only what moves independently.
                    return new TranscriptCapture(
                        new Chat { Id = chat.Id, Title = chat.Title, IsCompanion = chat.IsCompanion },
                        null,
                        new TranscriptSource(false, 0),
                        status,
                        settings.ShowReasoning,
                        settings.ShowToolCalls,
                        _hub?.Revision ?? 0,
                        _instanceId,
                        workingDirectory,
                        runningBackgroundToolCallIds,
                        version,
                        IsUnchanged: true);
                }
            }

            var transcriptWindow = _dataStore.GetTranscriptWindow(chat);
            // Editing a checklist can load the tail without ever opening a live session.
            var loaded = liveMessages?.Select(CloneMessageForRemote).ToList();
            if (loaded is not null && owner?.OwnsLiveChat(chatId) != true)
                InteractionHistory.SettleInterrupted(loaded);
            return new TranscriptCapture(
                new Chat { Id = chat.Id, Title = chat.Title, IsCompanion = chat.IsCompanion, LastRetriedErrorId = chat.LastRetriedErrorId },
                loaded,
                new TranscriptSource(transcriptWindow.IsLoaded, transcriptWindow.HistoryCount, transcriptWindow.TailStartSeq),
                status,
                settings.ShowReasoning,
                settings.ShowToolCalls,
                _hub?.Revision ?? 0,
                _instanceId,
                workingDirectory,
                runningBackgroundToolCallIds,
                version,
                unacknowledgedTailCount,
                Runtime: (owner ?? _main.ChatVM).RuntimeFor(chat),
                CanTakeBackSteers: canTakeBackSteers);
        });

        if (capture is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ChatNotFound, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (capture.IsUnchanged)
        {
            await context.WriteJsonAsync(
                JsonSerializer.Serialize(
                    new RemoteTranscript
                    {
                        ChatId = capture.Chat.Id,
                        Title = RemoteProtocol.TruncateForMobile(
                            capture.Chat.Title,
                            RemoteProtocol.MobileTranscriptTitleLimit) ?? "",
                        RevisionEpoch = capture.RevisionEpoch,
                        Revision = capture.Revision,
                        IsLatestWindow = true,
                        IsUnchanged = true,
                        TranscriptVersion = capture.TranscriptVersion,
                        Status = capture.Status
                    },
                    RemoteJsonContext.Default.RemoteTranscript),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var messages = await CreateMessageSourceAsync(
                capture.Chat.Id,
                capture.Source,
                capture.LoadedMessages,
                cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        // Quiet job runs show as their jobs' status rows, which the whole chat decides; the pages count
        // them as they show, and a window that starts inside one shows nothing of it.
        var jobRunRows = await _dataStore.ReadJobRunRowsAsync(
                capture.Chat.Id,
                capture.Source.IsLoaded ? capture.Source.TailStartSeq : long.MaxValue,
                capture.LoadedMessages ?? [],
                cancellationToken)
            .ConfigureAwait(false);

        // Older history is read a page at a time, and the whole chat says which local images it showed.
        var paged = messages as RemoteMessageSource;
        var imagePaths = paged is null ? null
            : await GetAuthorizedImagePathsAsync(capture.Chat.Id, capture.LoadedMessages, cancellationToken).ConfigureAwait(false);
        using var finished = workCards is null || paged is null ? null
            : _finishedTurns.Read(
                capture.Chat.Id,
                paged,
                $"{Loc.Culture.Name}|{capture.ShowReasoning}|{capture.ShowToolCalls}|{capture.WorkingDirectory}",
                imagePaths!,
                capture.RunningBackgroundToolCallIds);

        // My Lumi shows rows the compact window folds into a run of technical steps (a message Lumi sent while it
        // worked, the card of a chat it started) and hides its work itself, so it pages by the rows it shows.
        var window = capture.Chat.IsCompanion
            ? RemoteProjector.SelectCompanionTranscriptWindow(messages, beforeMessageIndex, maxMessages, jobRunRows: jobRunRows)
            : compact
                ? RemoteProjector.SelectCompactTranscriptWindow(
                    messages,
                    beforeMessageIndex,
                    maxMessages,
                    latestStatus: capture.Status,
                    runningBackgroundToolCallIds: capture.RunningBackgroundToolCallIds,
                    jobRunRows: jobRunRows,
                    finished: finished)
                : RemoteProjector.SelectTranscriptWindow(
                    messages,
                    beforeMessageIndex,
                    maxMessages);
        // The window's whole turns are what its activity rows and folded work are read from.
        IReadOnlyList<ChatMessage> activitySource = messages;
        // A window that opens on a hidden exchange opens on its wake: nothing before it needs reading.
        var startsHidden = window.HiddenExchanges is [var firstHidden, ..]
                           && firstHidden.Start == window.StartMessageIndex;
        if (paged is not null)
        {
            activitySource = window.TotalMessageCount == 0
                ? []
                : paged.SliceExcept(
                    startsHidden ? window.StartMessageIndex : paged.FindTurnStart(window.StartMessageIndex),
                    window.EndMessageIndex,
                    window.HiddenExchanges);
        }

        var startingRun = startsHidden ? null : RemoteProjector.RunAtStart(messages, window.StartMessageIndex);
        var transcript = RemoteProjector.BuildTranscript(
            capture.Chat,
            window,
            capture.Status,
            capture.ShowReasoning,
            capture.ShowToolCalls,
            capture.Revision,
            capture.RevisionEpoch,
            compact,
            capture.WorkingDirectory,
            activitySource,
            capture.RunningBackgroundToolCallIds,
            imagePaths,
            jobRunRows,
            startingRun,
            workCards,
            finished,
            capture.Runtime,
            capture.CanTakeBackSteers);
        if (transcript.IsLatestWindow && capture.UnacknowledgedTailCount > 0)
            transcript.ReadThroughMessageCount = window.TotalMessageCount - capture.UnacknowledgedTailCount;
        if (workCards is null)
            KeepToOlderRows(transcript.Turns.SelectMany(static turn => turn.Items));
        else
            await ShowHowLinkedChatsStandAsync(transcript).ConfigureAwait(false);
        if (scoped)
        {
            if (!transcript.Status.IsPlanOmitted)
                transcript.Status.DetailsVersion = RemoteContentVersions.StatusDetails(transcript.Status);

            OmitDetails(transcript.Turns.SelectMany(static turn => turn.Items));
        }
        if (transcript.IsLatestWindow)
        {
            transcript.TranscriptVersion = capture.TranscriptVersion;
            if (knownVersion is not null)
                RemoteTranscriptReuse.OmitKnown(transcript, context.Request.QueryValue);
        }

        await context.WriteJsonAsync(
            JsonSerializer.Serialize(transcript, RemoteJsonContext.Default.RemoteTranscript),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The PC knows which senders still exist and how the chats on My Lumi's cards stand now.
    /// </summary>
    private async Task ShowHowLinkedChatsStandAsync(RemoteTranscript transcript)
    {
        var cards = transcript.IsCompanion ? RemoteProjector.LinkedChatCards(transcript) : null;
        var handoffs = transcript.Turns.SelectMany(static turn => turn.Items)
            .Where(static item => item is { Kind: RemoteProtocol.ItemKinds.User, LinkedChatId: not null })
            .ToList();
        if (cards is not { Count: > 0 } && handoffs.Count == 0)
            return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var item in handoffs)
            {
                if (_dataStore.FindChat(item.LinkedChatId) is null)
                    item.LinkedChatId = null;
                else
                    _hub?.NoteSenderLinks(transcript.ChatId);
            }
            foreach (var card in cards ?? [])
            {
                _hub?.FollowLinkedChat(card.LinkedChatId!.Value);
                if (_dataStore.FindChat(card.LinkedChatId) is { } chat)
                    RemoteProjector.ShowLinkedChat(card, chat);
            }
        });
    }

    /// <summary>
    /// Lumi 1.3 and earlier name a row by what they know of it, and read the whole window again when the PC names it
    /// otherwise. So what they don't know stays off their rows; whatever a row learns to say belongs here too.
    /// </summary>
    private static void KeepToOlderRows(IEnumerable<RemoteTranscriptItem> items)
    {
        foreach (var item in items)
        {
            if (item.Kind == RemoteProtocol.ItemKinds.User)
                item.LinkedChatId = null;
            item.QuoteMessageId = null;
            item.CanRetry = false;
            item.Skills = null;
            item.ReferencedChats = null;
            item.JobRunCount = null;
            item.CanWithdraw = false;
            item.CanEditSteer = false;
            foreach (var file in item.Attachments ?? [])
                file.SizeText = null;
        }
    }

    /// <summary>Leaves out what a phone asks for once it shows it: pictures, and what each source says.</summary>
    private static void OmitDetails(IEnumerable<RemoteTranscriptItem> items)
    {
        foreach (var item in items)
        {
            item.InlineImagesOnDemand = item.InlineImages is { Count: > 0 };
            if (item.Sources is { } sources && sources.Any(source => source.Snippet is not null))
            {
                item.SourceDetailsVersion = RemoteContentVersions.Version(
                    JsonSerializer.SerializeToUtf8Bytes(sources, RemoteJsonContext.Default.ListRemoteSource));
                foreach (var source in sources)
                    source.Snippet = null;
            }
        }
    }

    private async Task HandleSourcesAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.Request.QueryValue("chatId"), out var chatId)
            || !Guid.TryParse(context.Request.QueryValue("messageId"), out var messageId))
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentRequired", "chatId, messageId"), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var (exists, liveSources) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
            if (chat is null)
                return (false, (List<RemoteSource>?)null);
            var owner = RemoteProjector.ResolveChatOwner(_main, chatId);
            var message = owner?.CurrentChat?.Id == chatId
                ? owner.Messages.FirstOrDefault(item => item.Message.Id == messageId)?.Message
                : chat.Messages.FirstOrDefault(item => item.Id == messageId);
            return (true, message is { Role: "assistant" }
                ? RemoteProjector.BuildSources(message.Sources) ?? []
                : null);
        });
        var sources = liveSources;
        if (exists && sources is null
            && await _dataStore.FindStoredMessageAsync(chatId, messageId, cancellationToken).ConfigureAwait(false)
                is { Message: { Role: "assistant" } stored })
        {
            sources = RemoteProjector.BuildSources(stored.Sources) ?? [];
        }

        if (sources is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ChatNotFound, cancellationToken).ConfigureAwait(false);
            return;
        }

        await context.WriteJsonAsync(RemoteProjector.SerializeSourceDetails(sources), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleActivityAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.Request.QueryValue("chatId"), out var chatId))
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentRequired", "chatId"), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var activityId = context.Request.QueryValue("activityId");
        if (string.IsNullOrWhiteSpace(activityId))
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentRequired", "activityId"), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var cards = context.Request.QueryValue("work") == "cards";
        var grouped = await Dispatcher.UIThread.InvokeAsync(
            () => RemoteProjector.BuildGroupedActivityAsync(_dataStore, chatId, activityId, cards)).ConfigureAwait(false);
        if (grouped is not null)
        {
            await context.WriteJsonAsync(
                JsonSerializer.Serialize(grouped, RemoteJsonContext.Default.RemoteActivityDetails),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var capture = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
            if (chat is null)
                return null;

            var owner = RemoteProjector.ResolveChatOwner(_main, chatId);
            var workingDirectory = ChatViewModel.ResolveEffectiveWorkingDirectory(
                _dataStore,
                chat.ProjectId,
                chat.WorktreePath);
            var runningBackgroundToolCallIds =
                (owner ?? _main.ChatVM).GetRunningBackgroundShellIds(chatId);

            var transcriptWindow = _dataStore.GetTranscriptWindow(chat);
            var status = RemoteProjector.BuildStatus(_dataStore, owner ?? _main.ChatVM, chat);
            return new ActivityCapture(
                new Chat { Id = chat.Id, Title = chat.Title, IsCompanion = chat.IsCompanion },
                GetLiveTranscript(chat, owner).Messages?.Select(CloneMessageForRemote).ToList(),
                new TranscriptSource(transcriptWindow.IsLoaded, transcriptWindow.HistoryCount, transcriptWindow.TailStartSeq),
                workingDirectory,
                runningBackgroundToolCallIds,
                status.IsBusy || status.IsStreaming);
        });

        if (capture is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ChatNotFound, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var messages = await CreateMessageSourceAsync(
                capture.Chat.Id,
                capture.Source,
                capture.LoadedMessages,
                cancellationToken)
            .ConfigureAwait(false);
        var messageId = RemoteWorkCards.MessageOf(activityId);
        var isLatest = false;
        if (messages is RemoteMessageSource paged)
        {
            // Only the turn holding the activity is read from storage.
            var position = await FindMessagePositionAsync(
                    capture.Chat.Id, paged, capture.LoadedMessages, messageId, cancellationToken)
                .ConfigureAwait(false);
            var turnEnd = position is { } found ? paged.FindTurnEnd(found) : 0;
            isLatest = turnEnd == paged.Count;
            messages = position is { } index
                ? paged.Slice(paged.FindTurnStart(index), turnEnd)
                : [];
        }
        else if (RemoteProjector.FindTurn(messages, messageId) is (var start, var end))
        {
            isLatest = end == messages.Count;
            messages = messages.Skip(start).Take(end - start).ToList();
        }

        var details = cards
            ? int.TryParse(context.Request.QueryValue("diff"), NumberStyles.None, CultureInfo.InvariantCulture, out var place)
                ? await _workCards.BuildDiffAsync(
                    capture.Chat.Id,
                    messages,
                    activityId,
                    context.Request.QueryValue("step"),
                    place,
                    isWorking: isLatest && capture.IsWorking,
                    capture.WorkingDirectory,
                    cancellationToken).ConfigureAwait(false)
                : _workCards.BuildDetails(
                    capture.Chat.Id,
                    messages,
                    activityId,
                    context.Request.QueryValue("step"),
                    isWorking: isLatest && capture.IsWorking,
                    capture.RunningBackgroundToolCallIds,
                    RemoteWorkCards.FirstRowOf(activityId) is null
                        ? null
                        : await GetAuthorizedImagePathsAsync(capture.Chat.Id, capture.LoadedMessages, cancellationToken)
                            .ConfigureAwait(false),
                    capture.Chat.IsCompanion)
            : RemoteProjector.BuildActivityDetails(
                capture.Chat,
                messages,
                activityId,
                capture.WorkingDirectory,
                capture.RunningBackgroundToolCallIds,
                includeTechnicalDetails: context.Request.QueryValue("summary") != "true");
        if (details is null)
        {
            await WriteErrorAsync(context, 404, Loc.Remote_ActivityNotFound, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        OmitDetails(details.Rows ?? []);
        await context.WriteJsonAsync(
            JsonSerializer.Serialize(details, RemoteJsonContext.Default.RemoteActivityDetails),
            cancellationToken).ConfigureAwait(false);
    }

    // ── Transcript sources ──────────────────────────────────────────────────

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (long Version, IReadOnlySet<string> Paths)> _imagePathCache = new();

    private static (IEnumerable<ChatMessage>? Messages, int UnacknowledgedTailCount) GetLiveTranscript(
        Chat chat, ChatViewModel? owner)
    {
        if (owner?.GetStreamingAssistantMessage(chat.Id) is not { } streaming)
            return (chat.Messages.Count > 0 ? chat.Messages : null, 0);

        // A queued follow-up can record the partial reply before it finishes. In either case,
        // stop the read acknowledgement before the reply, not after its current position.
        var index = chat.Messages.IndexOf(streaming);
        return index < 0
            ? (chat.Messages.Append(streaming), 1)
            : (chat.Messages, chat.Messages.Count - index);
    }

    /// <summary>
    /// The chat's transcript by absolute position: the captured live messages after the stored
    /// history, which is read a page at a time only where a window reaches it.
    /// </summary>
    private async Task<IReadOnlyList<ChatMessage>> CreateMessageSourceAsync(
        Guid chatId,
        TranscriptSource source,
        IReadOnlyList<ChatMessage>? live,
        CancellationToken cancellationToken)
    {
        // A store without a database keeps whole transcripts in memory.
        if (!_dataStore.PersistsTranscripts)
            return live ?? [];

        if (source.IsLoaded)
        {
            return new RemoteMessageSource(
                (start, count) => _dataStore.ReadStoredMessagesByIndex(chatId, start, count),
                source.HistoryCount,
                live ?? [],
                (end, endSeq, max) => _dataStore.ReadStoredExchangeStartsBefore(chatId, end, endSeq, max));
        }

        if (live is not { Count: > 0 })
        {
            var stored = await _dataStore.CountStoredMessagesAsync(chatId, cancellationToken).ConfigureAwait(false);
            return new RemoteMessageSource(
                (start, count) => _dataStore.ReadStoredMessagesByIndex(chatId, start, count),
                stored,
                [],
                (end, endSeq, max) => _dataStore.ReadStoredExchangeStartsBefore(chatId, end, endSeq, max));
        }

        // Rare: messages were added while the chat was not loaded (a job's prompt). They are newer
        // than everything stored, and saved ones are stored too.
        var all = (await _dataStore.ReadPersistedChatMessagesAsync(chatId, cancellationToken).ConfigureAwait(false)).ToList();
        InteractionHistory.SettleInterrupted(all);
        var storedSeqs = all.Select(static message => message.StorageSeq).ToHashSet();
        all.AddRange(live.Where(message => message.StorageSeq <= 0 || !storedSeqs.Contains(message.StorageSeq)));
        return all;
    }

    /// <summary>The absolute position of a message (id in "N" form), from the live messages or storage.</summary>
    private async Task<int?> FindMessagePositionAsync(
        Guid chatId,
        RemoteMessageSource source,
        IReadOnlyList<ChatMessage>? live,
        string messageId,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(messageId, "N", out var id))
            return null;

        if (live is not null)
        {
            for (var index = 0; index < live.Count; index++)
            {
                if (live[index].Id == id)
                    return source.StoredCount + index;
            }
        }

        var stored = await _dataStore.FindStoredMessageAsync(chatId, id, cancellationToken).ConfigureAwait(false);
        return stored is { Index: var position } && position < source.StoredCount ? position : null;
    }

    /// <summary>
    /// The local image paths the whole chat made showable (attachments, announced files, viewed
    /// images), read through indexes and cached per stored version, plus the live messages' own.
    /// </summary>
    private async Task<IReadOnlySet<string>> GetAuthorizedImagePathsAsync(
        Guid chatId,
        IReadOnlyList<ChatMessage>? live,
        CancellationToken cancellationToken)
    {
        var version = _dataStore.GetChatContentVersion(chatId) ?? 0;
        IReadOnlySet<string> stored;
        if (_imagePathCache.TryGetValue(chatId, out var cached) && cached.Version == version)
        {
            stored = cached.Paths;
        }
        else
        {
            var sources = await _dataStore.ReadImageSourceMessagesAsync(chatId, cancellationToken).ConfigureAwait(false);
            stored = RemoteMarkdownImageFiles.BuildAuthorizedPaths(sources);
            if (_imagePathCache.Count > 64)
                _imagePathCache.Clear();
            _imagePathCache[chatId] = (version, stored);
        }

        if (live is not { Count: > 0 })
            return stored;

        var paths = new HashSet<string>(stored, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        paths.UnionWith(RemoteMarkdownImageFiles.BuildAuthorizedPaths(live));
        return paths;
    }

    private async Task HandleCommandAsync(
        RemoteHttpContext context,
        RemotePairedDevice device,
        CancellationToken cancellationToken)
    {
        var command = Deserialize(context.Request.Body, RemoteJsonContext.Default.RemoteCommand);
        if (command is null || string.IsNullOrWhiteSpace(command.Action))
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentRequired", "action"), cancellationToken).ConfigureAwait(false);
            return;
        }
        command.AuthenticatedDeviceId = device.DeviceId;
        if (device.IsComputer)
        {
            if (RemoteProtocol.Actions.IsPhoneOnly(command.Action))
            {
                await WriteErrorAsync(context, 403, Loc.Get("Hub_NotAllowed"), cancellationToken).ConfigureAwait(false);
                return;
            }
            command.KeepHostInBackground = true;
        }
        if (!IsCompatibleCommand(command))
        {
            var mismatch = new RemoteCommandResult
            {
                Error = Loc.Get("Remote_ProtocolRequired", RemoteProtocol.Version),
                RequestId = command.RequestId
            };
            await context.WriteJsonAsync(
                    JsonSerializer.Serialize(mismatch, RemoteJsonContext.Default.RemoteCommandResult),
                    cancellationToken,
                    409)
                .ConfigureAwait(false);
            return;
        }

        var result = command.Action switch
        {
            RemoteProtocol.Actions.RevokeDevice =>
                await RevokeRequestingDeviceAsync(device, cancellationToken).ConfigureAwait(false),
            RemoteProtocol.Actions.TestNotification =>
                await SendTestNotificationToAsync(device, command.RequestId).ConfigureAwait(false),
            RemoteProtocol.Actions.RegisterWebPush =>
                await RegisterWebPushAsync(device, command, cancellationToken).ConfigureAwait(false),
            RemoteProtocol.Actions.UnregisterWebPush =>
                await SetWebPushAsync(device, null, command.RequestId, cancellationToken).ConfigureAwait(false),
            RemoteProtocol.Actions.VoiceStatus =>
                VoiceCommandResult(await _voice.GetStateAsync().ConfigureAwait(false), command.RequestId),
            RemoteProtocol.Actions.InstallVoice =>
                VoiceCommandResult(await _voice.InstallAsync().ConfigureAwait(false), command.RequestId),
            RemoteProtocol.Actions.CancelVoiceInstall =>
                VoiceCommandResult(await _voice.CancelInstallAsync().ConfigureAwait(false), command.RequestId),
            _ => await ExecuteCommandDeduplicatedAsync(device, command).ConfigureAwait(false)
        };

        await context.WriteJsonAsync(
            JsonSerializer.Serialize(result, RemoteJsonContext.Default.RemoteCommandResult),
            cancellationToken,
            result.Ok ? 200 : 400).ConfigureAwait(false);
    }

    private static RemoteCommandResult VoiceCommandResult(RemoteVoiceState state, string? requestId) =>
        new() { Ok = true, Voice = state, RequestId = requestId };

    /// <summary>
    /// A piece of a phone's dictation: its audio since the last piece, transcribed on this computer as it arrives. The
    /// last piece is answered with the words heard. Failures the phone can act on are answered in the result.
    /// </summary>
    private async Task HandleVoiceAsync(
        RemoteHttpContext context,
        RemotePairedDevice device,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.Request.QueryValue(RemoteVoice.Query.Session), out var session) || session == Guid.Empty)
        {
            await WriteErrorAsync(
                    context, 400, Loc.Get("Remote_ArgumentRequired", RemoteVoice.Query.Session), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        RemoteVoiceResult result;
        if (context.Request.QueryValue(RemoteVoice.Query.Cancel) == "1")
        {
            _voice.Cancel(device.DeviceId, session);
            result = new RemoteVoiceResult { Ok = true };
        }
        else
        {
            var audio = context.Request.RawBody ?? [];
            if (!int.TryParse(
                    context.Request.QueryValue(RemoteVoice.Query.Sequence),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var sequence)
                || audio.Length % 2 != 0)
            {
                await WriteErrorAsync(
                        context, 400, Loc.Get("Remote_ArgumentRequired", RemoteVoice.Query.Sequence), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            result = await _voice.ReceiveAsync(
                    device.DeviceId,
                    session,
                    sequence,
                    audio,
                    context.Request.QueryValue(RemoteVoice.Query.Final) == "1",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await context.WriteJsonAsync(
                JsonSerializer.Serialize(result, RemoteJsonContext.Default.RemoteVoiceResult),
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static bool IsCompatibleCommand(RemoteCommand command) =>
        command.ProtocolVersion == RemoteProtocol.Version;

    private async Task<RemoteCommandResult> RevokeRequestingDeviceAsync(
        RemotePairedDevice device,
        CancellationToken cancellationToken)
    {
        return await RevokeDeviceAsync(device.DeviceId, cancellationToken).ConfigureAwait(false)
            ? new RemoteCommandResult { Ok = true, Message = Loc.Remote_DeviceRevoked }
            : new RemoteCommandResult { Ok = false, Error = Loc.Remote_DeviceRevocationSaveFailed };
    }

    public async Task<bool> RevokeDeviceAsync(
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        if (!CanManageSecurityState)
            return false;

        RemotePairedDevice? existing;
        lock (_deviceAuthorizationGate)
        {
            existing = _dataStore.SnapshotRemotePairedDevices().FirstOrDefault(candidate =>
                string.Equals(candidate.DeviceId, deviceId, StringComparison.Ordinal));
            if (existing is null || !_dataStore.RemoveRemotePairedDevice(deviceId))
                return false;

            DisposeDeviceStreamsLocked(deviceId);
        }

        try
        {
            await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_deviceAuthorizationGate)
                _dataStore.UpsertRemotePairedDevice(existing);
            Trace.TraceWarning($"[Remote] Device revocation could not be persisted: {ex.Message}");
            return false;
        }

        StateChanged?.Invoke();
        return true;
    }

    private Task<RemoteCommandResult> ExecuteCommandDeduplicatedAsync(
        RemotePairedDevice device,
        RemoteCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.RequestId))
            return ExecuteRouterCommandAsync(command, requestId: null);

        var requestId = command.RequestId;
        if (requestId.Length > 128)
        {
            return Task.FromResult(new RemoteCommandResult
            {
                Error = Loc.Remote_RequestIdTooLong,
                RequestId = requestId
            });
        }

        var key = new CommandDedupKey(device.DeviceId, requestId);
        var signature = BuildCommandSignature(command);
        TaskCompletionSource<RemoteCommandResult>? completion = null;
        CommandDedupEntry entry;

        lock (_commandGate)
        {
            PruneCommandRequestsLocked(DateTimeOffset.UtcNow);
            if (_commandRequests.TryGetValue(key, out entry!))
            {
                if (!string.Equals(entry.Signature, signature, StringComparison.Ordinal))
                {
                    return Task.FromResult(new RemoteCommandResult
                    {
                        Error = Loc.Remote_RequestIdReused,
                        RequestId = requestId
                    });
                }

                return entry.Task;
            }

            var deviceRequestCount = _commandRequests.Keys.Count(candidate =>
                string.Equals(candidate.DeviceId, device.DeviceId, StringComparison.Ordinal));
            if (deviceRequestCount >= MaxTrackedCommandRequestsPerDevice
                || _commandRequests.Count >= MaxTrackedCommandRequestsTotal)
            {
                return Task.FromResult(new RemoteCommandResult
                {
                    Error = Loc.Remote_CommandCapacityReached,
                    RequestId = requestId
                });
            }

            completion = new TaskCompletionSource<RemoteCommandResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            entry = new CommandDedupEntry(signature, completion.Task, DateTimeOffset.UtcNow);
            _commandRequests.Add(key, entry);
        }

        _ = CompleteCommandRequestAsync(key, entry, completion, command, requestId);
        return entry.Task;
    }

    private async Task CompleteCommandRequestAsync(
        CommandDedupKey key,
        CommandDedupEntry entry,
        TaskCompletionSource<RemoteCommandResult> completion,
        RemoteCommand command,
        string requestId)
    {
        RemoteCommandResult result;
        try
        {
            result = await ExecuteRouterCommandAsync(command, requestId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = new RemoteCommandResult { Error = ex.Message, RequestId = requestId };
        }

        completion.TrySetResult(result);
        lock (_commandGate)
        {
            if (_commandRequests.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                current.CompletedAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task<RemoteCommandResult> ExecuteRouterCommandAsync(
        RemoteCommand command,
        string? requestId)
    {
        // The operation is owned by the server, not by one HTTP response. If a phone times out or
        // drops its socket, the original command keeps running and a retry can await this same task.
        var result = await Dispatcher.UIThread
            .InvokeAsync(() => _router.ExecuteAsync(command, _cts.Token))
            .ConfigureAwait(false);
        result.RequestId = requestId;
        return result;
    }

    private void PruneCommandRequestsLocked(DateTimeOffset now)
    {
        foreach (var key in _commandRequests
                     .Where(pair => pair.Value.CompletedAt is { } completedAt
                                    && now - completedAt >= CommandResultRetention)
                     .Select(static pair => pair.Key)
                     .ToList())
        {
            _commandRequests.Remove(key);
        }

        foreach (var key in _commandRequests
                     .Where(pair => pair.Value.CompletedAt is null
                                    && now - pair.Value.CreatedAt >= IncompleteCommandRetention)
                     .Select(static pair => pair.Key)
                     .ToList())
        {
            _commandRequests.Remove(key);
        }

        // Never evict a completed result before the documented retention window. When the table is
        // full, new commands receive backpressure above instead of turning an outcome-unknown retry
        // into a duplicate send.
    }

    private static string BuildCommandSignature(RemoteCommand command)
    {
        var canonical = new StringBuilder();
        Append(command.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Append(command.Action);
        foreach (var (key, value) in command.Arguments.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            Append(key);
            Append(value);
        }
        if (command.ChatReferences is { Length: > 0 } references)
        {
            canonical.Append('|');
            foreach (var reference in references)
            {
                Append(reference?.ChatId.ToString("D"));
                Append(reference?.InlineText);
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));

        void Append(string? value)
        {
            if (value is null)
            {
                canonical.Append("-1:");
                return;
            }

            canonical.Append(value.Length).Append(':').Append(value);
        }
    }

    /// <summary>
    /// Receives a file from the phone and drops it somewhere Lumi can read.
    ///
    /// <para>Lumi runs on the PC and reads files by path, so "attach a file from my phone" means
    /// getting the bytes across and handing back a path. Files land in a per-run temp folder rather
    /// than anywhere the user keeps things, so an attachment can never overwrite real work, and the
    /// display name is kept as untrusted metadata, while the model-visible path uses an opaque
    /// generated basename so a hostile filename cannot become prompt text.</para>
    /// </summary>
    private async Task HandleUploadAsync(
        RemoteHttpContext context,
        RemotePairedDevice device,
        CancellationToken cancellationToken)
    {
        if (context.RequestBody is not { } requestBody)
        {
            await WriteErrorAsync(context, 400, Loc.Remote_RawUploadBodyRequired, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        string originalName;
        try
        {
            originalName = Encoding.UTF8.GetString(
                Convert.FromBase64String(
                    context.Request.Header(RemoteProtocol.UploadFileNameHeader) ?? ""));
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            await WriteErrorAsync(context, 400, Loc.Remote_InvalidFileNameHeader, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (originalName.Length > RemoteProtocol.MobileFileNameLimit)
        {
            await WriteErrorAsync(context, 400, Loc.Remote_FileNameTooLarge, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (context.Request.ContentLength > RemoteProtocol.MaxUploadBytes)
        {
            await WriteErrorAsync(context, 413, Loc.Remote_UploadTooLarge, cancellationToken).ConfigureAwait(false);
            return;
        }

        var displayName = SanitizeUploadDisplayName(originalName);
        var browserField = context.Request.QueryValue("browserField");
        var browserToken = browserField is null ? null :
            await BrowserUploadLifetimeAsync(context.Request, device, browserField);
        if (browserField is not null && browserToken is null)
        {
            context.KeepAlive = false;
            await WriteErrorAsync(context, 409, Loc.Get("Remote_ArgumentInvalid", "browserField"), cancellationToken);
            return;
        }
        if (browserField is not null)
            displayName = DroppedFileMaterializer.SanitizeFileName(displayName);
        using var transfer = browserToken.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, browserToken.Value) : null;
        cancellationToken = transfer?.Token ?? cancellationToken;
        var root = GetMobileUploadRoot();
        var deviceFolder = Path.Combine(root, GetDeviceUploadFolderName(device.DeviceId));
        string target;
        await _uploadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsurePrivateDirectory(root);
            CleanupStaleMobileUploads(root, DateTimeOffset.UtcNow);
            EnsurePrivateDirectory(deviceFolder);

            var requestBytes = Math.Max(0, context.Request.ContentLength);
            var deviceBytes = GetDirectorySize(deviceFolder);
            var totalBytes = GetDirectorySize(root);
            if (!CanAcceptUpload(deviceBytes, totalBytes, requestBytes))
            {
                await WriteErrorAsync(
                        context,
                        507,
                        Loc.Remote_UploadStorageFull,
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            target = await WriteMobileUploadAsync(
                    deviceFolder,
                    displayName,
                    browserField is not null,
                    requestBody,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _uploadGate.Release();
        }

        if (browserField is not null)
        {
            if (!await AttachBrowserFileAsync(context.Request, device, browserField, target))
            {
                await WriteErrorAsync(context, 409, Loc.Get("Remote_ArgumentInvalid", "browserField"), cancellationToken);
                return;
            }
        }

        await context.WriteJsonAsync(
            JsonSerializer.Serialize(
                new RemoteUploadResponse { Ok = true, Path = browserField is null ? target : null, FileName = displayName },
                RemoteJsonContext.Default.RemoteUploadResponse),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> WriteMobileUploadAsync(
        string folder,
        string displayName,
        bool forBrowser,
        RemoteRequestBody requestBody,
        CancellationToken cancellationToken)
    {
        const int maxNameAttempts = 8;
        for (var attempt = 1; attempt <= maxNameAttempts; attempt++)
        {
            // WebView2 exposes the leaf name to the site. Isolate that upload in its own opaque
            // directory; chat attachments still use a generated leaf because their paths reach the model.
            string target;
            if (forBrowser)
                target = Path.Combine(DroppedFileMaterializer.CreateDropDirectory(folder), displayName);
            else
            {
                var suffix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
                target = Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{suffix}{GetSafeUploadExtension(displayName)}");
            }

            FileStream? stream = null;
            try
            {
                // CreateNew is the collision boundary. Two simultaneous uploads can never truncate
                // one another even if they carry the same leaf name and arrive in the same second.
                stream = new FileStream(
                    target,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read,
                    81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                SetPrivateFileMode(target);
                await requestBody.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                await stream.DisposeAsync().ConfigureAwait(false);
                return target;
            }
            catch (IOException ex) when (stream is null && File.Exists(target))
            {
                // A random-name collision is extraordinarily unlikely, but retry it atomically.
                if (attempt == maxNameAttempts)
                    throw new IOException(Loc.Remote_UploadPathAllocationFailed, ex);
            }
            catch
            {
                if (stream is not null)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    try { File.Delete(target); }
                    catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                    {
                        // Best-effort cleanup of a canceled/failed partial upload that this request
                        // successfully created. Never delete a path whose CreateNew failed.
                    }
                }

                throw;
            }
        }

        throw new IOException(Loc.Remote_UploadPathAllocationFailed);
    }

    internal static string SanitizeUploadDisplayName(string originalName)
    {
        var normalized = originalName.Replace('\\', '/');
        var separator = normalized.LastIndexOf('/');
        var leaf = separator >= 0 ? normalized[(separator + 1)..] : normalized;
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(leaf.Select(character =>
        {
            var category = char.GetUnicodeCategory(character);
            return char.IsControl(character)
                   || category is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                   || invalid.Contains(character)
                ? '_'
                : character;
        }).ToArray());

        return string.IsNullOrWhiteSpace(sanitized) ? Loc.Remote_AttachmentFallbackName : sanitized;
    }

    internal static string GetSafeUploadExtension(string displayName)
    {
        var extension = Path.GetExtension(displayName);
        if (extension.Length is < 2 or > 17)
            return "";

        for (var index = 1; index < extension.Length; index++)
        {
            var character = extension[index];
            if (character is not (>= 'a' and <= 'z')
                && character is not (>= 'A' and <= 'Z')
                && character is not (>= '0' and <= '9'))
            {
                return "";
            }
        }

        return extension.ToLowerInvariant();
    }

    private async Task HandleEventsAsync(
        RemoteHttpContext context,
        RemotePairedDevice device,
        CancellationToken cancellationToken)
    {
        if (_hub is not { } hub)
        {
            await WriteErrorAsync(context, 500, Loc.Remote_ServerNotRunning, cancellationToken).ConfigureAwait(false);
            return;
        }

        var subscription = ReadEventSubscription(context.Request);
        var snapshot = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // What the phone's new chat can start on, as when the composer's picker opens here. News of it follows on the stream.
            if (subscription.IncludeLaunchpad)
                _ = _main.ChatVM.RefreshAgentModelsAsync();
            return RemoteProjector.BuildSnapshot(
                _dataStore,
                _main,
                _main.ChatVM.NewChatModels,
                includeChatList: !subscription.ScopedPayloads || subscription.IncludeChatList,
                scoped: subscription.ScopedPayloads,
                includeLaunchpad: subscription.IncludeLaunchpad,
                libraryCatalogOnly: subscription.ScopedPayloads && !subscription.IncludeLibrary);
        });
        RemoteContentVersions.ApplySectionVersions(
            snapshot,
            RemoteProtocol.SnapshotSections.ParseKnown(context.Request.QueryValue("known")));
        var snapshotJson = JsonSerializer.Serialize(snapshot, RemoteJsonContext.Default.RemoteSnapshot);
        if (Encoding.UTF8.GetByteCount(snapshotJson) > RemoteProtocol.MaxSnapshotJsonBytes)
        {
            await WriteErrorAsync(context, 507, Loc.Remote_SnapshotTooLarge, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var stream = await context.BeginEventStreamAsync(cancellationToken).ConfigureAwait(false);
        RemoteEventClient? client = null;

        try
        {
            client = await TryRegisterEventClientAsync(
                    hub,
                    stream,
                    device,
                    new RemoteEventFrame(RemoteProtocol.Events.Snapshot, snapshotJson),
                    context.RemoteEndPoint,
                    context.LocalEndPoint,
                    cancellationToken,
                    subscription,
                    snapshot.SettingsVersion,
                    snapshot.NewChat is { } launchpad
                        ? RemoteContentVersions.Version(JsonSerializer.SerializeToUtf8Bytes(
                            launchpad, RemoteJsonContext.Default.RemoteNewChatExperience))
                        : null)
                .ConfigureAwait(false);
            if (client is null)
            {
                return;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            var webKit = context.Request.Header("User-Agent") is { } agent
                && agent.Contains("AppleWebKit/", StringComparison.Ordinal)
                && !agent.Contains("Chrome/", StringComparison.Ordinal);
            await client.RunAsync(linked.Token, pingAfterBootstrap: webKit).ConfigureAwait(false);
        }

        finally
        {
            if (client is not null)
            {
                _streams.TryRemove(client.Id, out _);
                hub.RemoveClient(client);
            }

            await context.CompleteEventStreamAsync(stream).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The phone's notification stream: no snapshot, only what is waiting on the phone first, then
    /// notifications and their dismissals as they happen, and a rare ping in between.
    /// </summary>
    private async Task HandleNotificationsAsync(
        RemoteHttpContext context,
        RemotePairedDevice device,
        CancellationToken cancellationToken)
    {
        if (_hub is null)
        {
            await WriteErrorAsync(context, 500, Loc.Remote_ServerNotRunning, cancellationToken).ConfigureAwait(false);
            return;
        }

        var stream = await context.BeginEventStreamAsync(cancellationToken).ConfigureAwait(false);
        RemoteEventClient? client = null;
        try
        {
            client = await TryRegisterNotificationClientAsync(
                    stream,
                    device,
                    context.RemoteEndPoint,
                    context.LocalEndPoint,
                    cancellationToken)
                .ConfigureAwait(false);
            if (client is null)
                return;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            _ = CloseWhenPhoneLeavesAsync(context.Stream, client, linked.Token);
            await client.RunAsync(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            if (client is not null)
            {
                _streams.TryRemove(client.Id, out _);
                _phoneNotifications.RemoveListener(client);
                client.Dispose();
            }

            await context.CompleteEventStreamAsync(stream).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The phone sends nothing on this connection after its request, so the end of what it sends is
    /// the phone leaving: the stream stops at once rather than at the next ping, minutes later.
    /// </summary>
    private static async Task CloseWhenPhoneLeavesAsync(
        Stream connection,
        RemoteEventClient client,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[64];
        try
        {
            while (await connection.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException
                                       or SocketException)
        {
        }

        client.Dispose();
    }

    /// <summary>
    /// Registers a notification stream under the same checks as the live event stream, and with the
    /// same <see cref="_streams"/> registry, so revoking the device or changing the network closes it.
    /// The stream then learns what is waiting and joins the listeners in one step on the UI thread,
    /// where notifications are delivered and taken down, so nothing in between passes it by.
    /// </summary>
    private async Task<RemoteEventClient?> TryRegisterNotificationClientAsync(
        Stream stream,
        RemotePairedDevice device,
        EndPoint? remoteEndPoint,
        EndPoint? localEndPoint,
        CancellationToken cancellationToken)
    {
        var client = await TryRegisterPrivateStreamAsync(stream, device, remoteEndPoint, localEndPoint, cancellationToken)
            .ConfigureAwait(false);
        if (client is null)
            return null;

        // A stream closed meanwhile (the device was revoked, the network changed) takes nothing.
        var joined = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!client.Enqueue(_phoneNotifications.BuildSyncFrame()))
                return false;

            _phoneNotifications.AddListener(client);
            return true;
        });
        if (joined)
            return client;

        _streams.TryRemove(client.Id, out _);
        client.Dispose();
        return null;
    }

    private async Task<RemoteEventClient?> TryRegisterPrivateStreamAsync(
        Stream stream, RemotePairedDevice device, EndPoint? remoteEndPoint, EndPoint? localEndPoint,
        CancellationToken cancellationToken)
    {
        RemoteEventClient client;
        await _networkPolicyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsAllowedCaller(
                    remoteEndPoint,
                    localEndPoint,
                    _dataStore.Data.Settings.RemoteAllowInsecureLan,
                    _tailscaleAddresses,
                    SelectedLocalNetworkAddress,
                    _dataStore.Data.Settings.RemoteUseDevTunnel)
                || (_dataStore.Data.Settings.RemoteUseDevTunnel && DevTunnelOrigin is null))
            {
                return null;
            }

            lock (_deviceAuthorizationGate)
            {
                if (!IsDeviceAuthorizedLocked(device))
                    return null;

                client = new RemoteEventClient(stream, device.DeviceId);
                _streams[client.Id] = client;
            }
        }
        finally
        {
            _networkPolicyGate.Release();
        }

        return client;
    }

    private async Task<RemoteCommandResult> SendTestNotificationToAsync(RemotePairedDevice device, string? requestId)
    {
        var test = await _phoneNotifications.SendTestAsync(device.DeviceId).ConfigureAwait(false);
        return test switch
        {
            { Heard: > 0 } => new RemoteCommandResult
            {
                Ok = true, Message = Loc.Remote_TestNotificationSent, RequestId = requestId
            },
            { PushError: { } error } => new RemoteCommandResult
            {
                Ok = false, Error = Loc.Get("Remote_TestNotificationPushFailed", error), RequestId = requestId
            },
            _ => new RemoteCommandResult
            {
                Ok = false, Error = Loc.Remote_TestNotificationNoListener, RequestId = requestId
            }
        };
    }

    private Task<RemoteCommandResult> RegisterWebPushAsync(
        RemotePairedDevice device,
        RemoteCommand command,
        CancellationToken cancellationToken)
    {
        var subscription = WebPush.ReadSubscription(command.Get("endpoint"), command.Get("p256dh"), command.Get("auth"));
        return subscription is null
            ? Task.FromResult(new RemoteCommandResult
            {
                Ok = false, Error = Loc.Remote_WebPushUnsupported, RequestId = command.RequestId
            })
            : SetWebPushAsync(device, subscription, command.RequestId, cancellationToken);
    }

    /// <summary>
    /// Sets or forgets where the requesting browser takes notifications. A browser registers each
    /// time it opens, so an unchanged subscription is not saved again.
    /// </summary>
    private async Task<RemoteCommandResult> SetWebPushAsync(
        RemotePairedDevice device,
        RemoteWebPushSubscription? subscription,
        string? requestId,
        CancellationToken cancellationToken)
    {
        lock (_deviceAuthorizationGate)
        {
            // Revoking the device meanwhile also took its subscription.
            if (!IsDeviceAuthorizedLocked(device))
                return new RemoteCommandResult { Ok = false, Error = Loc.Remote_DeviceRevoked, RequestId = requestId };

            var current = _dataStore.SnapshotRemotePairedDevices()
                .FirstOrDefault(candidate => string.Equals(candidate.DeviceId, device.DeviceId, StringComparison.Ordinal));
            if (current is null || Equals(current.WebPush, subscription))
                return new RemoteCommandResult { Ok = current is not null, RequestId = requestId };

            _dataStore.SetRemoteWebPush(device.DeviceId, subscription);
        }

        _phoneNotifications.OnSubscriptionsChanged();
        try
        {
            await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The subscription works from memory and goes out with the next save.
            Trace.TraceWarning($"[Remote] Could not save a browser's push subscription: {ex.Message}");
        }

        return new RemoteCommandResult { Ok = true, RequestId = requestId };
    }

    private async Task HandleSubscriptionAsync(
        RemoteHttpContext context,
        RemotePairedDevice device,
        CancellationToken cancellationToken)
    {
        if (_hub is not { } hub)
        {
            await WriteErrorAsync(context, 500, Loc.Remote_ServerNotRunning, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var subscription = Deserialize(
            context.Request.Body,
            RemoteJsonContext.Default.RemoteEventSubscription);
        if (subscription is null || subscription.Generation < 0)
        {
            await WriteErrorAsync(context, 400, Loc.Remote_ValidSubscriptionRequired, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await hub.UpdateSubscriptionAsync(device.DeviceId, subscription).ConfigureAwait(false);
        await context.WriteJsonAsync("{}", cancellationToken).ConfigureAwait(false);
    }

    private static RemoteEventSubscription ReadEventSubscription(RemoteHttpRequest request)
    {
        var subscription = new RemoteEventSubscription
        {
            IsForeground = !bool.TryParse(request.QueryValue("foreground"), out var foreground)
                           || foreground,
            IncludeChatList = bool.TryParse(request.QueryValue("chats"), out var chats) && chats,
            IncludeLibrary = bool.TryParse(request.QueryValue("library"), out var library) && library,
            CompactTranscript = bool.TryParse(
                request.QueryValue("compact"),
                out var compact) && compact
        };
        if (long.TryParse(
                request.QueryValue("generation"),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var generation)
            && generation >= 0)
        {
            subscription.Generation = generation;
        }
        if (Guid.TryParse(request.QueryValue("chatId"), out var chatId))
            subscription.ChatId = chatId;
        if (Guid.TryParse(request.QueryValue("windowId"), out var windowId))
            subscription.WindowId = windowId;
        subscription.StreamIntervalMs = ParseBoundedInt(
            request.QueryValue("streamMs"),
            0,
            0,
            RemoteProtocol.MaxStreamIntervalMs);
        subscription.CompactStatus =
            bool.TryParse(request.QueryValue("compactStatus"), out var compactStatus) && compactStatus;
        subscription.ChatRowPatches =
            bool.TryParse(request.QueryValue("rowPatches"), out var rowPatches) && rowPatches;
        subscription.IsChatCovered = bool.TryParse(request.QueryValue("covered"), out var covered) && covered;
        subscription.ScopedPayloads = bool.TryParse(request.QueryValue("scoped"), out var scoped) && scoped;
        subscription.LoadUnfilteredChatList = bool.TryParse(request.QueryValue("loadChats"), out var loadChats) && loadChats;
        subscription.IncludeLaunchpad = bool.TryParse(request.QueryValue("launchpad"), out var launchpad) && launchpad;
        subscription.OpenWork = request.QueryValue("work")?.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (Enum.TryParse<RemoteTranscriptInterest>(request.QueryValue("transcript"), out var interest)
            && Enum.IsDefined(interest))
        {
            subscription.TranscriptInterest = interest;
        }
        return subscription;
    }

    private static int ParseBoundedInt(string? raw, int fallback, int minimum, int maximum) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, minimum, maximum)
            : fallback;

    internal static int ResolveTranscriptWindowLimit(
        string? raw,
        int? beforeMessageIndex,
        bool compact = false) =>
        ParseBoundedInt(
            raw,
            beforeMessageIndex is null
                ? compact
                    ? RemoteProtocol.InitialCompactTranscriptWindowVisibleItemLimit
                    : RemoteProtocol.InitialTranscriptWindowRawMessageLimit
                : compact
                    ? RemoteProtocol.CompactTranscriptWindowVisibleItemLimit
                    : RemoteProtocol.TranscriptWindowRawMessageLimit,
            1,
            compact
                ? RemoteProtocol.CompactTranscriptWindowVisibleItemLimit
                : RemoteProtocol.TranscriptWindowRawMessageLimit);

    // ── Auth ────────────────────────────────────────────────────────────────────────────────

    internal static string GetMobileUploadRoot() =>
        DataStore.UsesIsolatedProfile
        ? Path.Combine(DataStore.AppDirectory, "mobile-uploads")
        : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lumi",
            "mobile-uploads");

    private static string GetDeviceUploadFolderName(string deviceId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(deviceId));
        return $"device-{Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant()}";
    }

    private static long GetDirectorySize(string folder)
    {
        try
        {
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total = checked(total + new FileInfo(file).Length);
                }

                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            return total;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    internal static bool CanAcceptUpload(long deviceBytes, long totalBytes, long requestBytes) =>
        requestBytes >= 0
        && deviceBytes <= RemoteProtocol.MaxUploadBytesPerDevice - requestBytes
        && totalBytes <= RemoteProtocol.MaxUploadBytesTotal - requestBytes;

    private static void EnsurePrivateDirectory(string folder)
    {
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void SetPrivateFileMode(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    internal static void CleanupStaleMobileUploads(string folder, DateTimeOffset now)
    {
        var cutoff = now.UtcDateTime - MobileUploadRetention;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file still being written or held by another process can wait for the next
                    // server start/upload; cleanup must never make the remote server unavailable.
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            // The temp directory is best-effort and may disappear between existence checks.
        }

        try
        {
            foreach (var directory in Directory
                         .EnumerateDirectories(folder, "*", SearchOption.AllDirectories)
                         .OrderByDescending(static path => path.Length))
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
        }
    }

    private readonly record struct CommandDedupKey(string DeviceId, string RequestId);

    private sealed class CommandDedupEntry(
        string signature,
        Task<RemoteCommandResult> task,
        DateTimeOffset createdAt)
    {
        public string Signature { get; } = signature;
        public Task<RemoteCommandResult> Task { get; } = task;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public DateTimeOffset? CompletedAt { get; set; }
    }

    private bool TryAuthorize(RemoteHttpRequest request, out RemotePairedDevice device)
    {
        var token = request.Header(RemoteProtocol.DeviceTokenHeader);
        if (string.IsNullOrWhiteSpace(token))
        {
            device = null!;
            return false;
        }

        lock (_deviceAuthorizationGate)
            return TryAuthorizeLocked(token, out device);
    }

    private bool TryAuthorizeLocked(string token, out RemotePairedDevice device)
    {
        device = null!;
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        foreach (var candidate in _dataStore.SnapshotRemotePairedDevices())
        {
            if (candidate.Token.Length == token.Length
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate.Token), tokenBytes))
            {
                device = candidate;
                return true;
            }
        }

        return false;
    }

    internal bool TryRegisterEventClient(
        RemoteEventHub hub,
        Stream stream,
        RemotePairedDevice device,
        RemoteEventFrame initialFrame,
        [NotNullWhen(true)]
        out RemoteEventClient? client,
        RemoteEventSubscription? subscription = null,
        string? initialCatalogVersion = null,
        string? initialLaunchpadVersion = null)
    {
        lock (_deviceAuthorizationGate)
        {
            if (!IsDeviceAuthorizedLocked(device))
            {
                client = null;
                return false;
            }

            client = hub.AddClient(stream, device.DeviceId, initialFrame, subscription, initialCatalogVersion, initialLaunchpadVersion);
            _streams[client.Id] = client;
            return true;
        }
    }

    internal async Task<RemoteEventClient?> TryRegisterEventClientAsync(
        RemoteEventHub hub,
        Stream stream,
        RemotePairedDevice device,
        RemoteEventFrame initialFrame,
        EndPoint? remoteEndPoint,
        EndPoint? localEndPoint,
        CancellationToken cancellationToken,
        RemoteEventSubscription? subscription = null,
        string? initialCatalogVersion = null,
        string? initialLaunchpadVersion = null)
    {
        await _networkPolicyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsAllowedCaller(
                    remoteEndPoint,
                    localEndPoint,
                    _dataStore.Data.Settings.RemoteAllowInsecureLan,
                    _tailscaleAddresses,
                    SelectedLocalNetworkAddress,
                    _dataStore.Data.Settings.RemoteUseDevTunnel)
                || (_dataStore.Data.Settings.RemoteUseDevTunnel && DevTunnelOrigin is null))
            {
                return null;
            }

            return TryRegisterEventClient(hub, stream, device, initialFrame, out var client, subscription,
                    initialCatalogVersion, initialLaunchpadVersion)
                ? client
                : null;
        }
        finally
        {
            _networkPolicyGate.Release();
        }
    }

    private bool IsDeviceAuthorizedLocked(RemotePairedDevice device)
    {
        var current = _dataStore.SnapshotRemotePairedDevices().FirstOrDefault(candidate =>
            string.Equals(candidate.DeviceId, device.DeviceId, StringComparison.Ordinal));
        if (current is null || current.Token.Length != device.Token.Length)
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(current.Token),
            Encoding.UTF8.GetBytes(device.Token));
    }

    private void DisposeDeviceStreamsLocked(string deviceId)
    {
        EndBrowserSessions(deviceId);
        _deviceTunnelAccess.Remove(deviceId);
        _voice.CancelDevice(deviceId);
        foreach (var stream in _streams.Values.Where(stream =>
                     string.Equals(stream.DeviceId, deviceId, StringComparison.Ordinal)))
        {
            stream.Dispose();
        }
    }

    /// <summary>
    /// Refuses anything that is not loopback, a verified Tailscale socket, or a private peer that
    /// reached the single local interface selected for onboarding. RFC6598 addresses alone do not
    /// prove Tailscale: enterprise and carrier networks may route the same range without WireGuard.
    /// </summary>
    internal static bool IsPrivateCaller(EndPoint? endPoint)
    {
        if (endPoint is not IPEndPoint ipEndPoint)
            return false;

        var address = ipEndPoint.Address;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] switch
            {
                10 => true,
                100 => bytes[1] >= 64 && bytes[1] <= 127,
                127 => true,
                172 => bytes[1] >= 16 && bytes[1] <= 31,
                192 => bytes[1] == 168,
                169 => bytes[1] == 254,
                _ => false
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (address.GetAddressBytes()[0] & 0xFE) == 0xFC;

        return false;
    }

    internal static bool IsAllowedCaller(
        EndPoint? remoteEndPoint,
        EndPoint? localEndPoint,
        bool allowInsecureLan,
        IReadOnlySet<IPAddress>? verifiedTailscaleAddresses = null,
        IPAddress? selectedLocalNetworkAddress = null,
        bool useDevTunnel = false)
    {
        if (remoteEndPoint is not IPEndPoint remoteIpEndPoint)
            return false;

        var remoteAddress = NormalizeAddress(remoteIpEndPoint.Address);

        if (useDevTunnel)
        {
            return IPAddress.IsLoopback(remoteAddress)
                   && localEndPoint is IPEndPoint local
                   && IPAddress.IsLoopback(NormalizeAddress(local.Address));
        }

        if (IPAddress.IsLoopback(remoteAddress))
            return true;

        var localAddress = localEndPoint is IPEndPoint localIpEndPoint
            ? NormalizeAddress(localIpEndPoint.Address)
            : null;
        var isVerifiedTailscaleSocket = !allowInsecureLan
                                        && localAddress is not null
                                        && verifiedTailscaleAddresses?.Contains(localAddress) == true
                                        && IsTailscaleAddress(remoteAddress);
        var isSelectedLocalNetworkSocket = allowInsecureLan
                                           && localAddress is not null
                                           && selectedLocalNetworkAddress is not null
                                           && localAddress.Equals(
                                               NormalizeAddress(selectedLocalNetworkAddress))
                                           && IsPrivateCaller(
                                               new IPEndPoint(
                                                   remoteAddress,
                                                   remoteIpEndPoint.Port));

        return isVerifiedTailscaleSocket
               || isSelectedLocalNetworkSocket;
    }

    internal static bool IsAllowedHost(
        RemoteHttpRequest request,
        EndPoint? localEndPoint)
    {
        var hostHeader = request.Header("Host");
        if (string.IsNullOrWhiteSpace(hostHeader)
            || !Uri.TryCreate($"http://{hostHeader}", UriKind.Absolute, out var hostUri))
        {
            return false;
        }

        var host = hostUri.IdnHost.TrimEnd('.');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host.Trim('[', ']'), out var hostAddress))
            return false;

        hostAddress = NormalizeAddress(hostAddress);
        if (IPAddress.IsLoopback(hostAddress))
            return true;

        return localEndPoint is IPEndPoint localIpEndPoint
               && hostAddress.Equals(NormalizeAddress(localIpEndPoint.Address));
    }

    internal static bool IsTailscaleAddress(IPAddress address)
        => RemoteProtocol.IsTailscaleAddress(address);

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private async Task<bool> RefreshTailscaleAddressesAsync(
        CancellationToken cancellationToken,
        string epoch,
        bool requireTailscaleMode = false)
    {
        var addresses = await Task.Run(_tailscaleAddressProvider, cancellationToken).ConfigureAwait(false);
        lock (_tailscaleAddressGate)
        {
            if (!(requireTailscaleMode ? IsCurrentTailscaleRun(epoch) : IsCurrentRun(epoch)))
                return false;

            var previous = Volatile.Read(ref _tailscaleAddresses);
            if (previous.SetEquals(addresses))
                return false;

            Interlocked.Exchange(ref _tailscaleAddresses, addresses);
            return true;
        }
    }

    private bool RefreshSelectedLocalNetworkAddress()
    {
        var selected = MobileOnboardingLinks.SelectLocalAddress(
            GetLocalAddresses().Select(IPAddress.Parse));
        var previous = SelectedLocalNetworkAddress;
        if (Equals(previous, selected))
            return false;

        Interlocked.Exchange(ref _selectedLocalNetworkAddress, selected);
        return true;
    }

    internal static IReadOnlySet<IPAddress> GetVerifiedTailscaleAddresses()
    {
        var addresses = new HashSet<IPAddress>();
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "tailscale",
                Arguments = "ip",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            UnixShellPath.ApplyTo(startInfo);
            startInfo.FileName = ResolveTailscaleExecutable(
                startInfo.FileName,
                OperatingSystem.IsMacOS(),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                File.Exists);
            using var process = Process.Start(startInfo);
            if (process is null)
                return addresses;

            if (!process.WaitForExit(2000))
            {
                process.Kill(entireProcessTree: true);
                Trace.TraceInformation("[Remote] Tailscale address verification timed out.");
                return addresses;
            }
            if (process.ExitCode != 0)
            {
                Trace.TraceInformation(
                    $"[Remote] Tailscale address verification failed: {process.StandardError.ReadToEnd().Trim()}");
                return addresses;
            }
            var output = process.StandardOutput.ReadToEnd();

            foreach (var line in output.Split(
                         ['\r', '\n'],
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IPAddress.TryParse(line, out var parsed) && IsTailscaleAddress(parsed))
                    addresses.Add(NormalizeAddress(parsed));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                   or IOException or UnauthorizedAccessException)
        {
            Trace.TraceInformation($"[Remote] Tailscale address verification unavailable: {ex.Message}");
        }

        return addresses;
    }

    internal static string ResolveTailscaleExecutable(
        string executable,
        bool isMacOS,
        string userProfile,
        Func<string, bool> fileExists)
    {
        if (!isMacOS || executable != "tailscale")
            return executable;

        // The macOS app includes its CLI even when no tailscale command is installed on PATH.
        var bundledCli = "/Applications/Tailscale.app/Contents/MacOS/Tailscale";
        if (fileExists(bundledCli))
            return bundledCli;

        bundledCli = Path.Combine(userProfile, "Applications", "Tailscale.app", "Contents", "MacOS", "Tailscale");
        return fileExists(bundledCli) ? bundledCli : executable;
    }

    internal static List<string> GetLocalAddresses()
    {
        var addresses = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var info in nic.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    var endPoint = new IPEndPoint(info.Address, 0);
                    if (IsPrivateCaller(endPoint))
                        addresses.Add(info.Address.ToString());
                }
            }
        }
        catch (NetworkInformationException)
        {
            // No usable adapters; the user can still type an address manually.
        }

        return addresses;
    }

    private bool TryAcquireServerOwnership()
    {
        try
        {
            _serverOwnershipLock = new FileStream(
                Path.Combine(DataStore.AppDirectory, "remote-server.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void ReleaseServerOwnership()
    {
        _serverOwnershipLock?.Dispose();
        _serverOwnershipLock = null;
    }

    /// <summary>
    /// A copy of a live message for a remote client's transcript. It keeps the message's storage
    /// position, by which a transcript merges live messages with the stored ones they replace.
    /// </summary>
    internal static ChatMessage CloneMessageForRemote(ChatMessage message) =>
        new()
        {
            StorageSeq = message.StorageSeq,
            Id = message.Id,
            Role = message.Role,
            Content = message.Content,
            Author = message.Author,
            SenderChatId = message.SenderChatId,
            RemoteRequestId = message.RemoteRequestId,
            Timestamp = message.Timestamp,
            ToolName = message.ToolName,
            ToolSkillName = message.ToolSkillName,
            PlanSnapshot = message.PlanSnapshot,
            ToolCallId = message.ToolCallId,
            ParentToolCallId = message.ParentToolCallId,
            ToolStatus = message.ToolStatus,
            ToolOutput = message.ToolOutput,
            GeneratedImages = message.GeneratedImages is null ? null : [.. message.GeneratedImages],
            ToolStartedAt = message.ToolStartedAt,
            ToolDurationMs = message.ToolDurationMs,
            LinkedChatId = message.LinkedChatId,
            LinkedChatTitle = message.LinkedChatTitle,
            QuestionId = message.QuestionId,
            QuestionText = message.QuestionText,
            QuestionOptions = message.QuestionOptions,
            QuestionAllowFreeText = message.QuestionAllowFreeText,
            QuestionAllowMultiSelect = message.QuestionAllowMultiSelect,
            InputKind = message.InputKind, InputDefinition = message.InputDefinition,
            InputAnswer = message.InputAnswer, InputCanceled = message.InputCanceled,
            JobRun = message.JobRun,
            Activity = message.Activity,
            ReplyToSender = message.ReplyToSender,
            InteractionReceipt = message.InteractionReceipt?.Clone(),
            InteractionStates = message.InteractionStates is null
                ? null : new Dictionary<string, string>(message.InteractionStates, StringComparer.Ordinal),
            RunOptions = message.RunOptions,
            IsStreaming = message.IsStreaming,
            IsProgress = message.IsProgress,
            Model = message.Model,
            ReasoningEffort = message.ReasoningEffort,
            ContextWindowTier = message.ContextWindowTier,
            AgentId = message.AgentId,
            SdkAgentName = message.SdkAgentName,
            HasAgentSelection = message.HasAgentSelection,
            ActiveMcpServerNames = [.. message.ActiveMcpServerNames],
            HasMcpSelection = message.HasMcpSelection,
            Attachments = [.. message.Attachments],
            Sources = [.. message.Sources.Select(static source => new SearchSource
            {
                Title = source.Title,
                Snippet = source.Snippet,
                Url = source.Url
            })],
            ActiveSkills = [.. message.ActiveSkills.Select(static skill => new SkillReference
            {
                Name = skill.Name,
                Glyph = skill.Glyph,
                Description = skill.Description,
                Content = skill.Content
            })],
            SteerDelivery = message.SteerDelivery,
            CanSendNowWhenQueued = message.CanSendNowWhenQueued,
            IsSteerKeptByAgent = message.IsSteerKeptByAgent,
            // My Lumi's bubbles show these; the projection only reads them.
            Reaction = message.Reaction,
            EditedAt = message.EditedAt,
            ReplyTo = message.ReplyTo,
            Comments = message.Comments,
            ReferencedChats = message.ReferencedChats,
            FailureDisposition = message.FailureDisposition
        };

    private static T? Deserialize<T>(string body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        if (string.IsNullOrWhiteSpace(body))
            return default;

        try
        {
            return JsonSerializer.Deserialize(body, typeInfo);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static Task WriteErrorAsync(RemoteHttpContext context, int status, string message, CancellationToken cancellationToken)
    {
        var payload = new RemoteCommandResult { Ok = false, Error = message };
        return context.WriteJsonAsync(
            JsonSerializer.Serialize(payload, RemoteJsonContext.Default.RemoteCommandResult),
            cancellationToken,
            status);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_tailscaleAddressGate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _cts.Cancel();
        Stop();
        _phoneNotifications.ListenersChanged -= OnPhoneNotificationListenersChanged;
        _phoneNotifications.Dispose();
        _finishedTurns.Dispose();
        _voice.Dispose();
        _listener.Dispose();
        _devTunnel.StateChanged -= OnDevTunnelStateChanged;
        _tailscaleServe.StateChanged -= OnTailscaleHttpsStateChanged;
        await _devTunnel.DisposeAsync().ConfigureAwait(false);
        await _tailscaleServe.DisposeAsync().ConfigureAwait(false);
        ReleaseServerOwnership();
        _cts.Dispose();
    }
}
