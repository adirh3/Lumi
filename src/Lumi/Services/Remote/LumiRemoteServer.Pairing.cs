using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

/// <summary>A device asking to connect, as this computer's owner sees it.</summary>
public sealed record DeviceConnectionRequest(
    string DeviceName, RemoteNetwork Network, bool IsComputer, string MatchNumber, DateTimeOffset ExpiresAt)
{
    public string Description => Loc.Get(IsComputer ? "Devices_ComputerVia" : "Devices_PhoneVia", Loc.Get(Network switch
    {
        RemoteNetwork.DevTunnel => "Remote_TransportDevTunnelTitle",
        RemoteNetwork.LocalNetwork => "Remote_TransportLocalTitle",
        _ => "Remote_TransportTailscaleTitle"
    }));
}

// A device gets its token in one of three ways, each of them once and within a few minutes: it types the
// code shown here, a phone scans the invitation shown here, or it asks and the owner allows it after
// comparing a number.
public sealed partial class LumiRemoteServer
{
    internal const int PairingFailedAttemptLimit = 5;

    private readonly object _pairingGate = new();
    private PairingOffer? _pairingOffer;
    private PendingConnection? _pendingConnection;
    private DateTimeOffset _nextRequestAt;

    /// <summary>The code shown here and, in a phone's QR, its invitation. Using either one uses up both.</summary>
    private sealed record PairingOffer(string Code, string? Invitation, bool IsForComputer, DateTimeOffset ExpiresAt)
    {
        internal int FailedAttempts { get; set; }
    }

    private sealed class PendingConnection(RemotePairRequest caller, DeviceConnectionRequest prompt)
    {
        internal DeviceConnectionRequest Prompt => prompt;
        internal TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Matches(RemotePairRequest request) =>
            caller.DeviceId == request.DeviceId && caller.DeviceName == request.DeviceName
            && caller.IsComputer == request.IsComputer && MatchesPairingTicket(caller.Ticket!, request.Ticket);
    }

    private enum PairingResult
    {
        Accepted,
        Pending,
        Busy,
        NotApproved,
        NoActiveCode,
        Incorrect,
        AttemptsExhausted
    }

    // ── The code and invitation on this screen ──────────────────────────────────────────────

    /// <summary>The pairing code currently displayed to the user, if one is active.</summary>
    public string? ActivePairingCode => GetPairingDisplayState(DateTimeOffset.UtcNow).Code;

    internal (string? Code, DateTimeOffset? ExpiresAt) GetPairingDisplayState(DateTimeOffset now)
    {
        lock (_pairingGate)
            return GetOfferLocked(now) is { } offer ? (offer.Code, offer.ExpiresAt) : default;
    }

    internal string? PhoneInvitation
    {
        get { lock (_pairingGate) return GetOfferLocked(DateTimeOffset.UtcNow)?.Invitation; }
    }

    internal bool IsPairingComputer
    {
        get { lock (_pairingGate) return GetOfferLocked(DateTimeOffset.UtcNow) is { IsForComputer: true }; }
    }

    /// <summary>Issues (or reuses) the short-lived code the user types on their phone.</summary>
    public string BeginPairing() => BeginPairing(forComputer: false);

    /// <summary>The same for another computer. A phone can't use its code, nor a computer a phone's.</summary>
    internal string BeginComputerPairing() => BeginPairing(forComputer: true);

    /// <summary>A new phone code together with the invitation its QR carries.</summary>
    internal void BeginPhoneInvitation() => BeginPairing(forComputer: false, invite: true);

    private string BeginPairing(bool forComputer, bool invite = false)
    {
        PairingOffer offer;
        lock (_pairingGate)
        {
            if (!invite && GetOfferLocked(DateTimeOffset.UtcNow) is { } active && active.IsForComputer == forComputer)
                return active.Code;

            _pairingOffer = offer = new(
                RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture),
                invite ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) : null,
                forComputer,
                DateTimeOffset.UtcNow + RemoteProtocol.PairingCodeLifetime);
        }

        StateChanged?.Invoke();
        return offer.Code;
    }

    public void CancelPairing()
    {
        lock (_pairingGate)
            _pairingOffer = null;

        StateChanged?.Invoke();
    }

    private PairingOffer? GetOfferLocked(DateTimeOffset now)
    {
        if (_pairingOffer?.ExpiresAt <= now)
            _pairingOffer = null;
        return _pairingOffer;
    }

    private PairingResult RedeemOffer(RemotePairRequest request)
    {
        lock (_pairingGate)
        {
            var offer = GetOfferLocked(DateTimeOffset.UtcNow);
            if (request.Method == RemotePairMethod.Invitation)
            {
                if (!AcceptsNewDevices || request.IsComputer || offer?.Invitation is not { } invitation
                    || !MatchesPairingTicket(invitation, request.Ticket))
                    return PairingResult.NotApproved;
            }
            else if (offer is null)
            {
                return PairingResult.NoActiveCode;
            }
            else if (request.IsComputer != offer.IsForComputer
                     || !CryptographicOperations.FixedTimeEquals(
                         Encoding.UTF8.GetBytes(offer.Code), Encoding.UTF8.GetBytes(request.Code ?? "")))
            {
                if (++offer.FailedAttempts < PairingFailedAttemptLimit)
                    return PairingResult.Incorrect;

                _pairingOffer = null;
                return PairingResult.AttemptsExhausted;
            }

            // Validation and consumption happen under the same lock: concurrent connections can
            // observe at most one successful exchange of a single-use offer.
            _pairingOffer = null;
            return PairingResult.Accepted;
        }
    }

    // ── A request for the owner to allow ────────────────────────────────────────────────────

    /// <summary>The request on this screen, until it is answered, withdrawn or expires.</summary>
    internal DeviceConnectionRequest? PendingPairing(DateTimeOffset now)
    {
        lock (_pairingGate)
            return GetRequestLocked(now) is { Decision.Task.IsCompleted: false } pending ? pending.Prompt : null;
    }

    internal void AnswerPairing(DeviceConnectionRequest? prompt, bool allow)
    {
        lock (_pairingGate)
        {
            if (GetRequestLocked(DateTimeOffset.UtcNow) is not { } pending || !ReferenceEquals(pending.Prompt, prompt)
                || !pending.Decision.TrySetResult(allow))
                return;
            // An allowed request stays until its device collects the token.
            if (!allow)
            {
                _pendingConnection = null;
                _nextRequestAt = DateTimeOffset.UtcNow.AddSeconds(5);
            }
        }
        StateChanged?.Invoke();
    }

    private PendingConnection? GetRequestLocked(DateTimeOffset now)
    {
        if (_pendingConnection?.Prompt.ExpiresAt <= now)
            DismissRequestLocked();
        return _pendingConnection;
    }

    private void DismissRequestLocked()
    {
        _pendingConnection?.Decision.TrySetResult(false);
        _pendingConnection = null;
    }

    private bool AcceptsNewDevices => IsRunning && _dataStore.Data.Settings.IsDiscoverable;

    /// <summary>Asks the owner, withdraws the question, or waits for the answer. Only the device that asked can do the last two.</summary>
    private async Task<PairingResult> RequestApprovalAsync(
        RemotePairRequest request, RemotePairResponse response, CancellationToken ct)
    {
        if (!RemoteProtocol.IsPairingTicket(request.Ticket))
            return PairingResult.NotApproved;

        PendingConnection? pending;
        lock (_pairingGate)
        {
            var now = DateTimeOffset.UtcNow;
            pending = GetRequestLocked(now);
            if (!AcceptsNewDevices)
                return PairingResult.NotApproved;

            if (request.Method == RemotePairMethod.Request)
            {
                if (pending is not null || now < _nextRequestAt)
                    return PairingResult.Busy;
                _pendingConnection = new(request, new(DisplayNameOf(request),
                    _dataStore.Data.Settings.DeviceNetwork, request.IsComputer,
                    RandomNumberGenerator.GetInt32(10_000).ToString("D4", CultureInfo.InvariantCulture),
                    now + RemoteProtocol.PairingRequestLifetime));
                response.MatchNumber = _pendingConnection.Prompt.MatchNumber;
            }
            else if (pending?.Matches(request) != true)
            {
                return PairingResult.NotApproved;
            }
            else if (request.Method == RemotePairMethod.Cancel)
            {
                DismissRequestLocked();
            }
        }

        if (request.Method != RemotePairMethod.Wait || pending is null)
        {
            StateChanged?.Invoke();
            return PairingResult.Pending;
        }

        // Stay inside the normal HTTP deadline; the device asks again while the owner decides.
        try
        {
            await pending.Decision.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        catch (TimeoutException) { }

        lock (_pairingGate)
        {
            if (GetRequestLocked(DateTimeOffset.UtcNow) != pending || !AcceptsNewDevices
                || pending.Prompt.Network != _dataStore.Data.Settings.DeviceNetwork)
                return PairingResult.NotApproved;
            if (!pending.Decision.Task.IsCompleted)
            {
                response.MatchNumber = pending.Prompt.MatchNumber;
                return PairingResult.Pending;
            }

            _pendingConnection = null;
            request.DeviceName = pending.Prompt.DeviceName;
            return pending.Decision.Task.Result ? PairingResult.Accepted : PairingResult.NotApproved;
        }
    }

    // The name goes into a trust decision, so it can't carry control or bidirectional characters.
    private static string DisplayNameOf(RemotePairRequest request)
    {
        var name = new string((request.DeviceName ?? "").Where(c =>
            !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format).Take(80).ToArray()).Trim();
        return name.Length == 0 ? Loc.Remote_UnknownDevice : name;
    }

    private static bool MatchesPairingTicket(string expected, string? submitted) =>
        RemoteProtocol.IsPairingTicket(submitted) && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(submitted!));

    /// <summary>Stopping, or changing the network, takes back everything this screen offers or asks.</summary>
    private void InvalidatePairing()
    {
        lock (_pairingGate)
        {
            _pairingOffer = null;
            DismissRequestLocked();
        }
    }

    // ── The endpoint ────────────────────────────────────────────────────────────────────────

    private async Task HandlePairAsync(RemoteHttpContext context, CancellationToken cancellationToken)
    {
        if (context.Request.Method != "POST")
        {
            await context.WriteEmptyAsync(405, new Dictionary<string, string> { ["Allow"] = "POST" }, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        var request = Deserialize(context.Request.Body, RemoteJsonContext.Default.RemotePairRequest);
        var response = new RemotePairResponse
        {
            HostId = _dataStore.Data.Settings.RemoteHostId,
            HostName = _dataStore.Data.Settings.DeviceDisplayName,
            UserName = _dataStore.Data.Settings.UserName ?? ""
        };
        var status = 401;
        var pairingStateChanged = false;

        if (request is null || string.IsNullOrWhiteSpace(request.DeviceId) || request.DeviceId.Length > 256)
        {
            response.Error = Loc.Get("Remote_ArgumentRequired", "deviceId");
        }
        else
        {
            var result = request.Method is RemotePairMethod.Code or RemotePairMethod.Invitation
                ? RedeemOffer(request)
                : await RequestApprovalAsync(request, response, cancellationToken).ConfigureAwait(false);
            switch (result)
            {
                case PairingResult.Pending:
                    status = 200;
                    break;
                // The device explains these two in its own language.
                case PairingResult.Busy:
                    status = 429;
                    break;
                case PairingResult.NotApproved:
                    break;
                case PairingResult.NoActiveCode:
                    response.Error = Loc.Remote_NoActivePairingCode;
                    break;
                case PairingResult.Incorrect:
                    response.Error = Loc.Remote_IncorrectPairingCode;
                    break;
                case PairingResult.AttemptsExhausted:
                    response.Error = Loc.Remote_PairingAttemptsExhausted;
                    status = 429;
                    pairingStateChanged = true;
                    break;
                case PairingResult.Accepted:
                {
                    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                    lock (_deviceAuthorizationGate)
                    {
                        DisposeDeviceStreamsLocked(request.DeviceId);
                        var previous = _dataStore.SnapshotRemotePairedDevices()
                            .FirstOrDefault(device => device.DeviceId == request.DeviceId);
                        _dataStore.UpsertRemotePairedDevice(new RemotePairedDevice
                        {
                            DeviceId = request.DeviceId,
                            IsComputer = request.IsComputer,
                            AllowLiveBrowser = request.IsComputer
                                ? previous is { IsComputer: true, AllowLiveBrowser: true }
                                : previous?.AllowLiveBrowser ?? RemoteProjector.OffersLiveBrowser(_dataStore),
                            DeviceName = string.IsNullOrWhiteSpace(request.DeviceName) ? Loc.Remote_UnknownDevice : request.DeviceName,
                            Token = token,
                            PairedAt = DateTimeOffset.Now,
                            LastSeenAt = DateTimeOffset.Now
                        });
                    }
                    await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(false);

                    response.Ok = true;
                    response.Token = token;
                    status = 200;
                    pairingStateChanged = true;
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        if (pairingStateChanged)
            StateChanged?.Invoke();

        await context.WriteJsonAsync(
            JsonSerializer.Serialize(response, RemoteJsonContext.Default.RemotePairResponse),
            cancellationToken,
            status).ConfigureAwait(false);
    }
}
