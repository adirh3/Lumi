namespace Lumi.Remote.Protocol;

using System.Text.Json.Serialization;

// Also the order of status groups on both screens. Labels belong to the device showing them.
[JsonConverter(typeof(JsonStringEnumConverter<ChatFilterStatus>))]
public enum ChatFilterStatus { NeedsYou, Working, Unread, Read }

public sealed record RemoteChatTag(Guid Id, string Name, string Color);

/// <summary>One phone's history query. A retained row has just been opened and marked read.</summary>
public readonly record struct RemoteChatFilter(
    IReadOnlyList<Guid>? TagIds = null, ChatFilterStatus? Status = null, bool GroupByStatus = false, Guid? Retain = null)
{
    public bool HasFilters => TagIds is { Count: > 0 } || Status.HasValue;
    public bool IsActive => HasFilters || GroupByStatus;
}

/// <summary>A chat has at most one tag, so the phone can add the selected rows without double counting.</summary>
public sealed record RemoteChatTagCounts(RemoteChatTag Tag, Dictionary<ChatFilterStatus, int> Counts);

/// <summary>Requested only while the phone's filter sheet is open. No chat bodies or per-chat index.</summary>
public sealed class RemoteChatFilterOptions
{
    public List<Guid> RecentProjects { get; set; } = [];
    public List<RemoteChatTagCounts> Tags { get; set; } = [];
    public Dictionary<ChatFilterStatus, int> Statuses { get; set; } = [];

    /// <summary>For the card of a desktop window that shows this PC. Phones don't ask for it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, RemoteProjectCounts>? Projects { get; set; }
}

/// <param name="Shown">Its chats that match the filter. Without one, its unread ones.</param>
public sealed record RemoteProjectCounts(int Chats, int Shown, bool IsWorking);

public sealed class RemoteChat
{
    public Guid Id { get; set; }
    public string Title { get; set; } = "";
    public Guid? ProjectId { get; set; }
    public string? ProjectName { get; set; }
    public RemoteChatTag? Tag { get; set; }
    public Guid? AgentId { get; set; }
    public string? AgentName { get; set; }
    public string? AgentGlyph { get; set; }
    public int MessageCount { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool IsPinned { get; set; }
    /// <summary>The main assistant is working; background activity alone does not set this.</summary>
    public bool IsRunning { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPaused { get; set; }
    /// <summary>The session has active work, including attached background processes or agents.</summary>
    public bool IsSessionActive { get; set; }
    public bool HasUnreadMessages { get; set; }
    /// <summary>The session is blocked on the user: a question, form or approval waits for an answer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsAwaitingInput { get; set; }
    /// <summary>The latest finished reply ends with a form or a pick the user hasn't answered.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplyAwaitsInput { get; set; }
    public string? LastModelUsed { get; set; }
    public string? Preview { get; set; }

    /// <summary>The chat is My Lumi, the user's companion: one conversation of bubbles.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsCompanion { get; set; }

    /// <summary>Who My Lumi is, for its row and its header. Only on <see cref="IsCompanion"/> chats.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteCompanionProfile? Companion { get; set; }

    /// <summary>The chat this one is a sub-chat of: the list nests it there, and the chat names it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ParentChatId { get; set; }

    /// <summary>The title of <see cref="ParentChatId"/>, so a sub-chat can name its parent wherever it shows alone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentChatTitle { get; set; }

    /// <summary>How many sub-chats the chat has. Deleting it deletes them too.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SubChatCount { get; set; }
}

/// <summary>My Lumi's name and face as the user set them.</summary>
public sealed class RemoteCompanionProfile
{
    public string Name { get; set; } = "";
    /// <summary>An emoji face; null for Lumi's own mark or a photo.</summary>
    public string? Glyph { get; set; }
    /// <summary>The colour a face sits on, one of <see cref="Colors"/>.</summary>
    public string? ColorId { get; set; }
    /// <summary>How it talks, by its manner's id ("warm", "playful", "crisp", "professional"); the phone words it.</summary>
    public string? Personality { get; set; }

    /// <summary>The colours a face can sit on, each a gradient between two colours; the PC and the phone draw them alike.</summary>
    public static IReadOnlyList<RemoteCompanionColor> Colors { get; } =
    [
        new("violet", "#5D5CF2", "#D84DE8"),
        new("sky", "#38BDF8", "#6366F1"),
        new("mint", "#34D399", "#0EA5E9"),
        new("sunset", "#FBBF24", "#F43F5E"),
        new("rose", "#F472B6", "#A855F7"),
        new("lime", "#A3E635", "#14B8A6"),
    ];

    public static IReadOnlyList<string> Glyphs { get; } =
        ["🦊", "🐙", "🦉", "🐱", "🐼", "🦄", "🌙", "🌟", "🌸", "🤖", "☕", "🎧"];
}

/// <summary>Saved companion setup, independent of whether its chat is in the current project or open.</summary>
public sealed class RemoteMyLumiSettings
{
    public const int NameLimit = 24;
    public const int PhotoPixels = 160;
    public const int PhotoBytesLimit = 32 * 1024;

    public bool IsEnabled { get; set; }
    public bool IsInviteDismissed { get; set; }
    public Guid? ChatId { get; set; }
    public string? Model { get; set; }

    /// <summary>What it runs on without a model of its own. New chats can start on an agent, which it can't run on.</summary>
    public string? DefaultModel { get; set; }
    public RemoteCompanionProfile Profile { get; set; } = new();

    /// <summary>A bounded WebP thumbnail, not an original file or path. Only travels with settings.</summary>
    public byte[]? Photo { get; set; }
}

/// <summary>One of My Lumi's face colours: a gradient from <see cref="From"/> to <see cref="To"/> (hex).</summary>
public sealed record RemoteCompanionColor(string Id, string From, string To);

/// <summary>A date bucket ("Today", "Yesterday", ...) mirroring the desktop sidebar grouping.</summary>
public sealed class RemoteChatGroup
{
    public string Label { get; set; } = "";
    public ChatFilterStatus? Status { get; set; }
    public List<RemoteChat> Chats { get; set; } = [];
}

/// <summary>The bell counts all projects, even when the phone has loaded only one page. Requests come first.</summary>
public sealed record RemoteChatInbox(int WaitingCount, int TotalCount, List<RemoteLaunchpadChat> Chats)
{
    // The two bulk actions' targets, not extra notification rows.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RunningCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PausedCount { get; init; }
}

/// <summary>A bounded, server-filtered page of chat summaries.</summary>
public sealed class RemoteChatPage
{
    public int Offset { get; set; }
    public int TotalCount { get; set; }
    public bool HasMore { get; set; }
    public string? Query { get; set; }
    public Guid? ProjectId { get; set; }
    /// <summary>Membership across pages, independent of the current query and of streaming progress.</summary>
    public string? FilterVersion { get; set; }
    /// <summary>On the first All chats page and when it changes. An empty inbox clears the previous one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteChatInbox? Inbox { get; set; }
    public string PinnedGroupLabel { get; set; } = "Pinned";
    public string TodayGroupLabel { get; set; } = "Today";
    public List<RemoteChatGroup> Groups { get; set; } = [];
    public List<Guid> RemovedChatIds { get; set; } = [];

    /// <summary>
    /// True when <see cref="Groups"/> carries only rows that changed since the phone's previous
    /// first-page push; unchanged rows keep their cached values.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPatch { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplaceFirstPage { get; set; }
}

/// <summary>
/// A chat-list row's live state. The waiting-on-the-user flags are left out when false, so a PC from before
/// them and one with nothing waiting send the same frame.
/// </summary>
public sealed record RemoteChatListState(
    Guid ChatId,
    bool IsRunning,
    bool IsSessionActive,
    bool? HasUnreadMessages,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsAwaitingInput = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReplyAwaitsInput = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPaused { get; init; }
}

/// <summary>Live per-chat runtime state pushed on <see cref="RemoteProtocol.Events.ChatStatus"/>.</summary>
public sealed class RemoteChatStatus
{
    public Guid ChatId { get; set; }
    /// <summary>This chat has a live browser. Titles, URLs and pixels travel only on explicit attachment.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasBrowser { get; set; }
    [JsonIgnore]
    public bool IsPaused { get => _paused || PauseId is not null; set => _paused = value; }
    private bool _paused;

    // A shared bar reads "continuation" for Resume. Preview clients also offer unconditional Stop
    // when they see "isPaused", so a named pause travels by id instead. Older lists need the flag.
    [JsonInclude, JsonPropertyName("isPaused"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool LegacyPaused { get => _paused && PauseId is null; set => _paused = value; }
    /// <summary>The main assistant is working, independently of background session activity.</summary>
    public bool IsBusy { get; set; }
    public bool IsStreaming { get; set; }
    /// <summary>
    /// The turn is a quiet-delivery job run that has not notified: it is busy, but shows at most as its
    /// status row, not as Lumi typing.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsQuietJobRun { get; set; }
    public bool IsAwaitingInput { get; set; }
    /// <summary>The latest finished reply ends with a form or a pick the user hasn't answered.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplyAwaitsInput { get; set; }
    /// <summary>Remains true after the main assistant is ready until all session work finishes.</summary>
    public bool IsSessionActive { get; set; }
    /// <summary>For the running session, even if My Lumi's next message will go to another agent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RuntimeCanPause { get; set; }
    /// <summary>The current pause only. A later pause, even of the same turn, gets another id.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PauseId { get; set; }
    /// <summary>Its work is held, or its reply broke off and can go on.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public RemoteContinuation Continuation { get; set; }
    /// <summary>The step a resume is at, or why the last pause or resume failed, as the PC says it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContinuationDetail { get; set; }
    /// <summary>What still runs in the chat. Null when nothing does.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteRunningSummary? Running { get; set; }
    public RemoteStrategyHeader? Strategy { get; set; }
    /// <summary>Which chat strategies the host offers here, in addition to the per-message run modes.</summary>
    public List<string>? AvailableStrategies { get; set; }
    /// <summary>Whether this host accepts the mobile queue action.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsQueuedSends { get; set; }
    /// <summary>
    /// The queued messages, oldest first, which the phone can steer now, edit or remove by id
    /// (<see cref="RemoteProtocol.Actions.SteerQueuedMessage"/>, <see cref="RemoteProtocol.Actions.GetQueuedMessage"/>,
    /// <see cref="RemoteProtocol.Actions.RemoveQueuedMessage"/>). Null when nothing is queued.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RemoteQueuedMessage>? QueuedMessages { get; set; }
    /// <summary>
    /// What waits for the user's approval, oldest first, after what this turn already got an answer to. They are the
    /// PC's live state rather than messages, so they travel here and the phone puts their cards in the conversation.
    /// Null when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RemoteApproval>? Approvals { get; set; }
    /// <summary>Desktop-owned read state. Null when connected to a host predating read-state status.</summary>
    public bool? HasUnreadMessages { get; set; }
    /// <summary>A manual mark from either device that a background transcript refresh must not acknowledge.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? MobileUnreadMark { get; set; }
    public string? StatusText { get; set; }
    public string? Model { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public RemoteModelSwitchState ModelSwitch { get; set; }
    public long ContextCurrentTokens { get; set; }
    public long ContextTokenLimit { get; set; }
    public RemoteCopilotUsage? CopilotUsage { get; set; }
    public string? PlanContent { get; set; }

    /// <summary>
    /// True when this frame leaves <see cref="PlanContent"/> out because the phone already has the
    /// same plan. Only sent to subscriptions that opt into compact status frames.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPlanOmitted { get; set; }

    public List<string> Suggestions { get; set; } = [];

    /// <summary>What could be said next is still being written for the latest reply.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsWritingSuggestions { get; set; }

    // ── Composer configuration ────────────────────────────────────────────────────────────────
    // Everything below mirrors what the desktop composer shows for the open chat, so the phone can
    // offer the same choices instead of silently inheriting whatever the PC was last set to.

    /// <summary>Display name of the selected model effort or native Fusion routing tier.</summary>
    public string? Quality { get; set; }

    /// <summary>Effort-control labels for this model, including Fusion tiers. Not SDK reasoning-effort IDs.</summary>
    public List<string> QualityLevels { get; set; } = [];

    /// <summary>Display name of the selected context-window tier ("Standard", "Long context").</summary>
    public string? ContextWindowTier { get; set; }

    /// <summary>Context-window tiers this model supports. Empty when the model offers only one.</summary>
    public List<string> ContextWindowTiers { get; set; } = [];

    public string? AgentName { get; set; }
    public Guid? AgentId { get; set; }
    public string? AgentGlyph { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteAgentSelectionVersion? AgentSelectionVersion { get; set; }
    public string? ProjectName { get; set; }
    public Guid? ProjectId { get; set; }
    public bool UsesWorktree { get; set; }

    /// <summary>Skills currently attached to the chat, by name.</summary>
    public List<string> SkillNames { get; set; } = [];

    /// <summary>MCP servers currently attached to the chat, by name.</summary>
    public List<string> McpNames { get; set; } = [];

    /// <summary>Per-message execution strategies staged on this chat's draft.</summary>
    public List<string> RunOptions { get; set; } = [];
    public List<RemoteChip> AvailableAgents { get; set; } = [];
    public List<RemoteChip> AvailableSkills { get; set; } = [];
    public List<RemoteChip> AvailableMcps { get; set; } = [];
    public List<RemoteChip> AvailableProjects { get; set; } = [];
    public bool HasComposerCatalogs { get; set; }
    public string? DetailsVersion { get; set; }
}

/// <summary>
/// Reported chat usage, not account quota. An absent object hides the row (including on older hosts);
/// a present object with no amount means usage wasn't reported.
/// </summary>
public sealed record RemoteCopilotUsage(
    double? ReportedCredits = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsPartial = false);

public sealed record RemoteChatCopilotUsage(Guid ChatId, RemoteCopilotUsage? Usage);

public enum RemoteModelSwitchState
{
    None,
    AfterReply,
    NextMessage,
    Switching,
    Applied
}

public enum RemoteApprovalState
{
    /// <summary>It waits for an answer.</summary>
    Waiting,
    Allowed,
    Denied,
    /// <summary>Set aside, since nobody was there to answer.</summary>
    Skipped,
    /// <summary>No longer needed, as after a stop.</summary>
    Ended
}

/// <summary>What <see cref="RemoteProtocol.Actions.GetApprovalDetails"/> has to read about an approval.</summary>
public enum RemoteApprovalDetails
{
    None,
    /// <summary>A tool's arguments, a new file's contents, or a command too long for the status.</summary>
    Text,
    /// <summary>An edit, as a unified diff.</summary>
    Diff
}

/// <summary>An action that needs the user's approval, in the words of the PC's card.</summary>
public sealed record RemoteApproval
{
    public string Id { get; set; } = "";
    public RemoteApprovalState State { get; set; }

    /// <summary>What Lumi wants to do ("Run a command"), and the glyph for it.</summary>
    public string Title { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IconKey { get; set; }

    /// <summary>
    /// The exact thing to allow. One longer than <see cref="RemoteProtocol.MobileApprovalSubjectLimit"/> is cut here and
    /// whole in its <see cref="Details"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subject { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsCommand { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Intention { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewerReason { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Warning { get; set; }

    /// <summary>It asks to go past the sandbox.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsEscalation { get; set; }
    /// <summary>The pill while it waits.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StatusText { get; set; }
    /// <summary>What there is to read before answering, asked for only once the user opens it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public RemoteApprovalDetails Details { get; set; }

    /// <summary>The answers it takes (<see cref="RemoteProtocol.ApprovalAnswers"/>). Empty once it has one.</summary>
    public List<string> Answers { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AllowLabel { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AllowForProjectLabel { get; set; }
    /// <summary>Allowing lets the sandbox reach one more folder.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsSandboxGrant { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RememberHint { get; set; }
    /// <summary>One tap may allow it together with the others that wait.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanAllowInBulk { get; set; }

    /// <summary>How it went, once it has an answer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Receipt { get; set; }
}

/// <summary>A message the desktop holds to send once the current reply finishes.</summary>
public sealed class RemoteQueuedMessage
{
    public Guid Id { get; set; }

    /// <summary>The message on one line, without the files attached to it.</summary>
    public string Text { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AttachmentCount { get; set; }

    /// <summary>
    /// The phone's composer can take the whole message back to change it. False for a message
    /// that carries what the phone's composer cannot, such as a reply to another message or a strategy.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanEdit { get; set; }

    /// <summary>
    /// Steer now can send it into the running reply. False for a message with a strategy, which
    /// waits for the reply to finish, as on the PC, and while the PC's window holding the queue shows
    /// another chat, since the PC steers only the chat it shows.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanSteerNow { get; set; }
}

/// <summary>Orders agent snapshots across live status, transcript reads and command replies.</summary>
public readonly record struct RemoteAgentSelectionVersion(Guid Epoch, long Sequence);

public readonly record struct RemoteAgentSelection(
    Guid? Id, string? Name, string? Glyph, RemoteAgentSelectionVersion? Version);

public sealed class RemoteConnectionStatus
{
    public bool IsConnected { get; set; }
    public string? Status { get; set; }
}

/// <summary>
/// One selectable entry in a composer picker (agent, skill, MCP server or project). Carries the
/// glyph and description the desktop chip shows so the phone's picker looks identical.
/// </summary>
public sealed class RemoteChip
{
    public string Name { get; set; } = "";
    public string? Glyph { get; set; }
    public string? Description { get; set; }
    public string? Value { get; set; }

    /// <summary>Where it comes from when it isn't the user's own in Lumi, such as a plugin or the project's folder.</summary>
    public string? Source { get; set; }
}

public sealed class RemoteToolCall
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? DisplayName { get; set; }
    /// <summary>
    /// What kind of step this is, as the desktop's transcript icon key (read, edit, search, web,
    /// terminal, ...). Null from a host predating icons; the phone then draws a generic step.
    /// </summary>
    public string? Icon { get; set; }
    public string? Input { get; set; }
    public string? Output { get; set; }
    /// <summary>research | work | verify | other.</summary>
    public string Category { get; set; } = "other";
    /// <summary>InProgress | Completed | Failed | Stopped.</summary>
    public string Status { get; set; } = "Completed";
    public double? DurationMs { get; set; }
}

public sealed class RemoteFileChange
{
    /// <summary>Display-safe path relative to the active workspace when possible.</summary>
    public string Path { get; set; } = "";
    public string FileName { get; set; } = "";
    /// <summary>Created | Modified | Deleted.</summary>
    public string Operation { get; set; } = "Modified";
    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
    /// <summary>What the PC finds it by among a Workspace's edits, since two files can read the same. Null anywhere else.</summary>
    public string? Id { get; set; }
}

public sealed class RemoteActivityDetails
{
    public Guid ChatId { get; set; }
    public string ActivityId { get; set; } = "";
    public List<RemoteToolCall> Tools { get; set; } = [];
    public int TotalFileChangeCount { get; set; }
    public List<RemoteFileChange> FileChanges { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TechnicalDetailsDeferred { get; set; }
    /// <summary>What an opened <see cref="RemoteWorkCard"/> lists. Null when the request named no card.</summary>
    public List<RemoteWorkStep>? Steps { get; set; }
    /// <summary>What opened reasoning says.</summary>
    public string? Text { get; set; }
    /// <summary>
    /// The rows an opened fold covers, or the one of a card that was asked for by its own id. For
    /// <see cref="RemoteProtocol.PlaceOfMessage"/>, the row that shows the message and then the fold that covers it, if one does.
    /// </summary>
    public List<RemoteTranscriptItem>? Rows { get; set; }
    /// <summary>
    /// The row <see cref="Rows"/> go on from: the last one the phone said it has of the fold, which only ever grows. Null
    /// when they are all it covers.
    /// </summary>
    public string? After { get; set; }
    /// <summary>What changed in a file, when that was asked for (<c>diff=</c>).</summary>
    public RemoteFileDiff? Diff { get; set; }
}

/// <summary>One live request to show a deliverable. Never part of a saved transcript or a replay.</summary>
public sealed record RemoteFilePreviewRequest(Guid ChatId, RemoteAttachment File);

/// <summary>Only resources named by a shared document and separately shared in its chat.</summary>
public sealed class RemoteFileAssets
{
    public const int MaxCount = 16;
    public const int MaxBytes = 4 * 1024 * 1024;
    public const int MaxJsonBytes = 6 * 1024 * 1024;
    public Dictionary<string, byte[]> Items { get; set; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsIncomplete { get; set; }
}

public sealed class RemoteAttachment
{
    public string Path { get; set; } = "";
    public string FileName { get; set; } = "";
    public string? Extension { get; set; }
    /// <summary>The stored source message for a downloadable file; otherwise null.</summary>
    public Guid? MessageId { get; set; }
    /// <summary>A file offered by the chat's current Workspace page rather than by a message.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? WorkspaceFileId { get; set; }
    [JsonIgnore]
    public Guid? DownloadId => MessageId ?? WorkspaceFileId;
    /// <summary>Position of a file in a user message's attachments. Null for announced files.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AttachmentIndex { get; set; }
    /// <summary>"12.3 KB". Empty for a file that is gone, and null when the PC doesn't say.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SizeText { get; set; }
}

/// <summary>A skill a message used.</summary>
public sealed record RemoteMessageSkill(string Name, string? Description);

/// <summary>Another chat a message brought in.</summary>
public sealed record RemoteChatLink(Guid Id, string Title);

public sealed class RemoteSource
{
    public string Title { get; set; } = "";
    public string? Snippet { get; set; }
    public string? Url { get; set; }
}

public sealed class RemoteInlineImage
{
    public int Index { get; set; }
    public string FileName { get; set; } = "";
}

public sealed class RemoteQuestion
{
    public string QuestionId { get; set; } = "";
    public string Text { get; set; } = "";
    public List<string> Options { get; set; } = [];
    public bool AllowFreeText { get; set; } = true;
    public bool AllowMultiSelect { get; set; }
    public bool IsAnswered { get; set; }
    public string? Answer { get; set; }
}

public sealed class RemoteInputRequest
{
    public string Kind { get; set; } = "form";
    public string Definition { get; set; } = "";
    public string? StateJson { get; set; }
    public string Status { get; set; } = "Expired";
}

public sealed class RemoteInteractionReceipt
{
    public Guid SourceMessageId { get; set; }
    public string BlockId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Status { get; set; } = "Submitted";
    public string? Error { get; set; }
    /// <summary>The submitted action (use, compare, submit, remaining, assumptions, discuss); presentation only.</summary>
    public string? Action { get; set; }
}

/// <summary>
/// One renderable row in the mobile transcript. A single flat shape (rather than a polymorphic
/// hierarchy) keeps the wire format trim-safe, source-generator friendly and forward compatible:
/// an unknown <see cref="Kind"/> degrades to plain text instead of failing to deserialize.
/// </summary>
public sealed class RemoteTranscriptItem
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = RemoteProtocol.ItemKinds.Assistant;
    public string? Text { get; set; }
    public string? Author { get; set; }
    public string? RequestId { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    /// <summary>None | Queued | Steering | Steered | Failed for a mid-turn user message.</summary>
    public string? SteerState { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanSendNow { get; set; }
    /// <summary>
    /// The PC can still take this mid-turn message back before the reply reads it
    /// (<see cref="RemoteProtocol.Actions.QueueSteeredMessage"/>, <see cref="RemoteProtocol.Actions.RemoveSteeredMessage"/>):
    /// a window there shows the chat. False from a PC that predates them.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanWithdraw { get; set; }
    /// <summary>
    /// Edit applies beside a message the PC can take back (<see cref="RemoteProtocol.Actions.EditSteeredMessage"/>):
    /// the phone's composer can take the whole message back, as <see cref="RemoteQueuedMessage.CanEdit"/> says for a
    /// queued one.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanEditSteer { get; set; }
    public bool IsStreaming { get; set; }
    /// <summary>
    /// The desktop's recorded assistant role: true for progress, false for an answer part. Null for
    /// older history or hosts, whose progress is inferred from the messages that follow.
    /// </summary>
    public bool? IsProgress { get; set; }
    /// <summary>Header label for grouped kinds, or a linked-chat title embedded in an answer.</summary>
    public string? Label { get; set; }
    /// <summary>
    /// For work, the transcript icon key of what it is doing: the running step's while it runs, then
    /// the kind all its steps share, or "mixed". Null from a host predating icons.
    /// </summary>
    public string? Icon { get; set; }
    public string? Status { get; set; }
    public double? DurationMs { get; set; }
    public string? Model { get; set; }
    public string? ActivityId { get; set; }
    public int? ActionCount { get; set; }
    public long? DetailVersion { get; set; }
    public int? FileChangeCount { get; set; }
    public List<RemoteToolCall>? Tools { get; set; }
    public List<RemoteFileChange>? FileChanges { get; set; }
    /// <summary>
    /// With <see cref="RemoteProtocol.Capabilities.WorkCardsV1"/>, a run of work as the desktop's cards. Only the id,
    /// kind and status of the row accompany them; the turn has the files the work changed.
    /// </summary>
    public List<RemoteWorkCard>? Cards { get; set; }
    public List<RemoteAttachment>? Attachments { get; set; }
    public List<string>? RunOptions { get; set; }
    public List<RemoteSource>? Sources { get; set; }
    public string? SourceDetailsVersion { get; set; }
    public List<RemoteInlineImage>? InlineImages { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InlineImagesOnDemand { get; set; }
    public Dictionary<string, string>? InteractionStates { get; set; }
    public string? InteractionLanguage { get; set; }
    public RemoteQuestion? Question { get; set; }
    public RemoteInputRequest? InputRequest { get; set; }
    public RemoteInteractionReceipt? InteractionReceipt { get; set; }
    /// <summary>A chat this item leads to: one Lumi started or messaged, or, on a user message, the chat that sent it.</summary>
    public Guid? LinkedChatId { get; set; }
    /// <summary>My Lumi: how the chat its card opens stands now, by the state's name. Null once that chat is gone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkedChatState { get; set; }
    /// <summary>My Lumi: the stored message this bubble shows (one reply can show as several bubbles).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MessageId { get; set; }
    /// <summary>My Lumi: the emoji reaction on the message, shown on its last bubble.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reaction { get; set; }
    /// <summary>My Lumi: the user changed this message after sending it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsEdited { get; set; }
    /// <summary>My Lumi: Lumi has taken this message of the user's (it worked, replied or reacted after it).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsSeen { get; set; }
    /// <summary>
    /// The answer a user message replies to, as its quote shows it: in every chat with
    /// <see cref="RemoteProtocol.Capabilities.RepliesCommentsV1"/>, in My Lumi's before it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QuoteAuthor { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QuoteText { get; set; }
    /// <summary>The message <see cref="QuoteText"/> is from, which the quote leads to.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? QuoteMessageId { get; set; }
    /// <summary>The comments a user message carries, each excerpt on one line.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RemoteMessageComment>? Comments { get; set; }
    /// <summary>
    /// A user message sent with comments alone: <see cref="Text"/> only lists them, for phones that don't show
    /// <see cref="Comments"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasOnlyComments { get; set; }
    /// <summary>The host accepts retry_error for this error's id while it still ends the chat.</summary>
    // Preview clients treated "canRetry" as permission to edit and truncate from the user message.
    [JsonPropertyName("canRetryError")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanRetry { get; set; }
    /// <summary>The skills a message used that the messages before it didn't show, as on the desktop.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RemoteMessageSkill>? Skills { get; set; }
    /// <summary>The other chats a user message brought in.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RemoteChatLink>? ReferencedChats { get; set; }
    /// <summary>
    /// For a job wake shown as its job's single status line: the latest status a run that found
    /// nothing new reported. Null for any other row, and from hosts that predate status lines.
    /// </summary>
    public string? JobRunStatus { get; set; }
    /// <summary>For a status line: its run is still checking (<see cref="JobRunStatus"/> is the status before it).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? JobRunChecking { get; set; }
    /// <summary>For a status line: how many quiet checks it stands for, when that is more than its own.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? JobRunCount { get; set; }
}

/// <summary>One user turn plus everything the assistant produced in response.</summary>
public sealed class RemoteTranscriptTurn
{
    public string Id { get; set; } = "";
    /// <summary>
    /// The completed answer after this turn's work. Null while active, interrupted, or when the
    /// window does not contain that answer. Items always retain their original chronology.
    /// </summary>
    public string? FinalAnswerId { get; set; }
    /// <summary>Elapsed work before the final answer, derived from persisted message/tool timing.</summary>
    public double? WorkDurationMs { get; set; }
    /// <summary>
    /// Lumi has stopped working on this turn: a later message moved on, or the chat went idle. Its
    /// finished work folds up to its last word even without a final answer, as on the desktop. Null
    /// while it runs, and from hosts that predate it, which fold only before a final answer.
    /// </summary>
    public bool? IsSettled { get; set; }
    /// <summary>
    /// With <see cref="RemoteProtocol.Capabilities.WorkCardsV1"/>, the turn's work comes as the desktop's cards, folded as
    /// it folds them. False from hosts that predate it, and the phone arranges the work itself.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasWorkCards { get; set; }
    /// <summary>The files the whole turn changed, once it ends. Only with <see cref="HasWorkCards"/>.</summary>
    public List<RemoteFileChange>? FileChanges { get; set; }
    /// <summary>What a file of <see cref="FileChanges"/> is asked for by, to read its <see cref="RemoteActivityDetails.Diff"/>.</summary>
    public string? FileChangesId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int FileChangeCount { get; set; }
    public List<RemoteTranscriptItem> Items { get; set; } = [];
    /// <summary>When rows are reused, reconstructs the turn from the caller's known rows and the supplied items.</summary>
    public List<string>? ItemOrder { get; set; }
    /// <summary>The caller has this many of the turn's first rows, which <see cref="Items"/> leaves out.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ItemsHeld { get; set; }
    /// <summary>The caller has this whole turn, and named it by this key: only <see cref="Id"/> is current here.</summary>
    public string? SameAs { get; set; }

    internal RemoteTranscriptTurn WithId(string id)
    {
        var turn = (RemoteTranscriptTurn)MemberwiseClone();
        turn.Id = id;
        return turn;
    }
}

public sealed class RemoteTranscript
{
    public Guid ChatId { get; set; }
    public string Title { get; set; } = "";
    /// <summary>
    /// Stable for one running server generation. A changed value starts a new revision sequence.
    /// Null is the backward-compatible legacy shape and keeps ordinary monotonic revision handling.
    /// </summary>
    public string? RevisionEpoch { get; set; }
    /// <summary>Increments on every transcript mutation so clients can skip redundant renders.</summary>
    public long Revision { get; set; }
    /// <summary>Zero-based index of the first raw chat message represented by this window.</summary>
    public int WindowStartMessageIndex { get; set; }
    /// <summary>Exclusive zero-based index immediately after the last raw message in this window.</summary>
    public int WindowEndMessageIndex { get; set; }
    public int TotalRawMessageCount { get; set; }
    /// <summary>Exclusive raw position before the live assistant reply, when one is still streaming.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReadThroughMessageCount { get; set; }
    public bool HasEarlierMessages { get; set; }
    public bool HasLaterMessages { get; set; }
    /// <summary>True when this response represents the current tail of the chat.</summary>
    public bool IsLatestWindow { get; set; } = true;

    /// <summary>
    /// Identifies this exact latest-window projection. A phone sends it back as <c>known=</c>; an
    /// unchanged projection is then answered without turns. Null for history pages.
    /// </summary>
    public string? TranscriptVersion { get; set; }

    /// <summary>
    /// True when the phone's <c>known=</c> version still describes the projection: <see cref="Turns"/>
    /// is empty and only <see cref="Status"/>, title and revision are current.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsUnchanged { get; set; }

    public List<RemoteTranscriptTurn> Turns { get; set; } = [];
    public RemoteChatStatus Status { get; set; } = new();

    /// <summary>
    /// The chat is My Lumi: its turns hold only what shows as bubbles (the user's messages, Lumi's, the
    /// wakes between them and anything it asks), so the phone lays them out as a messaging app does.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsCompanion { get; set; }

    /// <summary>Who My Lumi is, for the chat's header. Only on <see cref="IsCompanion"/> transcripts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteCompanionProfile? Companion { get; set; }
}

/// <summary>Hot-path streaming delta so the phone updates without refetching the transcript.</summary>
public sealed class RemoteStreamDelta
{
    public Guid ChatId { get; set; }
    public string ItemId { get; set; } = "";
    /// <summary>Expected current client text length. -1 means replace the row wholesale.</summary>
    public int Offset { get; set; }
    /// <summary>Only the newly appended bounded text.</summary>
    public string Text { get; set; } = "";
    public bool IsReasoning { get; set; }
    /// <summary>The text is of work the phone has open (<see cref="RemoteEventSubscription.OpenWork"/>), not of a row.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsWork { get; set; }
}

/// <summary>
/// Tells the phone that a chat's transcript changed shape and must be refetched. Both sides go
/// through this DTO on purpose: it used to be hand-written JSON on the server and parsed as a bare
/// GUID on the client, so every invalidation was silently dropped and phones never refreshed.
/// </summary>
public sealed class RemoteTranscriptInvalidated
{
    public Guid ChatId { get; set; }
    public string? RevisionEpoch { get; set; }
    public long Revision { get; set; }
}
