using System.Text.Json.Serialization;

namespace Lumi.Remote.Protocol;

/// <summary>The private networks the user's devices reach each other over.</summary>
public enum RemoteNetwork
{
    Tailscale,
    LocalNetwork,
    DevTunnel
}

/// <summary>Unauthenticated handshake payload returned by <c>/lumi/hello</c>.</summary>
public sealed class RemoteHello
{
    public int ProtocolVersion { get; set; } = RemoteProtocol.Version;
    public List<string> Capabilities { get; set; } = [];
    public string InstanceId { get; set; } = "";
    /// <summary>Unlike the stream epoch, persists for this desktop profile across restarts.</summary>
    public Guid? HostId { get; set; }
    public string HostName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string AppVersion { get; set; } = "";
    /// <summary>True when the calling device already holds a valid token.</summary>
    public bool IsPaired { get; set; }
    /// <summary>Absent for computers that accept paired connections but opted out of discovery.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteNetwork? DiscoveryNetwork { get; set; }
    /// <summary>The advertised web app's origin, preferring the computer's private HTTPS address.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WebAppOrigin { get; set; }
}

/// <summary>
/// The live state one phone currently renders. The server pushes only these scopes; everything else
/// is fetched when its view opens. Generation makes rapid navigation updates monotonic.
/// </summary>
public sealed class RemoteEventSubscription
{
    public long Generation { get; set; }
    /// <summary>Which of a desktop client's windows this is. They share one pairing, but not what they show.</summary>
    public Guid? WindowId { get; set; }
    public Guid? ChatId { get; set; }
    public bool IncludeChatList { get; set; }
    public bool IncludeLibrary { get; set; }
    public bool CompactTranscript { get; set; }
    public bool IsForeground { get; set; } = true;

    /// <summary>
    /// Minimum time between event batches for this phone, in milliseconds. Zero keeps the desktop's
    /// own cadence. Every batch is written with one flush, so a phone wakes once per batch rather
    /// than once per frame.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int StreamIntervalMs { get; set; }

    /// <summary>
    /// The phone accepts chat-status frames that omit an unchanged plan
    /// (<see cref="RemoteChatStatus.IsPlanOmitted"/>) or unchanged composer catalogs.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CompactStatus { get; set; }

    /// <summary>The phone merges chat-list pushes, so the desktop may send only changed rows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChatRowPatches { get; set; }

    /// <summary>
    /// The phone's chat list covers <see cref="ChatId"/>: the chat stays current underneath, but the
    /// user is not reading it, so the desktop still notifies the phone about it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsChatCovered { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public RemoteTranscriptInterest TranscriptInterest { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ScopedPayloads { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LoadUnfilteredChatList { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeLaunchpad { get; set; }

    /// <summary>
    /// The thoughts and commands the phone has open while Lumi is at them, by the id of the card or step. The PC sends
    /// what they say by then and streams what follows, and the text of a closed one never leaves it. Null from phones
    /// without cards, which refresh whenever a command prints something.
    /// </summary>
    public List<string>? OpenWork { get; set; }

    /// <summary>
    /// The phone asks for <see cref="RemoteSubscriptionResult.TranscriptVersion"/>: the version of
    /// <see cref="ChatId"/>'s latest window once this subscription is live. It changes no scope.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReportTranscriptVersion { get; set; }

    /// <summary>True when every scope that decides what the desktop pushes, or notifies about, matches.</summary>
    public bool HasSameScope(RemoteEventSubscription other) =>
        WindowId == other.WindowId
        && ChatId == other.ChatId
        && IncludeChatList == other.IncludeChatList
        && IncludeLibrary == other.IncludeLibrary
        && CompactTranscript == other.CompactTranscript
        && IsForeground == other.IsForeground
        && StreamIntervalMs == other.StreamIntervalMs
        && CompactStatus == other.CompactStatus
        && ChatRowPatches == other.ChatRowPatches
        && IsChatCovered == other.IsChatCovered
        && TranscriptInterest == other.TranscriptInterest
        && ScopedPayloads == other.ScopedPayloads
        && LoadUnfilteredChatList == other.LoadUnfilteredChatList
        && IncludeLaunchpad == other.IncludeLaunchpad
        && (OpenWork is null ? other.OpenWork is null : other.OpenWork is not null && OpenWork.SequenceEqual(other.OpenWork));

    public RemoteEventSubscription Copy() => new()
    {
        Generation = Generation,
        WindowId = WindowId,
        ChatId = ChatId,
        IncludeChatList = IncludeChatList,
        IncludeLibrary = IncludeLibrary,
        CompactTranscript = CompactTranscript,
        IsForeground = IsForeground,
        StreamIntervalMs = StreamIntervalMs,
        CompactStatus = CompactStatus,
        ChatRowPatches = ChatRowPatches,
        IsChatCovered = IsChatCovered,
        TranscriptInterest = TranscriptInterest,
        ScopedPayloads = ScopedPayloads,
        LoadUnfilteredChatList = LoadUnfilteredChatList,
        IncludeLaunchpad = IncludeLaunchpad,
        OpenWork = OpenWork,
        ReportTranscriptVersion = ReportTranscriptVersion
    };
}

/// <summary>The desktop's answer to a <see cref="RemoteEventSubscription"/>.</summary>
public sealed class RemoteSubscriptionResult
{
    /// <summary>
    /// Requested by <see cref="RemoteEventSubscription.ReportTranscriptVersion"/>: the version a read of
    /// the chat's latest window would report, taken after the phone's stream applied the subscription,
    /// so any later change reaches the phone on that stream. A desktop that can't vouch for it omits it.
    /// </summary>
    public string? TranscriptVersion { get; set; }
}

public enum RemoteTranscriptInterest
{
    Latest,
    History,
    Covered
}

/// <summary>What a Lumi desktop broadcasts over UDP so phones can find it.</summary>
public sealed class RemoteBeacon
{
    /// <summary>The computer's owner made it available to Devices. A Lumi from before Devices never says so.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Discoverable { get; set; }
    /// <summary>It serves the web app too, from <see cref="BaseUrl"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasWebApp { get; set; }
    public int ProtocolVersion { get; set; } = RemoteProtocol.Version;
    public string InstanceId { get; set; } = "";
    public string HostName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Address { get; set; } = "";
    public int Port { get; set; } = RemoteProtocol.DefaultPort;

    public string BaseUrl => $"http://{Address}:{Port}";
}

/// <summary>How a device asks for its token. All but <see cref="Code"/> need <see cref="RemoteProtocol.Capabilities.DevicesV1"/>.</summary>
public enum RemotePairMethod
{
    /// <summary>It has the code shown on the computer.</summary>
    Code,
    /// <summary>It asks the computer's owner, who compares a number.</summary>
    Request,
    /// <summary>It waits for the owner's answer to its request.</summary>
    Wait,
    /// <summary>It withdraws its request.</summary>
    Cancel,
    /// <summary>It has the invitation in a phone's QR.</summary>
    Invitation
}

public sealed class RemotePairRequest
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string Code { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public RemotePairMethod Method { get; set; }
    /// <summary>The invitation, or a secret the device made for its request: only who holds it can wait for the answer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Ticket { get; set; }
    /// <summary>Another Lumi computer asks to work here, rather than a phone or browser.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsComputer { get; set; }
}

/// <summary>A connection suggestion, never a pairing or an authorization grant.</summary>
public sealed record RemoteComputer(string HostName, string BaseUrl)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WebAppOrigin { get; init; }
}

public sealed class RemotePairResponse
{
    public bool Ok { get; set; }
    /// <summary>Present only while waiting. This is for comparison, never a pairing code.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MatchNumber { get; set; }
    public Guid? HostId { get; set; }
    public string? Token { get; set; }
    public string? Error { get; set; }
    public string HostName { get; set; } = "";
    public string UserName { get; set; } = "";
}

public sealed class RemoteTunnelAccess
{
    public string Token { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>Envelope for every <c>/lumi/command</c> call.</summary>
public sealed class RemoteCommand
{
    public string Action { get; set; } = "";
    /// <summary>Wire contract version required by the sender.</summary>
    public int ProtocolVersion { get; set; }
    /// <summary>
    /// Optional client-generated idempotency key. Retrying an unchanged command with the same ID
    /// returns the original result instead of running the command again.
    /// </summary>
    public string? RequestId { get; set; }
    /// <summary>Set by the authenticated desktop endpoint; never accepted from client JSON.</summary>
    [JsonIgnore]
    public string? AuthenticatedDeviceId { get; set; }
    /// <summary>Run against a chat session without selecting that chat in the host window.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeepHostInBackground { get; set; }
    public Dictionary<string, string?> Arguments { get; set; } = new();
    public RemoteChatReference[]? ChatReferences { get; set; }

    /// <summary>
    /// The answer this message replies to, or the words of it the user selected
    /// (<see cref="RemoteProtocol.Capabilities.RepliesCommentsV1"/>).
    /// </summary>
    public RemoteMessageReply? ReplyTo { get; set; }

    /// <summary>
    /// Comments on parts of earlier answers that go with this message, in the order the model reads them. A message
    /// that carries comments may have no words of its own.
    /// </summary>
    public RemoteMessageComment[]? Comments { get; set; }

    public RemoteCommand() { }

    public RemoteCommand(string action)
    {
        Action = action;
    }

    public RemoteCommand With(string key, string? value)
    {
        Arguments[key] = value;
        return this;
    }

    public string? Get(string key) => Arguments.TryGetValue(key, out var value) ? value : null;

    public bool? GetBool(string key) =>
        bool.TryParse(Get(key), out var parsed) ? parsed : null;

    public Guid? GetGuid(string key) =>
        Guid.TryParse(Get(key), out var parsed) ? parsed : null;

    public int? GetInt(string key) =>
        int.TryParse(Get(key), System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    /// <summary>Reads a value that was written as a newline-delimited list.</summary>
    public string[]? GetList(string key)
    {
        var raw = Get(key);
        if (raw is null)
            return null;
        return raw.Length == 0
            ? []
            : raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public RemoteCommand WithList(string key, IEnumerable<string>? values)
    {
        Arguments[key] = values is null ? null : string.Join('\n', values);
        return this;
    }
}

/// <summary>A selected chat's stable ID and the visible text the composer inserted.</summary>
public sealed record RemoteChatReference(Guid ChatId, string InlineText);

/// <summary>
/// The answer a message replies to: the words of it the user selected (<see cref="IsSelection"/>), or the opening of
/// the whole answer.
/// </summary>
public sealed class RemoteMessageReply
{
    /// <summary>The answer's message.</summary>
    public Guid MessageId { get; set; }

    public string Quote { get; set; } = "";

    /// <summary>True when <see cref="Quote"/> is words the user selected rather than the whole answer (raw markdown).</summary>
    public bool IsSelection { get; set; }

    /// <summary>Who wrote the answer, as the transcript names them (Lumi, or an agent); null for Lumi.</summary>
    public string? Author { get; set; }
}

/// <summary>A comment on words of an answer: the words, and what the user wrote about them.</summary>
public sealed class RemoteMessageComment
{
    /// <summary>Browser comments name a selection held by this chat on the PC, never a path or a supplied script.</summary>
    public Guid? BrowserSelectionId { get; set; }

    /// <summary>The answer's message.</summary>
    public Guid MessageId { get; set; }

    /// <summary>The words the comment is about.</summary>
    public string Quote { get; set; } = "";

    /// <summary>What the user wrote; empty when the comment only points at the words.</summary>
    public string Text { get; set; } = "";

    /// <summary>Who wrote the answer; null for Lumi.</summary>
    public string? Author { get; set; }
}

/// <summary>Uniform response for every <c>/lumi/command</c> call.</summary>
public sealed class RemoteCommandResult
{
    public bool Ok { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
    /// <summary>The command request ID, echoed by the server and retained on client-side failures.</summary>
    public string? RequestId { get; set; }
    /// <summary>True only when the finite mobile request deadline elapsed.</summary>
    public bool IsTimeout { get; set; }
    /// <summary>
    /// Client-only signal that the transport failed after the request may have reached the desktop.
    /// Retrying must reuse <see cref="RequestId"/> until the desktop returns an authoritative result.
    /// </summary>
    [JsonIgnore]
    public bool IsOutcomeUnknown { get; set; }
    /// <summary>Set when the command created or targeted a chat.</summary>
    public Guid? ChatId { get; set; }
    /// <summary>Every chat a delete removed: the chat, and a parent's sub-chats with it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Guid>? RemovedChatIds { get; set; }
    /// <summary>
    /// A delete refused because the chat's sub-chats aren't the ones the phone counted: how many it has now,
    /// so the phone's confirmation can say so, and take them, even while its list is out of date.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SubChatCount { get; set; }
    /// <summary>The resulting state of a read acknowledgement, including when it leaves a chat unread.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasUnreadMessages { get; set; }
    /// <summary>
    /// Text the command hands back to the phone: the whole queued message that
    /// <see cref="RemoteProtocol.Actions.GetQueuedMessage"/> returns, or what
    /// <see cref="RemoteProtocol.Actions.GetApprovalDetails"/> reads.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }
    /// <summary>
    /// <see cref="RemoteProtocol.Actions.RemoveQueuedMessage"/> failed because the message has been
    /// sent. A copy the phone holds for it then stays out of the draft; on any other failure the copy
    /// goes back to the draft, so the message is never lost.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool QueuedMessageSent { get; set; }
    /// <summary>The saved agent after an agent configure, including a refusal during a desktop edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteAgentSelection? AgentSelection { get; set; }

    /// <summary>
    /// The request <see cref="RemoteProtocol.Actions.AnswerApproval"/> named, as it stands after the answer. One that came
    /// too late fails and shows here how the request went.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteApproval? Approval { get; set; }

    /// <summary>The PC's speech model, for <see cref="RemoteProtocol.Actions.VoiceStatus"/> and its download.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteVoiceState? Voice { get; set; }

    /// <summary>The saved companion setup after <see cref="RemoteProtocol.Actions.ConfigureMyLumi"/>.</summary>
    public RemoteMyLumiSettings? MyLumi { get; set; }
}

/// <summary>Where an uploaded file landed on the PC, so a message can point Lumi at it.</summary>
public sealed class RemoteUploadResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }

    /// <summary>Absolute path on the PC. Lumi reads files by path.</summary>
    public string? Path { get; set; }

    public string? FileName { get; set; }
}
