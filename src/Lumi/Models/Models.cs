using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json.Serialization;
using Lumi.Localization;
using Lumi.Remote.Protocol;
using Lumi.UI;

namespace Lumi.Models;

/// <summary>
/// Transient delivery status for a user message sent while a turn is running. Session-only
/// (never persisted) — it exists so the transcript can confirm whether a mid-turn message actually
/// landed in the live turn (<see cref="Steered"/>) versus a normal turn-start message.
/// <see cref="Queued"/> covers a message that could not be injected safely yet (for example, the
/// session is still starting up or a nested sub-agent owns the active trajectory) and is waiting to
/// be delivered.
/// </summary>
public enum MessageSteerState
{
    None,
    Queued,
    Steering,
    Steered,
    Failed
}

/// <summary>What the turns going back discards did to a file the agent changed.</summary>
public enum RewindFileChange
{
    Modified,
    Created,
    Deleted
}

/// <summary>
/// A file the agent changed after a message: going back to before that message puts it back as it
/// was (deleting a file the agent created, bringing back one it deleted).
/// </summary>
public sealed record RewindFile(string Path, RewindFileChange Change, long LinesAdded = 0, long LinesRemoved = 0);

/// <summary>Why going back left a file the agent changed as it is.</summary>
public enum RewindKeptReason
{
    /// <summary>The file changed after the agent last wrote it, so the person's own edits stay.</summary>
    ChangedSince,
    /// <summary>The runtime kept no faithful copy of the file from before (it was too large, say).</summary>
    NoCopy
}

public sealed record RewindKeptFile(RewindFile File, RewindKeptReason Reason);

public enum RewindFilesStatus
{
    /// <summary>The files in <see cref="RewindFilesOutcome.Restored"/> were put back; any kept were left as they are.</summary>
    Restored,
    /// <summary>Work was still running in the session, so no file was touched.</summary>
    Busy,
    /// <summary>The session can't put files back (it didn't track them), so no file was touched.</summary>
    Unavailable,
    /// <summary>Putting the files back failed and was undone: every file is as it was.</summary>
    Failed,
    /// <summary>Putting the files back failed part way and could not be fully undone.</summary>
    Incomplete,
    /// <summary>Copilot's answer was lost while it put the files back, so which ones it put back isn't known.</summary>
    Unconfirmed
}

/// <summary>
/// What going back to an earlier message did to the files the agent changed after it. Session-only:
/// it is kept on the message sent in place of the edited one for its receipt, never saved.
/// </summary>
public sealed record RewindFilesOutcome(
    RewindFilesStatus Status,
    IReadOnlyList<RewindFile> Restored,
    IReadOnlyList<RewindKeptFile> Kept,
    string? Error = null)
{
    public static RewindFilesOutcome NotRestored(RewindFilesStatus status, string? error = null)
        => new(status, [], [], error);
}

public enum SessionFailureDisposition
{
    Fatal,
    RetrySameSession,
    RebuildSession
}

public enum EmbeddedAppKind
{
    /// <summary>A connector tool's HTML interface (MCP Apps).</summary>
    McpApp,
    /// <summary>A web surface a Copilot extension serves for a canvas instance.</summary>
    Canvas,
}

/// <summary>
/// An interactive app a tool call opened, kept on that tool's message so the transcript and the
/// Workspace can reopen it. Only what identifies the app and what the tool exchanged is saved; its
/// interface is fetched again from the chat's live session when it opens.
/// </summary>
public sealed class EmbeddedApp
{
    public EmbeddedAppKind Kind { get; set; }
    public string Title { get; set; } = "";
    /// <summary>The connector or extension providing the app, as the user knows it.</summary>
    public string? SourceName { get; set; }
    /// <summary>The Copilot session a canvas was last open in (resume reopens only its own).</summary>
    public string? SessionId { get; set; }

    public string? ServerName { get; set; }
    public string? ResourceUri { get; set; }
    /// <summary>The tool's arguments (an MCP App) or the canvas's open input.</summary>
    public string? InputJson { get; set; }
    public string? ResultJson { get; set; }
    /// <summary>What the app asked to add to the chat's next turn (<c>ui/update-model-context</c>).</summary>
    public string? ModelContextJson { get; set; }

    public string? ExtensionId { get; set; }
    public string? CanvasId { get; set; }
    public string? InstanceId { get; set; }
    public bool IsClosed { get; set; }

    [JsonIgnore] public string? Html { get; set; }
    [JsonIgnore] public string? MetadataJson { get; set; }
    /// <summary>The canvas's current address, valid only while its extension process runs.</summary>
    [JsonIgnore] public string? Url { get; set; }

    public EmbeddedApp Clone() => (EmbeddedApp)MemberwiseClone();
}

public class ChatMessage
{
    private Guid _id = Guid.NewGuid();
    public Guid Id { get => _id; set => SetPersisted(ref _id, value); }
    private string _role = "user";
    public string Role { get => _role; set => SetPersisted(ref _role, value); } // user, assistant, system, tool, reasoning, error
    private string _content = "";
    public string Content { get => _content; set => SetPersisted(ref _content, value); }
    private string? _author;
    public string? Author { get => _author; set => SetPersisted(ref _author, value); }
    private Guid? _senderChatId;
    /// <summary>
    /// The chat that sent this user message with <c>manage_chats</c>; <see cref="Author"/> keeps the title it had
    /// then. Null for every other message, and for those sent before Lumi kept this.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SenderChatId { get => _senderChatId; set => SetPersisted(ref _senderChatId, value); }
    private string? _remoteRequestId;
    /// <summary>Authenticated mobile request that created this user message, when applicable.</summary>
    public string? RemoteRequestId { get => _remoteRequestId; set => SetPersisted(ref _remoteRequestId, value); }
    private DateTimeOffset _timestamp = DateTimeOffset.Now;
    public DateTimeOffset Timestamp { get => _timestamp; set => SetPersisted(ref _timestamp, value); }
    private string? _toolName;
    public string? ToolName { get => _toolName; set => SetPersisted(ref _toolName, value); }
    private string? _toolSkillName;
    /// <summary>Display name for a native skill call; the original runtime arguments remain in Content.</summary>
    public string? ToolSkillName { get => _toolSkillName; set => SetPersisted(ref _toolSkillName, value); }
    private string? _toolCallId;
    public string? ToolCallId { get => _toolCallId; set => SetPersisted(ref _toolCallId, value); }
    private string? _parentToolCallId;
    public string? ParentToolCallId { get => _parentToolCallId; set => SetPersisted(ref _parentToolCallId, value); }
    private string? _toolStatus;
    public string? ToolStatus { get => _toolStatus; set => SetPersisted(ref _toolStatus, value); } // InProgress, Completed, Failed, Stopped
    private string? _toolOutput;
    public string? ToolOutput { get => _toolOutput; set => SetPersisted(ref _toolOutput, value); }
    private EmbeddedApp? _embeddedApp;
    /// <summary>The app this tool opened. Changing it in place takes <see cref="MarkChanged"/> to be saved.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EmbeddedApp? EmbeddedApp { get => _embeddedApp; set => SetPersisted(ref _embeddedApp, value); }

    private DateTimeOffset? _toolStartedAt;
    /// <summary>
    /// Wall-clock instant this tool call started, stamped from the SDK's tool-start event. Persisted
    /// so elapsed time is a property of the command itself rather than of the UI session that
    /// happened to observe it — switching or reopening a chat no longer restarts the clock.
    /// </summary>
    public DateTimeOffset? ToolStartedAt { get => _toolStartedAt; set => SetPersisted(ref _toolStartedAt, value); }

    private double? _toolDurationMs;
    /// <summary>
    /// Final duration of this tool call in milliseconds, frozen when the call reaches a terminal
    /// status. Null while it is still running, or when its start was never observed.
    /// </summary>
    public double? ToolDurationMs { get => _toolDurationMs; set => SetPersisted(ref _toolDurationMs, value); }

    private string? _planSnapshot;
    /// <summary>
    /// The agent's plan right after this <c>sql</c> call changed it, read back from the session's todos
    /// table (<c>session.todos_changed</c>), as a <c>todoList</c> JSON array of titles and statuses. Null
    /// for every other message; a call that carries it shows as a plan update instead of a query.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlanSnapshot { get => _planSnapshot; set => SetPersisted(ref _planSnapshot, value); }

    private List<string>? _generatedImages;
    /// <summary>
    /// The files an <c>image_generation</c> call saved, read from its result's <c>saved_to</c> lines. Null for
    /// every other message, and until the call succeeds.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? GeneratedImages { get => _generatedImages; set => SetPersisted(ref _generatedImages, value); }
    private Guid? _linkedChatId;
    public Guid? LinkedChatId { get => _linkedChatId; set => SetPersisted(ref _linkedChatId, value); }
    private string? _linkedChatTitle;
    public string? LinkedChatTitle { get => _linkedChatTitle; set => SetPersisted(ref _linkedChatTitle, value); }
    private string? _questionId;
    public string? QuestionId { get => _questionId; set => SetPersisted(ref _questionId, value); }
    private string? _questionText;
    public string? QuestionText { get => _questionText; set => SetPersisted(ref _questionText, value); }
    private string? _questionOptions;
    public string? QuestionOptions { get => _questionOptions; set => SetPersisted(ref _questionOptions, value); }
    private bool? _questionAllowFreeText;
    public bool? QuestionAllowFreeText { get => _questionAllowFreeText; set => SetPersisted(ref _questionAllowFreeText, value); }
    private bool? _questionAllowMultiSelect;
    public bool? QuestionAllowMultiSelect { get => _questionAllowMultiSelect; set => SetPersisted(ref _questionAllowMultiSelect, value); }
    private Dictionary<string, string>? _interactionStates;
    /// <summary>User-owned UI state keyed by a response block's stable id.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? InteractionStates { get => _interactionStates; set => SetPersisted(ref _interactionStates, value); }
    private string? _inputKind;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputKind { get => _inputKind; set => SetPersisted(ref _inputKind, value); }
    private string? _inputDefinition;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputDefinition { get => _inputDefinition; set => SetPersisted(ref _inputDefinition, value); }
    private string? _inputAnswer;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputAnswer { get => _inputAnswer; set => SetPersisted(ref _inputAnswer, value); }
    private bool _inputCanceled;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InputCanceled { get => _inputCanceled; set => SetPersisted(ref _inputCanceled, value); }

    private JobRunRecord? _jobRun;
    /// <summary>
    /// On the wake message of a job run with quiet delivery: the job, its delivery when it ran, and the
    /// run's outcome and status.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JobRunRecord? JobRun { get => _jobRun; set => SetPersisted(ref _jobRun, value); }

    private ChatActivity? _activity;
    /// <summary>An internal input, distinct from a scheduled job or a message typed by the user.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatActivity? Activity { get => _activity; set => SetPersisted(ref _activity, value); }

    [JsonIgnore]
    internal ChatRunRecord? Run => (ChatRunRecord?)Activity ?? JobRun;

    private bool _replyToSender;
    /// <summary>The reply is only for the sending chat. A consumed steer keeps the turn's audience for resume.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplyToSender { get => _replyToSender; set => SetPersisted(ref _replyToSender, value); }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InteractionReceipt? InteractionReceipt
    {
        get => _interactionReceipt;
        set
        {
            if (ReferenceEquals(_interactionReceipt, value))
                return;
            if (_interactionReceipt is not null)
                _interactionReceipt.PropertyChanged -= OnInteractionReceiptChanged;
            _interactionReceipt = value;
            if (value is not null)
                value.PropertyChanged += OnInteractionReceiptChanged;
            MarkChanged();
        }
    }

    private InteractionReceipt? _interactionReceipt;

    // A receipt's status lives on its own object, so its changes are changes to this message too.
    private void OnInteractionReceiptChanged(object? sender, PropertyChangedEventArgs e) => MarkChanged();
    private bool _isStreaming;
    public bool IsStreaming { get => _isStreaming; set => SetPersisted(ref _isStreaming, value); }

    private bool _isInterrupted;

    /// <summary>Assistant text kept in the transcript from an interrupted stream, not a finished reply.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsInterrupted { get => _isInterrupted; set => SetPersisted(ref _isInterrupted, value); }

    private bool? _isProgress;
    /// <summary>
    /// Whether this assistant message was a progress update written while working (true) or part of
    /// the answer (false), decided from the SDK's evidence when the message arrived. Null when there was
    /// no such evidence — history recorded before Lumi kept this, or a message cut off before it
    /// finished — whose role is then inferred from what followed it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsProgress { get => _isProgress; set => SetPersisted(ref _isProgress, value); }

    /// <summary>
    /// Session-only id of the model call that produced this assistant message. A reply split around
    /// reasoning arrives as several messages sharing it, which are classified together.
    /// </summary>
    [JsonIgnore]
    internal string? ApiCallId { get; set; }

    private string? _model;
    public string? Model { get => _model; set => SetPersisted(ref _model, value); }
    private string? _reasoningEffort;
    public string? ReasoningEffort { get => _reasoningEffort; set => SetPersisted(ref _reasoningEffort, value); }
    private string? _contextWindowTier;
    public string? ContextWindowTier { get => _contextWindowTier; set => SetPersisted(ref _contextWindowTier, value); }
    private Guid? _agentId;
    public Guid? AgentId { get => _agentId; set => SetPersisted(ref _agentId, value); }
    private string? _sdkAgentName;
    public string? SdkAgentName { get => _sdkAgentName; set => SetPersisted(ref _sdkAgentName, value); }
    private bool _hasAgentSelection;
    public bool HasAgentSelection { get => _hasAgentSelection; set => SetPersisted(ref _hasAgentSelection, value); }
    private List<string> _activeMcpServerNames = [];
    public List<string> ActiveMcpServerNames { get => _activeMcpServerNames; set => SetPersisted(ref _activeMcpServerNames, value); }
    private bool _hasMcpSelection;
    public bool HasMcpSelection { get => _hasMcpSelection; set => SetPersisted(ref _hasMcpSelection, value); }
    private List<string> _attachments = [];
    public List<string> Attachments { get => _attachments; set => SetPersisted(ref _attachments, value); }
    private List<SearchSource> _sources = [];
    public List<SearchSource> Sources { get => _sources; set => SetPersisted(ref _sources, value); }
    private List<SkillReference> _activeSkills = [];
    public List<SkillReference> ActiveSkills { get => _activeSkills; set => SetPersisted(ref _activeSkills, value); }
    private MessageReply? _replyTo;
    /// <summary>
    /// The earlier assistant message (or the excerpt of it) this user message replies to, or null for
    /// an ordinary message. The quote travels with the message so the model receives it on every
    /// send, resend, and transcript replay.
    /// </summary>
    public MessageReply? ReplyTo { get => _replyTo; set => SetPersisted(ref _replyTo, value); }
    private List<MessageComment>? _comments;
    /// <summary>
    /// Comments the user left on parts of earlier assistant messages and sent with this message, or null for
    /// none. Like a reply's quote, they travel with the message, so the model receives them on every send,
    /// resend and transcript replay.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<MessageComment>? Comments { get => _comments; set => SetPersisted(ref _comments, value); }
    private string? _reaction;
    /// <summary>
    /// A reaction on this message, in My Lumi's bubbles: the user's on a message from Lumi, Lumi's on one
    /// from the user (an emoji such as "❤️"). Null for none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reaction { get => _reaction; set => SetPersisted(ref _reaction, value); }
    private DateTimeOffset? _editedAt;
    /// <summary>When the user last edited this message in My Lumi; null when it reads as sent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? EditedAt { get => _editedAt; set => SetPersisted(ref _editedAt, value); }
    private List<ChatReference>? _referencedChats;
    /// <summary>
    /// Other chats the user brought into this message, or null for none. Their transcripts are read
    /// into the prompt when the message is sent (and on resend), so the model sees what they hold.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ChatReference>? ReferencedChats { get => _referencedChats; set => SetPersisted(ref _referencedChats, value); }
    private SessionFailureDisposition? _failureDisposition;
    /// <summary>
    /// Recovery decision captured from a structured session error. Persisted so reopening a chat
    /// does not have to infer behavior from localized display text.
    /// </summary>
    public SessionFailureDisposition? FailureDisposition { get => _failureDisposition; set => SetPersisted(ref _failureDisposition, value); }

    /// <summary>A local send held by Pause, restored to the FIFO when this chat is loaded.</summary>
    public bool IsPendingPausedSend { get => _isPendingPausedSend; set => SetPersisted(ref _isPendingPausedSend, value); }
    private bool _isPendingPausedSend;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ChatRunOptions RunOptions { get => _runOptions; set => SetPersisted(ref _runOptions, value); }
    private ChatRunOptions _runOptions;

    /// <summary>
    /// The message's position key in the chat's stored transcript (1-based, ordered), or 0 while it
    /// has never been stored. Assigned by the chat store; a copy made with <see cref="Clone"/> is new.
    /// </summary>
    [JsonIgnore]
    internal long StorageSeq { get; set; }

    private static long _lastRevision;

    /// <summary>The newest <see cref="Revision"/> of any message.</summary>
    internal static long LastRevision => Interlocked.Read(ref _lastRevision);

    /// <summary>
    /// Increases whenever a persisted field changes, so saves can write only changed messages. It counts across all messages,
    /// so of two changes the later one has the higher number.
    /// </summary>
    [JsonIgnore]
    internal long Revision { get; private set; }

    /// <summary>The <see cref="Revision"/> last written to storage; -1 forces the next save to write it.</summary>
    [JsonIgnore]
    internal long PersistedRevision { get; set; } = -1;

    /// <summary>True when the message holds changes storage has not received yet.</summary>
    [JsonIgnore]
    internal bool HasUnpersistedChanges => Revision != PersistedRevision;

    /// <summary>
    /// Records a change made inside one of the message's collections or nested objects, which the
    /// property setters cannot see (for example adding a source to <see cref="Sources"/>).
    /// </summary>
    public void MarkChanged() => Revision = Interlocked.Increment(ref _lastRevision);

    private void SetPersisted<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        MarkChanged();
    }

    private MessageSteerState _steerDelivery;

    /// <summary>Session-only steer delivery status (not serialized). Set when this message is steered
    /// into a running turn so the badge survives transcript/VM rebuilds within the session.</summary>
    [JsonIgnore]
    public MessageSteerState SteerDelivery
    {
        get => _steerDelivery;
        set
        {
            _steerDelivery = value;
            if (value != MessageSteerState.Queued)
                IsPendingPausedSend = false;
        }
    }

    /// <summary>
    /// Session-only availability for requesting immediate delivery of a locally queued message.
    /// A setup-time request waits for the first SDK turn to start before aborting it, so session/MCP
    /// setup is preserved.
    /// </summary>
    [JsonIgnore]
    public bool CanSendNowWhenQueued { get; set; }

    /// <summary>A deferred interruption must not become a steer when the current turn continues.</summary>
    [JsonIgnore]
    internal bool RequiresFreshTurn { get; set; }

    /// <summary>
    /// Session-only (not serialized): what going back did to the files the agent changed, on the
    /// message an edit sent in place of the edited one, so its receipt survives transcript rebuilds.
    /// </summary>
    [JsonIgnore]
    public RewindFilesOutcome? FileRewind { get; set; }

    /// <summary>An external send's accepted selection belongs to its queued message, not later composer edits.</summary>
    [JsonIgnore]
    internal bool HasExternalModelSelection { get; set; }

    /// <summary>
    /// Deep-copies this message, including its mutable collections, so the copy can be mutated or
    /// serialized without touching the original. Callers that need a *distinct* message (rather
    /// than a snapshot of this one) must overwrite <see cref="Id"/> afterwards.
    /// </summary>
    /// <remarks>
    /// Kept as the single copy site for <see cref="ChatMessage"/>: persistence snapshots and chat
    /// forking both use it, so a newly added field can't be silently dropped by one of them.
    /// </remarks>
    public ChatMessage Clone() => new()
    {
        Id = Id,
        Role = Role,
        Content = Content,
        Author = Author,
        SenderChatId = SenderChatId,
        RemoteRequestId = RemoteRequestId,
        Timestamp = Timestamp,
        ToolName = ToolName,
        ToolSkillName = ToolSkillName,
        ToolCallId = ToolCallId,
        ParentToolCallId = ParentToolCallId,
        ToolStatus = ToolStatus,
        ToolOutput = ToolOutput,
        EmbeddedApp = EmbeddedApp?.Clone(),
        ToolStartedAt = ToolStartedAt,
        ToolDurationMs = ToolDurationMs,
        PlanSnapshot = PlanSnapshot,
        LinkedChatId = LinkedChatId,
        LinkedChatTitle = LinkedChatTitle,
        QuestionId = QuestionId,
        QuestionText = QuestionText,
        QuestionOptions = QuestionOptions,
        QuestionAllowFreeText = QuestionAllowFreeText,
        QuestionAllowMultiSelect = QuestionAllowMultiSelect,
        InteractionStates = InteractionStates is null ? null : new Dictionary<string, string>(InteractionStates, StringComparer.Ordinal),
        InputKind = InputKind,
        InputDefinition = InputDefinition,
        InputAnswer = InputAnswer,
        InputCanceled = InputCanceled,
        JobRun = JobRun,
        Activity = Activity is { AdditionalInputs: { } inputs } activity
            ? activity with { AdditionalInputs = Array.ConvertAll(inputs, static input => input.Clone()) }
            : Activity,
        ReplyToSender = ReplyToSender,
        InteractionReceipt = InteractionReceipt?.Clone(),
        IsStreaming = IsStreaming,
        IsInterrupted = IsInterrupted,
        IsProgress = IsProgress,
        ApiCallId = ApiCallId,
        Model = Model,
        ReasoningEffort = ReasoningEffort,
        ContextWindowTier = ContextWindowTier,
        HasExternalModelSelection = HasExternalModelSelection,
        RequiresFreshTurn = RequiresFreshTurn,
        AgentId = AgentId,
        SdkAgentName = SdkAgentName,
        HasAgentSelection = HasAgentSelection,
        ActiveMcpServerNames = [..ActiveMcpServerNames],
        HasMcpSelection = HasMcpSelection,
        Attachments = [..Attachments],
        FailureDisposition = FailureDisposition,
        IsPendingPausedSend = IsPendingPausedSend,
        RunOptions = RunOptions,
        ReplyTo = ReplyTo?.Clone(),
        Comments = Comments?.Select(static comment => comment.Clone()).ToList(),
        Reaction = Reaction,
        EditedAt = EditedAt,
        ReferencedChats = ReferencedChats?.Select(static reference => reference.Clone()).ToList(),
        ActiveSkills = [..ActiveSkills.Select(static s => new SkillReference
        {
            Name = s.Name,
            Glyph = s.Glyph,
            Description = s.Description,
            Content = s.Content
        })],
        Sources = [..Sources.Select(static s => new SearchSource
        {
            Title = s.Title,
            Snippet = s.Snippet,
            Url = s.Url
        })]
    };

    // An edit must not change a message that is still visible and may be saved before the resend
    // is accepted. Keep its position so the cut also works for a message outside the live tail.
    internal ChatMessage CloneForEdit()
    {
        var copy = Clone();
        copy.StorageSeq = StorageSeq;
        return copy;
    }

    /// <summary>Stamps the tool call's start instant. Idempotent: a replayed or duplicated start
    /// event keeps the original stamp so the measured duration stays honest.</summary>
    public void MarkToolStarted(DateTimeOffset startedAt) => ToolStartedAt ??= startedAt;

    /// <summary>Freezes the tool call's final duration. No-ops when the duration is already frozen
    /// (duplicate/out-of-order terminal events) or when the start was never observed, so a call
    /// reports no time rather than a fabricated one. Returns true when a duration was recorded.</summary>
    public bool MarkToolFinished(DateTimeOffset finishedAt)
    {
        if (ToolDurationMs is not null || ToolStartedAt is not { } startedAt)
            return false;

        ToolDurationMs = Math.Max(0, (finishedAt - startedAt).TotalMilliseconds);
        return true;
    }
}

/// <summary>
/// Links a user message to the earlier assistant message it replies to. <see cref="Quote"/> is the
/// excerpt the user selected (<see cref="IsSelection"/>), or the opening of the whole message when
/// the reply targets the message itself.
/// </summary>
public sealed class MessageReply
{
    /// <summary>Id of the assistant message being replied to.</summary>
    public Guid MessageId { get; set; }

    /// <summary>The quoted text shown with the reply and sent to the model.</summary>
    public string Quote { get; set; } = "";

    /// <summary>True when <see cref="Quote"/> is a user-selected excerpt rather than the whole message.</summary>
    public bool IsSelection { get; set; }

    /// <summary>Display name of the replied-to message's author (e.g. "Lumi" or an agent name).</summary>
    public string? Author { get; set; }

    public MessageReply Clone() => new()
    {
        MessageId = MessageId,
        Quote = Quote,
        IsSelection = IsSelection,
        Author = Author
    };
}

/// <summary>
/// A comment on an answer or on a page in the chat's browser.
/// </summary>
public sealed class MessageComment
{
    /// <summary>Id of the assistant message the excerpt is from, empty for a browser source.</summary>
    public Guid MessageId { get; set; }

    public BrowserCommentSource? BrowserSource { get; init; }

    /// <summary>The selected excerpt.</summary>
    public string Quote { get; set; } = "";

    /// <summary>What the user wrote about the excerpt; empty when they only point at it.</summary>
    public string Text { get; set; } = "";

    /// <summary>Display name of the excerpt's author (e.g. "Lumi" or an agent name).</summary>
    public string? Author { get; set; }

    public MessageComment Clone() => new()
    {
        MessageId = MessageId,
        BrowserSource = BrowserSource,
        Quote = Quote,
        Text = Text,
        Author = Author
    };
}

/// <summary>A page element or a region in document CSS pixels. Only a region keeps image data.</summary>
public sealed record BrowserCommentSource(
    string TabId, string Url, string Title, string? Selector,
    double X, double Y, double Width, double Height, string? CropBase64)
{
    // Valid only in the original document. The saved message and model retain the selector and page bounds.
    [JsonIgnore] internal BrowserCommentAnchor? Anchor { get; init; }
}

internal sealed record BrowserCommentAnchor(string Id, double X, double Y);

/// <summary>
/// Another chat brought into a message as context. <see cref="Title"/> is the title when it was
/// referenced, so the message still reads sensibly after the chat is renamed or deleted.
/// </summary>
public sealed class ChatReference
{
    public Guid ChatId { get; set; }
    public string Title { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InlineText { get; set; }

    internal bool IsInPrompt(string prompt) => InlineText is null || prompt.Contains(InlineText, StringComparison.Ordinal);

    public ChatReference Clone() => new() { ChatId = ChatId, Title = Title, InlineText = InlineText };
}

/// <summary>The immutable selection submitted by a user action, with independent reply lifecycle state.</summary>
public sealed class InteractionReceipt : INotifyPropertyChanged
{
    public Guid SourceMessageId { get; set; }
    public string BlockId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Action { get; init; } = "";
    private string _status = "Submitted";
    private string? _error;

    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        }
    }

    public string? Error
    {
        get => _error;
        set
        {
            if (_error == value) return;
            _error = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Error)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public InteractionReceipt Clone() => new()
    {
        SourceMessageId = SourceMessageId, BlockId = BlockId,
        Title = Title, Summary = Summary, Detail = Detail,
        Action = Action, Status = Status, Error = Error
    };
}

public class SkillReference
{
    public string Name { get; set; } = "";
    public string Glyph { get; set; } = "\u26A1";
    public string Description { get; set; } = "";

    /// <summary>
    /// Full skill markdown as delivered by the SDK's <c>skill.invoked</c> event. Persisted on the
    /// chip so the preview renders directly, without re-scanning the filesystem — which is the only
    /// way builtin/plugin/remote skills (that have no reachable SKILL.md on this machine) resolve.
    /// </summary>
    public string? Content { get; set; }
}

public static class ModelContextWindowTiers
{
    public const string Default = "default";
    public const string LongContext = "long_context";
}

/// <summary>
/// How a <see cref="ByokEndpoint"/> resolves its API key at runtime.
/// </summary>
public enum ByokApiKeyMode
{
    /// <summary>No key is sent (e.g. local Ollama or public endpoints).</summary>
    None = 0,
    /// <summary>Read the key from a process environment variable.</summary>
    EnvVar = 1,
    /// <summary>Use a plaintext key stored in data.json. Insecure — UI must warn.</summary>
    Stored = 2,
    /// <summary>
    /// Store the key in the OS credential store (Credential Manager, Keychain, or Secret Service). Nothing
    /// sensitive reaches <c>data.json</c>. Default mode on platforms that support it; the
    /// UI hides this option where <c>ISecureKeyStore.IsSupported</c> is false.
    /// </summary>
    CredentialStore = 3,
}

/// <summary>
/// The account an OAuth-connected endpoint signed in with. Identifies the account and the client
/// it authorized; never holds a token (those stay in the OS credential store).
/// </summary>
public sealed class ByokAccount
{
    /// <summary>The OAuth client issued to Lumi for this account, reused when signing in again.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>The account's stable identifier from its validated ID token.</summary>
    public string Subject { get; set; } = "";

    public string? Email { get; set; }

    public ByokAccount Clone() => new() { ClientId = ClientId, Subject = Subject, Email = Email };
}

public sealed record FoundryIdentity(string TenantId, string UserId, string? ClientId = null, string? BrowserAccount = null);

/// <summary>An agent the user connected that speaks the Agent Client Protocol, such as Claude Code or Antigravity.</summary>
/// <param name="Id">Names it in the chats that run on it, so it never changes.</param>
/// <param name="Command">What starts it: a file, or the name of a program on the PATH.</param>
/// <param name="Version">The version Lumi downloaded; null for one the user has installed.</param>
public sealed record AgentConnection(
    string Id, string Name, string Command, IReadOnlyList<string> Arguments, string? Version = null, IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>
/// BYOK endpoint: a reusable connection configuration (URL, provider type, auth) shared by one
/// or more <see cref="ByokModel"/> entries. The <see cref="Id"/> is the stable identity that
/// persists across renames — do not regenerate it on edit. Implements
/// <see cref="INotifyPropertyChanged"/> so the Settings UI can react to field edits live
/// (e.g. showing/hiding the API-key field when <see cref="ApiKeyMode"/> changes).
/// </summary>
public sealed class ByokEndpoint : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N");
    private string _name = "";
    private string _providerType = "";
    private string _baseUrl = "";
    private string _wireApi = "";
    private string? _azureApiVersion;
    private bool _isEnabled = true;
    private ByokApiKeyMode _apiKeyMode = ByokApiKeyMode.CredentialStore;
    private string? _apiKeyEnvVar;
    private string? _apiKey;
    private Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    public string Id
    {
        get => _id;
        set { if (_id != value) { _id = value; OnPropertyChanged(nameof(Id)); } }
    }

    public string? ConnectionProviderId { get; set; }
    public DateTimeOffset? CredentialExpiresAt { get; set; }

    /// <summary>The account an OAuth sign-in connected (ChatGPT). Null for key-based endpoints.</summary>
    public ByokAccount? Account { get; set; }
    public FoundryIdentity? FoundryIdentity { get; set; }

    public string Name
    {
        get => _name;
        set { var v = value ?? ""; if (_name != v) { _name = v; OnPropertyChanged(nameof(Name)); } }
    }

    /// <summary>"openai" | "azure" | "anthropic" — normalized to lower-case.</summary>
    public string ProviderType
    {
        get => _providerType;
        set { var v = value ?? ""; if (_providerType != v) { _providerType = v; OnPropertyChanged(nameof(ProviderType)); } }
    }

    public string BaseUrl
    {
        get => _baseUrl;
        set { var v = value ?? ""; if (_baseUrl != v) { _baseUrl = v; OnPropertyChanged(nameof(BaseUrl)); } }
    }

    /// <summary>"completions" | "responses" — request format for openai/azure providers. Anthropic omits it.</summary>
    public string WireApi
    {
        get => _wireApi;
        set { var v = value ?? ""; if (_wireApi != v) { _wireApi = v; OnPropertyChanged(nameof(WireApi)); } }
    }

    /// <summary>Required when <see cref="ProviderType"/> == "azure".</summary>
    public string? AzureApiVersion
    {
        get => _azureApiVersion;
        set { if (_azureApiVersion != value) { _azureApiVersion = value; OnPropertyChanged(nameof(AzureApiVersion)); } }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set { if (_isEnabled != value) { _isEnabled = value; OnPropertyChanged(nameof(IsEnabled)); } }
    }

    public ByokApiKeyMode ApiKeyMode
    {
        get => _apiKeyMode;
        set { if (_apiKeyMode != value) { _apiKeyMode = value; OnPropertyChanged(nameof(ApiKeyMode)); } }
    }

    public string? ApiKeyEnvVar
    {
        get => _apiKeyEnvVar;
        set { if (_apiKeyEnvVar != value) { _apiKeyEnvVar = value; OnPropertyChanged(nameof(ApiKeyEnvVar)); } }
    }

    /// <summary>
    /// Stored API key. Plaintext in data.json — INSECURE. Only used when
    /// <see cref="ApiKeyMode"/> == <see cref="ByokApiKeyMode.Stored"/>.
    /// UI must warn the user. Plan DPAPI wrapping for v2.
    /// </summary>
    public string? ApiKey
    {
        get => _apiKey;
        set { if (_apiKey != value) { _apiKey = value; OnPropertyChanged(nameof(ApiKey)); } }
    }

    /// <summary>
    /// Custom HTTP headers to include in every request to this endpoint's API. Use this for
    /// provider-specific extras like <c>api-key</c> on Azure AI Foundry, custom auth schemes,
    /// or tenant routing headers. The <see cref="ApiKey"/> (when set) is sent separately as
    /// <c>Authorization: Bearer</c> by the OpenAI-compatible client — Lumi no longer auto-injects
    /// any provider-specific auth headers.
    /// <para>Header NAMES are case-insensitive (RFC 7230 §3.2); values are sent verbatim.</para>
    /// </summary>
    public Dictionary<string, string> Headers
    {
        get => _headers;
        set
        {
            _headers = value ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // Normalize any pre-existing case-insensitive dictionary to a case-insensitive one so
            // edits and JSON round-trips stay consistent.
            if (!_headers.Comparer.Equals(StringComparer.OrdinalIgnoreCase))
            {
                _headers = new Dictionary<string, string>(_headers, StringComparer.OrdinalIgnoreCase);
            }
            OnPropertyChanged(nameof(Headers));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string propertyName) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>
/// BYOK model entry: a user-selectable model attached to a <see cref="ByokEndpoint"/> via
/// <see cref="EndpointId"/>. The <see cref="Id"/> is the stable identity used in the
/// <c>byok:{Id}</c> picker token — do not regenerate it on edit/rename. Implements
/// <see cref="INotifyPropertyChanged"/> for live UI binding.
/// </summary>
public sealed class ByokModel : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N");
    private string _endpointId = "";
    private string _modelId = "";
    private string _displayName = "";
    private bool _isEnabled = true;
    private bool _supportsReasoningEffort;
    private bool? _supportsVision;
    private bool? _supportsVisionOverride;
    private PromptDetailLevel? _promptDetail;
    private List<string> _supportedReasoningEfforts = [];
    private string? _defaultReasoningEffort;
    private int? _defaultContextWindowTokens;
    private int? _longContextWindowTokens;
    private int? _maxOutputTokens;
    private int? _maxPromptTokens;
    private int? _maxRequestsPerMinute;

    public string Id
    {
        get => _id;
        set { if (_id != value) { _id = value; OnPropertyChanged(nameof(Id)); } }
    }

    public string EndpointId
    {
        get => _endpointId;
        set { var v = value ?? ""; if (_endpointId != v) { _endpointId = v; OnPropertyChanged(nameof(EndpointId)); } }
    }

    /// <summary>Wire model id sent to the provider API (e.g. "gpt-4o", deployment name).</summary>
    public string ModelId
    {
        get => _modelId;
        set { var v = value ?? ""; if (_modelId != v) { _modelId = v; OnPropertyChanged(nameof(ModelId)); } }
    }

    /// <summary>Human-readable name shown in the picker. Independent of <see cref="ModelId"/>.</summary>
    public string DisplayName
    {
        get => _displayName;
        set { var v = value ?? ""; if (_displayName != v) { _displayName = v; OnPropertyChanged(nameof(DisplayName)); } }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set { if (_isEnabled != value) { _isEnabled = value; OnPropertyChanged(nameof(IsEnabled)); } }
    }

    public bool SupportsReasoningEffort
    {
        get => _supportsReasoningEffort;
        set { if (_supportsReasoningEffort != value) { _supportsReasoningEffort = value; OnPropertyChanged(nameof(SupportsReasoningEffort)); } }
    }

    /// <summary>Whether the model accepts image inputs when reported by the provider.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsVision
    {
        get => _supportsVision;
        set { if (!Nullable.Equals(_supportsVision, value)) { _supportsVision = value; OnPropertyChanged(nameof(SupportsVision)); } }
    }

    /// <summary>
    /// The user's own On/Off choice for image inputs, or <c>null</c> to follow <see cref="SupportsVision"/>.
    /// Kept apart from it so a catalog refresh and the user's choice never overwrite each other.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsVisionOverride
    {
        get => _supportsVisionOverride;
        set { if (!Nullable.Equals(_supportsVisionOverride, value)) { _supportsVisionOverride = value; OnPropertyChanged(nameof(SupportsVisionOverride)); } }
    }

    /// <summary>Optional override for prompt detail and on-demand tool schema deferral; null inherits the global default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PromptDetailLevel? PromptDetail
    {
        get => _promptDetail;
        set { if (!Nullable.Equals(_promptDetail, value)) { _promptDetail = value; OnPropertyChanged(nameof(PromptDetail)); } }
    }

    /// <summary>An explicit opt-out from reasoning controls on models with provider defaults.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReasoningEffortDisabled { get; set; }

    public List<string> SupportedReasoningEfforts
    {
        get => _supportedReasoningEfforts;
        set { _supportedReasoningEfforts = value ?? []; OnPropertyChanged(nameof(SupportedReasoningEfforts)); }
    }

    public string? DefaultReasoningEffort
    {
        get => _defaultReasoningEffort;
        set { if (_defaultReasoningEffort != value) { _defaultReasoningEffort = value; OnPropertyChanged(nameof(DefaultReasoningEffort)); } }
    }

    /// <summary>Total context-window capacity for the Default tier, not the prompt/compaction cap.</summary>
    public int? DefaultContextWindowTokens
    {
        get => _defaultContextWindowTokens;
        set { if (!Nullable.Equals(_defaultContextWindowTokens, value)) { _defaultContextWindowTokens = value; OnPropertyChanged(nameof(DefaultContextWindowTokens)); } }
    }

    /// <summary>Total context-window capacity for the Long tier, not the prompt/compaction cap.</summary>
    public int? LongContextWindowTokens
    {
        get => _longContextWindowTokens;
        set { if (!Nullable.Equals(_longContextWindowTokens, value)) { _longContextWindowTokens = value; OnPropertyChanged(nameof(LongContextWindowTokens)); } }
    }

    /// <summary>
    /// Maximum number of output (completion) tokens the provider may generate per turn.
    /// <c>null</c> (the default) means "inherit the provider/SDK default" — Lumi does not
    /// set <c>ProviderModelConfig.MaxOutputTokens</c> at all, so existing behavior is preserved
    /// for users who never configure this field. The limit is supplied as named-provider model
    /// metadata to Microsoft Copilot SDK 2.x.
    /// </summary>
    public int? MaxOutputTokens
    {
        get => _maxOutputTokens;
        set { if (!Nullable.Equals(_maxOutputTokens, value)) { _maxOutputTokens = value; OnPropertyChanged(nameof(MaxOutputTokens)); } }
    }

    /// <summary>
    /// Maximum number of input (prompt) tokens used as the prompt/input and compaction cap,
    /// distinct from the total context capacity in <c>ModelCapabilities.Limits.MaxContextWindowTokens</c>.
    /// <c>null</c> (the default) means "inherit the provider/SDK default". Applied through
    /// <c>ProviderConfig.MaxPromptTokens</c>.
    /// </summary>
    public int? MaxPromptTokens
    {
        get => _maxPromptTokens;
        set { if (!Nullable.Equals(_maxPromptTokens, value)) { _maxPromptTokens = value; OnPropertyChanged(nameof(MaxPromptTokens)); } }
    }

    /// <summary>
    /// Optional client-side requests-per-minute throttle for this model. <c>null</c> or
    /// <c>0</c> means "no limit" — the rate limiter is a pure passthrough and
    /// <c>session.SendAsync</c> is not wrapped/throttled at all (identical to current
    /// behavior). A positive value activates a sliding-window limiter keyed by
    /// <see cref="Id"/>. This is a per-model local guard, not a shared quota: if several
    /// BYOK models share one endpoint+key, each tracks its own budget.
    /// </summary>
    public int? MaxRequestsPerMinute
    {
        get => _maxRequestsPerMinute;
        set { if (!Nullable.Equals(_maxRequestsPerMinute, value)) { _maxRequestsPerMinute = value; OnPropertyChanged(nameof(MaxRequestsPerMinute)); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string propertyName) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public class SearchSource
{
    public string Title { get; set; } = "";
    public string Snippet { get; set; } = "";
    public string Url { get; set; } = "";
}

public class ChatTag : INotifyPropertyChanged
{
    public const string DefaultColor = Lumi.Converters.ChatTagBrushConverter.DefaultColor;

    internal static IReadOnlyList<string> Palette { get; } =
        [DefaultColor, "#60A5FA", "#35C2A8", "#84CC16", "#F59E0B", "#FB923C", "#FB7185", "#A78BFA"];

    private string _name = "";
    private string _color = DefaultColor;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name
    {
        get => _name;
        set
        {
            var name = value ?? "";
            if (_name == name) return;
            _name = name;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }
    public string Color
    {
        get => _color;
        set
        {
            var color = value ?? DefaultColor;
            if (_color == color) return;
            _color = color;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Color)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public enum ResponseDetailLevel
{
    Concise = 1,
    Balanced = 2,
    Detailed = 3
}

/// <summary>How much optional system prompt detail Lumi includes and whether most Lumi custom tool schemas are deferred on demand.</summary>
public enum PromptDetailLevel
{
    Full = 0,
    Minimal = 1
}

/// <summary>Resolves the effective prompt and tool detail level across agent, model, and global settings.</summary>
public static class PromptDetailPolicy
{
    public static PromptDetailLevel Resolve(
        UserSettings? settings,
        LumiAgent? agent = null,
        ByokModel? byokModel = null,
        bool isCompanion = false)
    {
        if (isCompanion)
            return PromptDetailLevel.Full;

        return agent?.PromptDetail
            ?? byokModel?.PromptDetail
            ?? settings?.PromptDetail
            ?? PromptDetailLevel.Full;
    }
}

/// <summary>How much a chat may do on its own. Each value is a native Copilot permission mode.</summary>
public enum ApprovalMode
{
    /// <summary>Native allow-all: acts without asking. Lumi's default and its behavior before approvals existed.</summary>
    FullAccess = 0,
    /// <summary>Native manual mode: asks before commands, edits, connectors and Lumi's actions.</summary>
    AskFirst = 1,
    /// <summary>Native assisted mode: Copilot's reviewer approves routine requests; the rest ask.</summary>
    AutoReview = 2
}

public enum ApprovalRuleAction
{
    Allow = 0,
    Ask = 1,
    Never = 2
}

/// <summary>What a rule covers. Each kind maps onto a native Copilot permission rule family.</summary>
public enum ApprovalRuleKind
{
    Command = 0,
    EditFiles = 1,
    ReadFiles = 2,
    Connector = 3,
    LumiTool = 4
}

/// <summary>What a stricter chat does with an approval Lumi needs while nobody is there to give it.</summary>
public enum AwayApprovalBehavior
{
    Wait = 0,
    Skip = 1
}

public sealed class ApprovalRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ApprovalRuleAction Action { get; set; }
    public ApprovalRuleKind Kind { get; set; }

    /// <summary>
    /// The command a request starts with, a file path, a connector ("server" or "server/tool"), or a
    /// Lumi tool or tool group. Empty covers every request of the kind.
    /// </summary>
    public string? Target { get; set; }

    /// <summary>True when an approval card remembered it, rather than the user adding it as a rule.</summary>
    public bool Remembered { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>What sandboxed commands may do with a folder.</summary>
public enum SandboxFolderAccess
{
    ReadWrite = 0,
    ReadOnly = 1,
    /// <summary>Not even readable, inside a folder the sandbox otherwise reaches (such as a secrets folder in the project).</summary>
    Blocked = 2
}

/// <summary>A folder the sandbox reaches beyond the project's own folder, or one it blocks.</summary>
public sealed class SandboxFolder
{
    public string Path { get; set; } = "";
    public SandboxFolderAccess Access { get; set; }
}

/// <summary>
/// Settings → Permissions → Sandbox: the sandbox every project follows unless it chooses otherwise, and
/// the folders it reaches in every sandboxed chat. Chats outside projects aren't sandboxed: they run in
/// the user's home folder, which no sandbox would usefully contain.
/// </summary>
public sealed class SandboxSettings
{
    private List<SandboxFolder> _folders = [];

    /// <summary>Projects with a folder sandbox their chats' commands unless they choose otherwise.</summary>
    public bool Enabled { get; set; }
    public bool AllowInternet { get; set; } = true;
    public List<SandboxFolder> Folders { get => _folders; set => _folders = value ?? []; }
}

/// <summary>
/// The OS sandbox a project puts around the commands its chats run: they reach the project's folder
/// and the folders listed here, plus those in <see cref="SandboxSettings"/>, and the internet only when
/// allowed. A null choice follows the user's default.
/// </summary>
public sealed class ProjectSandbox
{
    private List<SandboxFolder> _folders = [];

    public bool? Enabled { get; set; }
    public bool? AllowInternet { get; set; }
    public List<SandboxFolder> Folders { get => _folders; set => _folders = value ?? []; }
}

public enum UnfinishedChatTurn
{
    None,
    Interactive,
    Autopilot
}

public class Chat : INotifyPropertyChanged, IChatRow
{
    private string _title = Loc.Sidebar_NewChat;
    private Guid? _tagId;
    private ChatTag? _tag;
    private bool _isRunning;
    private bool _isSessionActive;
    private bool _isAwaitingInput;
    private bool _isAwaitingApproval;
    private bool _isPaused;
    private bool _isPausePending;
    private string? _copilotSessionId;
    private UnfinishedChatTurn _unfinishedTurn;
    private bool _hasUnreadMessages;
    private bool _replyAwaitsInput;
    private bool _isPinned;
    private bool _isArchived;
    private bool _showProjectBadge;
    private string? _projectBadgeText;
    private Guid? _parentChatId;
    private bool _isLastSubChat;
    private int _subChatCount;
    private bool _isSubChatsFolded;
    private bool _holdsActiveSubChat;
    private ChatListState _collapsedSubChatState;
    private List<string> _activeExternalSkillNames = [];
    private List<string> _followUpSuggestions = [];
    private List<ApprovalRule> _approvalRules = [];
    private List<SandboxFolder> _sandboxFolders = [];

    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// This chat is the user's My Lumi: the one companion conversation, shown as chat bubbles, pinned
    /// above the chat list and never part of a project.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsCompanion { get; set; }

    /// <summary>My Lumi changed runtimes, but the new one hasn't taken its first message yet.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NeedsCompanionHandover { get; set; }

    /// <summary>Standing instructions for this chat, distinct from its first message and its project's instructions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Instructions { get; set; }

    /// <summary>Only the local integration that created this chat can address it through the API.</summary>
    public Guid? LocalApiKeyId { get; set; }

    /// <summary>ACP's working directory for a text-only chat. It grants no project or tool access.</summary>
    public string? LocalApiWorkingDirectory { get; set; }

    /// <summary>The mode for prompts from the owning program, separate from the desktop's next-message draft.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ChatRunOptions LocalApiRunOptions { get; set; }

    public string Title
    {
        get => _title;
        set
        {
            var title = value ?? "";
            if (_title == title) return;
            _title = title;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IChatRow.AccessibilityName)));
        }
    }
    string IChatRow.AccessibilityName => Title;
    public Guid? ProjectId { get; set; }
    public Guid? AgentId { get; set; }
    public Guid? TagId
    {
        get => _tagId;
        set
        {
            if (_tagId == value) return;
            _tagId = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TagId)));
        }
    }
    [JsonIgnore]
    public ChatTag? Tag
    {
        get => _tag;
        set
        {
            if (ReferenceEquals(_tag, value)) return;
            _tag = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tag)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasTag)));
            NotifyTagDetailsChanged();
        }
    }
    [JsonIgnore]
    public bool HasTag => Tag is not null;
    [JsonIgnore]
    public string TagName => Tag?.Name ?? "";
    [JsonIgnore]
    public string TagColor => Tag?.Color ?? ChatTag.DefaultColor;

    internal void NotifyTagDetailsChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TagName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TagColor)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SidebarDetails)));
    }

    // Older chats (and BYOK) belong to Copilot. Never resume an external ID on that runtime.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentRuntimeId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentSessionId { get; set; }

    internal string? RuntimeSessionId
    {
        get => AgentRuntimeId is null ? CopilotSessionId : AgentSessionId;
        set
        {
            if (AgentRuntimeId is null)
                CopilotSessionId = value;
            else
                AgentSessionId = value;
        }
    }

    public string? CopilotSessionId
    {
        get => _copilotSessionId;
        set
        {
            if (_copilotSessionId == value)
                return;
            var replacesSession = _copilotSessionId is not null;
            _copilotSessionId = value;
            if (replacesSession)
                UnfinishedTurn = UnfinishedChatTurn.None;
        }
    }

    /// <summary>A turn started in this Copilot session and has not reached a successful reply boundary.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public UnfinishedChatTurn UnfinishedTurn
    {
        get => _unfinishedTurn;
        set
        {
            if (_unfinishedTurn == value)
                return;
            _unfinishedTurn = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnfinishedTurn)));
        }
    }

    /// <summary>The chat's own approval mode; null follows its project, then the user's default.</summary>
    public ApprovalMode? ApprovalMode { get; set; }

    /// <summary>Approvals remembered for this chat only.</summary>
    public List<ApprovalRule> ApprovalRules { get => _approvalRules; set => _approvalRules = value ?? []; }

    /// <summary>The user turned the project's sandbox off for this chat.</summary>
    public bool SandboxDisabled { get; set; }

    /// <summary>Folders this chat's sandbox may reach beyond the project's, allowed from approval cards.</summary>
    public List<SandboxFolder> SandboxFolders { get => _sandboxFolders; set => _sandboxFolders = value ?? []; }
    public bool PauseNeedsContinuation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PauseContinuesAutopilot { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ChatRunOptions DraftRunOptions { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    /// <summary>
    /// Number of messages last persisted for this chat. Maintained on save/load so that
    /// "does this chat have content" checks keep working even when <see cref="Messages"/>
    /// has been unloaded from memory to reclaim RAM for inactive chats.
    /// </summary>
    public int MessageCount { get; set; }
    /// <summary>Bounded last user/assistant text persisted for list surfaces without loading history.</summary>
    public string? Preview { get; set; }

    [JsonIgnore]
    public List<ChatMessage> Messages { get; set; } = [];

    /// <summary>Unsent follow-ups, oldest first, kept outside the transcript until dispatch.</summary>
    public List<ChatMessage> WaitingSends { get; set; } = [];

    /// <summary>The internal input in the transcript awaiting submission. A team can see it before opening the chat.</summary>
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal Guid? PendingInputId { get; set; }

    internal void NotifyQueueChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WaitingSends)));

    public List<Guid> ActiveSkillIds { get; set; } = [];
    public List<string> ActiveExternalSkillNames
    {
        get => _activeExternalSkillNames;
        set => _activeExternalSkillNames = value ?? [];
    }
    public List<string> ActiveMcpServerNames { get; set; } = [];
    public bool HasExplicitMcpServerSelection { get; set; }

    /// <summary>Deprecated — session mode is no longer used. Kept for backward-compatible deserialization.</summary>
    public string? SessionMode { get; set; }

    /// <summary>Name of an SDK-discovered agent selected for this chat (not a Lumi agent).</summary>
    public string? SdkAgentName { get; set; }

    /// <summary>Git worktree path when this chat operates in worktree mode. Null means local mode.</summary>
    public string? WorktreePath { get; set; }
    /// <summary>Last accepted mobile send receipt, persisted for idempotency across desktop restarts.</summary>
    public string? LastRemoteDeviceId { get; set; }
    public string? LastRemoteRequestId { get; set; }

    /// <summary>A silent retry leaves its error at the tail until a reply arrives, even if stopped first.</summary>
    public Guid? LastRetriedErrorId { get; set; }

    /// <summary>Last model used in this chat. Restored as the selected model when the chat is reopened.</summary>
    public string? LastModelUsed { get; set; }

    /// <summary>Last reasoning effort used in this chat. Restored alongside the selected model when reopened.</summary>
    public string? LastReasoningEffortUsed { get; set; }

    /// <summary>Last context window tier used in this chat. Restored alongside the selected model when reopened.</summary>
    public string? LastContextWindowTierUsed { get; set; }

    /// <summary>Cumulative input tokens consumed across all turns of this chat.</summary>
    public long TotalInputTokens { get; set; }

    /// <summary>Cumulative output tokens consumed across all turns of this chat.</summary>
    public long TotalOutputTokens { get; set; }

    /// <summary>Reported GitHub Copilot model usage, independent of the current context size.</summary>
    public CopilotChatUsage? CopilotCreditUsage { get; set; }

    /// <summary>Latest known context window usage for this chat.</summary>
    public long ContextCurrentTokens { get; set; }

    /// <summary>Whether <see cref="ContextCurrentTokens"/> came from an authoritative session context snapshot.</summary>
    public bool HasExactContextUsage { get; set; }

    /// <summary>Latest known context window token limit for this chat.</summary>
    public long ContextTokenLimit { get; set; }

    /// <summary>Persisted plan content (markdown) so it survives chat switches and app restarts.</summary>
    public string? PlanContent { get; set; }

    /// <summary>Generated follow-up suggestions for the latest completed assistant turn.</summary>
    public List<string> FollowUpSuggestions
    {
        get => _followUpSuggestions;
        set => _followUpSuggestions = value ?? [];
    }

    /// <summary>Assistant message ID that produced <see cref="FollowUpSuggestions"/>.</summary>
    public Guid? FollowUpSuggestionAssistantMessageId { get; set; }

    /// <summary>
    /// The chat this one was copied from, via "Duplicate chat" or a message-level fork. Drives the
    /// breadcrumb chip at the top of the new chat's transcript.
    /// </summary>
    public Guid? ForkedFromChatId { get; set; }

    /// <summary>
    /// Title of <see cref="ForkedFromChatId"/> captured at fork time, so the breadcrumb still
    /// reads sensibly after the parent chat is renamed or deleted.
    /// </summary>
    public string? ForkedFromTitle { get; set; }

    /// <summary>
    /// True when this chat branched from a specific message ("fork"), false when it is a whole-chat
    /// copy ("duplicate"). Only the breadcrumb wording depends on it — the two are otherwise
    /// identical — so chats saved before this existed simply read as duplicates.
    /// </summary>
    public bool ForkedFromMessage { get; set; }

    /// <summary>
    /// The parent chat this sub-chat belongs to, or null for a top-level chat. Nesting is capped
    /// at one level deep (a sub-chat's parent is always top-level).
    /// </summary>
    public Guid? ParentChatId
    {
        get => _parentChatId;
        set
        {
            if (_parentChatId == value) return;
            _parentChatId = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ParentChatId)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSubChat)));
        }
    }

    /// <summary>Runtime-only: true when this chat is nested as a sub-chat under another chat.</summary>
    [JsonIgnore]
    public bool IsSubChat => _parentChatId.HasValue;

    /// <summary>Whether this chat should stay at the top of its project chat list.</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned == value) return;
            _isPinned = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPinned)));
        }
    }

    /// <summary>Whether this chat belongs in the sidebar's archive rather than its active list.</summary>
    public bool IsArchived
    {
        get => _isArchived;
        set
        {
            if (_isArchived == value) return;
            _isArchived = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsArchived)));
        }
    }

    /// <summary>Runtime-only flag indicating this chat is actively generating a response.</summary>
    [JsonIgnore]
    public bool IsRunning
    {
        get => _isRunning;
        set => SetRunning(value, keepLastReply: false);
    }

    internal void SetRunning(bool value, bool keepLastReply)
    {
        if (_isRunning == value) return;
        _isRunning = value;
        if (value && !keepLastReply)
            _replyAwaitsInput = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRunning)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasBackgroundActivity)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowRunningIndicator)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPause)));
        RaiseListStateChanged();
    }

    /// <summary>Runtime-only session activity, including work that outlives the assistant's reply.</summary>
    [JsonIgnore]
    public bool IsSessionActive
    {
        get => _isSessionActive;
        set
        {
            if (_isSessionActive == value) return;
            _isSessionActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSessionActive)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasBackgroundActivity)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPause)));
            RaiseListStateChanged();
        }
    }

    [JsonIgnore]
    public bool HasBackgroundActivity => IsSessionActive && !IsRunning && !IsPaused;

    // Restoring a pause also gives it a fresh identity: a request from before the restart is stale.
    [JsonIgnore]
    internal Guid? PauseId { get; private set; }

    /// <summary>User intent to hold the next safe session step, retained across app restarts.</summary>
    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (_isPaused == value) return;
            _isPaused = value;
            PauseId = value ? Guid.NewGuid() : null;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPaused)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasBackgroundActivity)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowRunningIndicator)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPause)));
            RaiseListStateChanged();
        }
    }

    [JsonIgnore]
    public bool IsPausePending
    {
        get => _isPausePending;
        set
        {
            if (_isPausePending == value) return;
            _isPausePending = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPausePending)));
        }
    }

    [JsonIgnore]
    public bool ShowRunningIndicator => IsRunning && !IsPaused;

    internal bool? RuntimeCanPause
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPause)));
        }
    }

    [JsonIgnore]
    public bool CanPause => (RuntimeCanPause ?? AgentRuntimeId is null) && (IsRunning || IsSessionActive) && !IsPaused;

    /// <summary>Runtime-only: the assistant is blocked on a question it asked the user.</summary>
    [JsonIgnore]
    public bool IsAwaitingInput
    {
        get => _isAwaitingInput;
        set
        {
            if (_isAwaitingInput == value) return;
            _isAwaitingInput = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAwaitingInput)));
            RaiseListStateChanged();
        }
    }

    /// <summary>Runtime-only: an action waits for the user's approval.</summary>
    [JsonIgnore]
    public bool IsAwaitingApproval
    {
        get => _isAwaitingApproval;
        set
        {
            if (_isAwaitingApproval == value) return;
            _isAwaitingApproval = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAwaitingApproval)));
            RaiseListStateChanged();
        }
    }

    /// <summary>
    /// Runtime-only: the latest finished reply ends with a form or a pick (a <c>form</c> or
    /// <c>results</c> block) the user has not answered. A quiet update doesn't replace that reply.
    /// </summary>
    [JsonIgnore]
    public bool ReplyAwaitsInput
    {
        get => _replyAwaitsInput;
        set
        {
            if (_replyAwaitsInput == value) return;
            _replyAwaitsInput = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReplyAwaitsInput)));
            RaiseListStateChanged();
        }
    }

    /// <summary>The one state the sidebar shows for this chat; see <see cref="ChatListState"/>.</summary>
    [JsonIgnore]
    public ChatListState ListState => ChatStates.Of(
        needsYouNow: IsAwaitingInput || IsAwaitingApproval, IsPaused, IsRunning, HasUnreadMessages, ReplyAwaitsInput, IsSessionActive);

    private void RaiseListStateChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ListState)));

    /// <summary>Runtime-only flag for an unseen reply or a chat manually marked as unread.</summary>
    [JsonIgnore]
    public bool HasUnreadMessages
    {
        get => _hasUnreadMessages;
        set => SetUnreadState(value, value ? MobileUnreadMark : null);
    }

    /// <summary>A manual mark from either device. A phone must have seen this mark to clear it.</summary>
    [JsonIgnore]
    internal Guid? MobileUnreadMark { get; private set; }

    internal void MarkUnread(bool fromMobile)
    {
        // A new phone request supersedes any read in flight for an earlier mark.
        if (fromMobile || MobileUnreadMark is null)
            SetUnreadState(true, Guid.NewGuid());
    }

    internal void AcknowledgeUnreadReply()
    {
        if (_hasUnreadMessages && MobileUnreadMark is null)
            HasUnreadMessages = false;
    }

    private void SetUnreadState(bool unread, Guid? mobileUnreadMark)
    {
        if (_hasUnreadMessages == unread && MobileUnreadMark == mobileUnreadMark)
            return;

        var changed = _hasUnreadMessages != unread;
        _hasUnreadMessages = unread;
        MobileUnreadMark = mobileUnreadMark;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasUnreadMessages)));
        if (changed)
            RaiseListStateChanged();
    }

    /// <summary>Only show the project below a parent chat when the list spans projects.</summary>
    [JsonIgnore]
    public bool ShowProjectBadge
    {
        get => _showProjectBadge;
        set { if (_showProjectBadge == value) return; _showProjectBadge = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowProjectBadge))); }
    }

    [JsonIgnore]
    public string? ProjectBadgeText
    {
        get => _projectBadgeText;
        set
        {
            if (_projectBadgeText == value) return;
            _projectBadgeText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProjectBadgeText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SidebarDetails)));
        }
    }

    /// <summary>Full row details for screen readers even when compact density hides the second line.</summary>
    [JsonIgnore]
    public string SidebarDetails => ProjectBadgeText is not { } project ? TagName
        : HasTag ? $"{project} · {TagName}" : project;

    /// <summary>Runtime-only: true when this sub-chat is the last visible child under its parent in the sidebar.</summary>
    [JsonIgnore]
    public bool IsLastSubChat
    {
        get => _isLastSubChat;
        set { if (_isLastSubChat == value) return; _isLastSubChat = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLastSubChat))); }
    }

    /// <summary>Runtime-only: number of sub-chats grouped beneath this parent chat in the current sidebar view.</summary>
    [JsonIgnore]
    public int SubChatCount
    {
        get => _subChatCount;
        set
        {
            if (_subChatCount == value) return;
            var hadSubChats = _subChatCount > 0;
            _subChatCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SubChatCount)));
            if (hadSubChats != (_subChatCount > 0))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSubChats)));
                RaiseCollapsedSubChatStateChanged();
            }
        }
    }

    /// <summary>Runtime-only: true when this parent chat has one or more sub-chats.</summary>
    [JsonIgnore]
    public bool HasSubChats => _subChatCount > 0;

    /// <summary>
    /// Runtime-only: the user folded this parent's sub-chats away in the sidebar. Every window reads this one
    /// flag, so folding a family in one window folds it in all of them.
    /// </summary>
    [JsonIgnore]
    public bool IsSubChatsFolded
    {
        get => _isSubChatsFolded;
        set
        {
            if (_isSubChatsFolded == value) return;
            _isSubChatsFolded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSubChatsFolded)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSubChatsExpanded)));
            RaiseCollapsedSubChatStateChanged();
        }
    }

    /// <summary>Runtime-only: this parent's sub-chats show under it in the sidebar.</summary>
    [JsonIgnore]
    public bool IsSubChatsExpanded => !_isSubChatsFolded;

    /// <summary>
    /// Runtime-only: the state a folded parent's pill shows for its sub-chats, the most urgent one that waits
    /// on the user, works or is unread; Idle when none does.
    /// </summary>
    [JsonIgnore]
    public ChatListState CollapsedSubChatState
    {
        get => HasSubChats && !IsSubChatsExpanded ? _collapsedSubChatState : ChatListState.Idle;
        set
        {
            if (_collapsedSubChatState == value) return;
            _collapsedSubChatState = value;
            RaiseCollapsedSubChatStateChanged();
        }
    }

    /// <summary>Runtime-only: the chat open in the main window is one of this parent's sub-chats.</summary>
    [JsonIgnore]
    public bool HoldsActiveSubChat
    {
        get => _holdsActiveSubChat;
        set { if (_holdsActiveSubChat == value) return; _holdsActiveSubChat = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HoldsActiveSubChat))); }
    }

    private void RaiseCollapsedSubChatStateChanged() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CollapsedSubChatState)));

    public event PropertyChangedEventHandler? PropertyChanged;
}

public class Project : INotifyPropertyChanged
{
    private bool _isRunning;
    private int _chatCount;
    private List<string> _additionalContextDirectories = [];
    private List<ApprovalRule> _approvalRules = [];
    private ProjectSandbox _sandbox = new();

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string? WorkingDirectory { get; set; }
    public bool AutoSyncMainBranchDaily { get; set; }
    public bool DefaultNewChatsUseWorktree { get; set; }
    public DateTimeOffset? LastMainBranchSyncAttemptAt { get; set; }
    public DateTimeOffset? LastMainBranchSyncAt { get; set; }
    public string? LastMainBranchSyncError { get; set; }
    public List<string> AdditionalContextDirectories
    {
        get => _additionalContextDirectories;
        set => _additionalContextDirectories = value ?? [];
    }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>The approval mode for the project's chats; null follows the user's default.</summary>
    public ApprovalMode? ApprovalMode { get; set; }

    /// <summary>Approval rules for the project's chats, added here or remembered from approval cards.</summary>
    public List<ApprovalRule> ApprovalRules { get => _approvalRules; set => _approvalRules = value ?? []; }

    /// <summary>Whether the project's chats run their commands in the OS sandbox, and what it lets them reach.</summary>
    public ProjectSandbox Sandbox { get => _sandbox; set => _sandbox = value ?? new(); }

    /// <summary>Runtime-only flag indicating at least one chat in this project is actively generating a response.</summary>
    [JsonIgnore]
    public bool IsRunning
    {
        get => _isRunning;
        set { if (_isRunning == value) return; _isRunning = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRunning))); }
    }

    /// <summary>Runtime-only number of chats in this project, shown next to it in the Projects sidebar.</summary>
    [JsonIgnore]
    public int ChatCount
    {
        get => _chatCount;
        set { if (_chatCount == value) return; _chatCount = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChatCount))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public class Skill
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Content { get; set; } = ""; // Markdown instructions
    public string IconGlyph { get; set; } = "⚡";
    public bool IsBuiltIn { get; set; }
    [JsonIgnore]
    public string DisplayDescription => IsBuiltIn ? Loc.GetBuiltInDescription(Name, Description) : Description;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed record LocalApiKey(Guid Id, string Digest, Guid? ProjectId, string? WorkingDirectory);

public sealed record AcpGrant(Guid Id, string Title, string Executable, string Fingerprint,
    Guid? ProjectId, string? WorkingDirectory);

public class LumiAgent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string SystemPrompt { get; set; } = "";
    public string IconGlyph { get; set; } = "✦";
    public bool IsBuiltIn { get; set; }
    [JsonIgnore]
    public string DisplayDescription => IsBuiltIn ? Loc.GetBuiltInDescription(Name, Description) : Description;
    public bool IsLearningAgent { get; set; }
    public List<Guid> SkillIds { get; set; } = [];
    public List<string> ToolNames { get; set; } = [];
    public bool HasExplicitToolSelection { get; set; }
    [JsonIgnore]
    public bool HasToolRestrictions => HasExplicitToolSelection || ToolNames.Count > 0;
    /// <summary>Optional override for prompt detail and on-demand tool schema deferral; null inherits the model/global default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PromptDetailLevel? PromptDetail { get; set; }
    public List<Guid> McpServerIds { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

public class McpServer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string ServerType { get; set; } = "local"; // "local" or "remote"

    // Local server (stdio) properties
    public string Command { get; set; } = "";
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = [];

    // Remote server (SSE) properties
    public string Url { get; set; } = "";
    public Dictionary<string, string> Headers { get; set; } = [];

    public List<string> Tools { get; set; } = [];
    public int? Timeout { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>The MCP registry name (for example <c>io.github.owner/server</c>) this server was added from in Discover.</summary>
    public string? CatalogId { get; set; }
}

public static class BackgroundJobTriggerTypes
{
    public const string Time = "time";
    public const string Script = "script";
    public const string BrowserScript = "browser_script";
    public const string Source = "source";
    public const string ChatEvent = "chat_event";
}

public static class ChatLifecycleEventTypes
{
    public const string Any = "*";
    public const string TurnStart = "turn_start";
    public const string TurnEnd = "turn_end";
    public const string Idle = "idle";
    public const string Error = "error";
    public const string Aborted = "aborted";

    public static IReadOnlyList<string> Supported { get; } =
        [TurnStart, TurnEnd, Idle, Error, Aborted, Any];

    public static bool TryNormalize(
        IEnumerable<string>? values,
        out List<string> normalized,
        out string error,
        bool defaultToIdle = false,
        bool localizeError = true)
    {
        normalized = [];
        error = "";

        foreach (var value in values ?? [])
        {
            foreach (var token in value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eventType = token.ToLowerInvariant() switch
                {
                    "*" or "all" or "any" => Any,
                    "turn_start" or "turn-start" or "turn_started" or "turn-started" or "start" => TurnStart,
                    "turn_end" or "turn-end" or "turn_ended" or "turn-ended"
                        or "turn_complete" or "turn-complete" or "turn_completed" or "turn-completed" or "end" => TurnEnd,
                    "idle" or "finished" or "chat_finished" or "chat-finished"
                        or "chat_complete" or "chat-complete" or "chat_completed" or "chat-completed" => Idle,
                    "error" or "failed" or "failure" => Error,
                    "abort" or "aborted" or "stopped" => Aborted,
                    _ => null
                };

                if (eventType is null)
                {
                    error = string.Format(localizeError ? Loc.Jobs_UnsupportedChatEvent
                        : Loc.GetEnglish(nameof(Loc.Jobs_UnsupportedChatEvent)), token);
                    normalized = [];
                    return false;
                }

                if (!normalized.Contains(eventType, StringComparer.Ordinal))
                    normalized.Add(eventType);
            }
        }

        if (normalized.Count == 0 && defaultToIdle)
            normalized.Add(Idle);

        return true;
    }

    public static bool Matches(IEnumerable<string>? filters, string eventType)
        => filters?.Any(filter => filter == Any || string.Equals(filter, eventType, StringComparison.Ordinal)) == true;

    public static string Describe(IEnumerable<string>? eventTypes)
    {
        var values = eventTypes?.ToArray() ?? [];
        return values.Length == 0 ? Idle : string.Join(", ", values);
    }
}

public static class BackgroundJobScheduleTypes
{
    public const string Interval = "interval";
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    public const string Monthly = "monthly";
    public const string Once = "once";
    public const string Cron = "cron";
}

public static class BackgroundJobScriptLanguages
{
    public const string PowerShell = "powershell";
    public const string Python = "python";
    public const string Node = "node";
    public const string Command = "command";

    /// <summary>
    /// The default script language for newly created jobs on the current OS. PowerShell on Windows
    /// (unchanged), the platform shell (<see cref="Command"/> → bash/sh) on Linux/macOS, where
    /// <c>pwsh</c> is not guaranteed to be installed and must not be the implicit default.
    /// </summary>
    public static string DefaultForCurrentOs()
        => OperatingSystem.IsWindows() ? PowerShell : Command;
}

public static class BackgroundJobRunStatuses
{
    public const string Idle = "Idle";
    public const string Running = "Running";
    public const string Watching = "Watching";
    public const string Completed = "Completed";
    public const string Skipped = "Skipped";
    public const string Failed = "Failed";
    public const string Waiting = "Waiting";
    public const string AuthRequired = "AuthRequired";
}

/// <summary>
/// How a time or chat-event job's runs without news are delivered. A run with news, or one that fails,
/// always replies; these decide only the runs whose agent reports nothing the user asked to hear about.
/// </summary>
public static class BackgroundJobNoChangeBehaviors
{
    /// <summary>Every run posts its reply, as jobs always did.</summary>
    public const string Reply = "reply";

    /// <summary>A run without news shows as the job's status line in the chat, updated in place.</summary>
    public const string StatusLine = "status_line";

    /// <summary>A run without news leaves the chat untouched; its status shows on the Jobs page.</summary>
    public const string Silent = "silent";

    public static IReadOnlyList<string> All { get; } = [Reply, StatusLine, Silent];

    /// <summary>The setting's value, or reply when it holds anything but one of the three values.</summary>
    public static string Normalize(string? value)
        => TryNormalize(value, out var normalized) ? normalized : Reply;

    /// <summary>Accepts exactly reply, status_line or silent (any case); null or empty is reply.</summary>
    public static bool TryNormalize(string? value, out string normalized)
    {
        var key = (value ?? "").Trim().ToLowerInvariant();
        normalized = key switch
        {
            "" or Reply => Reply,
            StatusLine => StatusLine,
            Silent => Silent,
            _ => ""
        };
        return normalized.Length > 0;
    }

    /// <summary>Only time and chat-event jobs have quiet delivery; a script decides itself when to wake.</summary>
    public static bool SupportsQuietDelivery(string? triggerType)
        => triggerType is null or "" or BackgroundJobTriggerTypes.Time or BackgroundJobTriggerTypes.ChatEvent;
}

/// <summary>Where a quiet-delivery job run stands. It starts pending and is decided once.</summary>
public static class JobRunOutcomes
{
    /// <summary>The run is still checking.</summary>
    public const string Pending = "pending";

    /// <summary>The run ended without news: it shows at most as its job's status line.</summary>
    public const string Quiet = "quiet";

    /// <summary>The run had news, failed, was stopped or needed the user: it shows as any reply.</summary>
    public const string Notified = "notified";
}

/// <summary>What a background turn showed, kept on its first message even after its source is gone.</summary>
public abstract record ChatRunRecord
{
    /// <summary>One of <see cref="JobRunOutcomes"/>.</summary>
    public string Outcome { get; init; } = JobRunOutcomes.Pending;
    public DateTimeOffset? CheckedAt { get; init; }
}

/// <summary>A turn with a folded activity row. Only its user-facing results appear outside the row.</summary>
public sealed record ChatActivity : ChatRunRecord
{
    public required string Kind { get; init; }

    /// <summary>Only waiting inputs with the same kind and non-null group can share a turn.</summary>
    public Guid? GroupKey { get; init; }

    /// <summary>The wake is the first input. The others keep their identities for attribution and recovery.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatMessage[]? AdditionalInputs { get; init; }

    /// <summary>Transcript outlines read only the size of the batch.</summary>
    [JsonIgnore]
    internal int AdditionalInputCount { get => AdditionalInputs?.Length ?? field; init; }
}

/// <summary>The job and its delivery policy at the time it woke the chat.</summary>
public sealed record JobRunRecord : ChatRunRecord
{
    public Guid JobId { get; init; }

    public string Delivery { get; init; } = BackgroundJobNoChangeBehaviors.StatusLine;

    /// <summary>The user-facing status line the run reported, such as "Still pending: 1 of 2 approvals".</summary>
    public string? Status { get; init; }

    [JsonIgnore]
    public bool IsStatusLine => Delivery == BackgroundJobNoChangeBehaviors.StatusLine;
}

public class BackgroundJob : INotifyPropertyChanged
{
    private bool _isRunning;
    private long _configurationVersion;

    [JsonIgnore]
    internal object SyncRoot { get; } = new();

    [JsonIgnore]
    internal long ConfigurationVersion => System.Threading.Interlocked.Read(ref _configurationVersion);

    internal void MarkConfigurationChanged()
        => System.Threading.Interlocked.Increment(ref _configurationVersion);

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ChatId { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string TriggerType { get; set; } = BackgroundJobTriggerTypes.Time;
    public string ScheduleType { get; set; } = BackgroundJobScheduleTypes.Interval;
    public int IntervalMinutes { get; set; } = 1440;
    public string DailyTime { get; set; } = "08:00";
    public string DaysOfWeek { get; set; } = "Mon,Tue,Wed,Thu,Fri";
    public int MonthlyDay { get; set; } = 1;
    public string CronExpression { get; set; } = "";
    public DateTimeOffset? RunAt { get; set; }
    public string ScriptContent { get; set; } = "";
    public string ScriptLanguage { get; set; } = BackgroundJobScriptLanguages.DefaultForCurrentOs();
    public string BrowserUrl { get; set; } = "";
    public string BrowserReadySelector { get; set; } = "";
    public int BrowserTimeoutSeconds { get; set; } = 30;
    /// <summary>What a source job watches.</summary>
    public Services.Sources.SourceWatch? Watch { get; set; }
    public Guid? SourceChatId { get; set; }
    public List<string> ChatEventTypes { get; set; } = [];
    public bool IsEnabled { get; set; } = true;
    public bool IsTemporary { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastRunStartedAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public DateTimeOffset? NextRunAt { get; set; }
    public string LastRunStatus { get; set; } = BackgroundJobRunStatuses.Idle;
    public string LastRunSummary { get; set; } = "";
    public string LastScriptOutput { get; set; } = "";
    public int? LastScriptExitCode { get; set; }
    public int RunCount { get; set; }

    /// <summary>What a run that finds nothing new shows in the chat (<see cref="BackgroundJobNoChangeBehaviors"/>).</summary>
    public string NoChangeBehavior { get; set; } = BackgroundJobNoChangeBehaviors.Reply;

    /// <summary>
    /// What the job's last quiet-delivery run reported as where things stand. Shown on the Jobs page,
    /// and given to the next run to compare against.
    /// </summary>
    public string LastReportedStatus { get; set; } = "";

    /// <summary>When a quiet-delivery run of the job last finished checking.</summary>
    public DateTimeOffset? LastCheckedAt { get; set; }

    /// <summary>When a quiet-delivery run of the job last had news for the user.</summary>
    public DateTimeOffset? LastNotifiedAt { get; set; }

    /// <summary>
    /// Whether the job's runs without news stay quiet: a time or chat-event job whose delivery is not
    /// reply. A script job's script already decides when to wake the chat, so it always replies.
    /// </summary>
    [JsonIgnore]
    public bool HasQuietDelivery
        => BackgroundJobNoChangeBehaviors.SupportsQuietDelivery(TriggerType)
           && BackgroundJobNoChangeBehaviors.Normalize(NoChangeBehavior) != BackgroundJobNoChangeBehaviors.Reply;

    [JsonIgnore]
    public bool IsTimeTriggered => !IsScriptTriggered && !IsChatEventTriggered && !ChecksWebsite;

    [JsonIgnore]
    public bool IsSourceTriggered => TriggerType == BackgroundJobTriggerTypes.Source;

    /// <summary>Whether the job checks a website in Lumi's hidden browser and wakes its chat only for news.</summary>
    [JsonIgnore]
    public bool ChecksWebsite => IsBrowserScriptTriggered || IsSourceTriggered;

    [JsonIgnore]
    public bool IsBrowserScriptTriggered => TriggerType == BackgroundJobTriggerTypes.BrowserScript;

    [JsonIgnore]
    public bool IsScriptTriggered => TriggerType == BackgroundJobTriggerTypes.Script;

    [JsonIgnore]
    public bool IsChatEventTriggered => TriggerType == BackgroundJobTriggerTypes.ChatEvent;

    /// <summary>
    /// When the job runs, in words ("Every day at 09:15"). Describing a job normalizes it, so this
    /// describes a copy and leaves the stored job as it is.
    /// </summary>
    [JsonIgnore]
    public string ScheduleDisplay => Services.BackgroundJobSchedule.Describe(new BackgroundJob
    {
        TriggerType = TriggerType,
        ScheduleType = ScheduleType,
        IntervalMinutes = IntervalMinutes,
        DailyTime = DailyTime,
        DaysOfWeek = DaysOfWeek,
        MonthlyDay = MonthlyDay,
        CronExpression = CronExpression,
        RunAt = RunAt,
        ChatEventTypes = [.. ChatEventTypes]
    });

    [JsonIgnore]
    public string ActivationDisplay => IsEnabled
        ? Loc.Get("Jobs_StateEnabled")
        : Loc.Get("Jobs_StatePaused");

    [JsonIgnore]
    public string ActivationActionAutomationName => Loc.Get(
        IsEnabled ? "Jobs_PauseNamed" : "Jobs_EnableNamed",
        Name);

    [JsonIgnore]
    public string RunNowAutomationName => Loc.Get("Jobs_RunNowNamed", Name);

    [JsonIgnore]
    public string DeleteAutomationName => Loc.Get("Jobs_DeleteNamed", Name);

    [JsonIgnore]
    public string LifecycleDisplay
    {
        get
        {
            if (IsRunning)
            {
                return LastRunStatus switch
                {
                    BackgroundJobRunStatuses.Watching => Loc.Get("Jobs_LifecycleWatching"),
                    BackgroundJobRunStatuses.Waiting => Loc.Get("Jobs_LifecycleWaiting"),
                    _ => Loc.Get("Jobs_LifecycleRunning")
                };
            }

            return LastRunStatus switch
            {
                BackgroundJobRunStatuses.Running => Loc.Get("Jobs_LifecycleInterrupted"),
                BackgroundJobRunStatuses.Watching => Loc.Get("Jobs_LifecycleInterrupted"),
                BackgroundJobRunStatuses.Waiting => Loc.Get("Jobs_LifecycleInterrupted"),
                BackgroundJobRunStatuses.Completed => Loc.Get("Jobs_LifecycleCompleted"),
                BackgroundJobRunStatuses.Skipped => Loc.Get("Jobs_LifecycleSkipped"),
                BackgroundJobRunStatuses.Failed => Loc.Get("Jobs_LifecycleFailed"),
                BackgroundJobRunStatuses.AuthRequired => Loc.Get("Connector_Issue_NeedsSignIn").TrimEnd('.'),
                _ when RunCount == 0 => Loc.Get("Jobs_LifecycleNotRun"),
                _ => Loc.Get("Jobs_LifecycleIdle")
            };
        }
    }

    [JsonIgnore]
    public string UpcomingRunDisplay
    {
        get
        {
            if (IsRunning)
                return Loc.Get("Jobs_RunInProgress");

            if (!IsEnabled)
                return Loc.Get("Jobs_AutomationPaused");

            if (NextRunAt is { } nextRunAt)
            {
                return Loc.Get(
                    "Jobs_NextRunAt",
                    nextRunAt.ToLocalTime().ToString("g", Loc.Culture));
            }

            return TriggerType switch
            {
                BackgroundJobTriggerTypes.Script => Loc.Get("Jobs_RunWhenStarted"),
                BackgroundJobTriggerTypes.ChatEvent => Loc.Get("Jobs_WaitingForChatEvent"),
                _ => Loc.Get("Jobs_NoUpcomingRun")
            };
        }
    }

    [JsonIgnore]
    public string StatusDisplay => LifecycleDisplay;

    [JsonIgnore]
    public bool IsLifecycleInProgress => IsRunning;

    [JsonIgnore]
    public bool IsLifecycleInterrupted => !IsRunning
        && LastRunStatus is BackgroundJobRunStatuses.Running
            or BackgroundJobRunStatuses.Watching
            or BackgroundJobRunStatuses.Waiting;

    [JsonIgnore]
    public bool IsLifecycleCompleted => !IsRunning
        && LastRunStatus == BackgroundJobRunStatuses.Completed;

    [JsonIgnore]
    public bool IsLifecycleSkipped => !IsRunning
        && LastRunStatus == BackgroundJobRunStatuses.Skipped;

    [JsonIgnore]
    public bool IsLifecycleFinished => IsLifecycleCompleted || IsLifecycleSkipped;

    [JsonIgnore]
    public bool IsLifecycleFailed => !IsRunning
        && (LastRunStatus is BackgroundJobRunStatuses.Failed or BackgroundJobRunStatuses.AuthRequired || IsLifecycleInterrupted);

    [JsonIgnore]
    public bool IsLifecycleNotRun => !IsRunning
        && RunCount == 0
        && LastRunStatus == BackgroundJobRunStatuses.Idle;

    [JsonIgnore]
    public bool IsLifecycleIdle => !IsLifecycleInProgress && !IsLifecycleFinished && !IsLifecycleFailed;

    [JsonIgnore]
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (_isRunning == value)
                return;

            _isRunning = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRunning)));
            NotifyPresentationStateChanged();
        }
    }

    internal void NotifyPresentationStateChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Description)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTimeTriggered)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsScriptTriggered)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBrowserScriptTriggered)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSourceTriggered)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChatEventTriggered)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ScheduleDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActivationDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActivationActionAutomationName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RunNowAutomationName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DeleteAutomationName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LifecycleDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpcomingRunDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLifecycleInProgress)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLifecycleInterrupted)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLifecycleCompleted)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLifecycleSkipped)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLifecycleFinished)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLifecycleFailed)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLifecycleNotRun)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLifecycleIdle)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public class Memory
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Key { get; set; } = "";
    public string Content { get; set; } = "";
    public string Category { get; set; } = "General";
    public string Scope { get; set; } = MemoryScopes.Global;
    public Guid? ProjectId { get; set; }
    public string Status { get; set; } = MemoryStatuses.Active;
    public string? SourceChatId { get; set; }
    public string Source { get; set; } = "chat";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastReviewedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public int? Confidence { get; set; }
    public string? MaintenanceNote { get; set; }
}

public static class MemoryScopes
{
    public const string Global = "global";
    public const string Project = "project";
}

public static class MemoryStatuses
{
    public const string Active = "active";
    public const string Archived = "archived";
}

public static class MemorySources
{
    /// <summary>Written or reviewed by the daily context curator, which checks each memory against the chats
    /// it came from, so the keyword quality gate for per-turn memories does not apply to it.</summary>
    public const string Curator = "curator";

    /// <summary>The source a memory has after the user edits it. One the curator checked stays the curator's, so the
    /// keyword gate for per-turn memories doesn't hide or archive it.</summary>
    public static string AfterUserEdit(string? source) => source == Curator ? Curator : "manual";
}

/// <summary>
/// Where things stand, in Lumi's words: one brief per project and one across all of them (<see cref="ProjectId"/>
/// null). The daily context curator keeps it current from the chats, and every new chat in its scope starts with it.
/// </summary>
public class ContextBrief
{
    public Guid? ProjectId { get; set; }
    public string Content { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>The curator has read this scope's chats up to here; its next run starts from this moment.</summary>
    public DateTimeOffset? CuratedThrough { get; set; }

    /// <summary>The user changed the text after the curator last wrote it; the curator keeps those edits in mind.</summary>
    public bool EditedByUser { get; set; }

    /// <summary>
    /// In a project, up to three of the user's plans from the brief, phrased as requests a new chat can start with
    /// ("Publish 1.0.2"). The launchpad offers them first in the project's For you; the curator keeps them with the brief.
    /// </summary>
    public List<string> Starters { get; set; } = [];
}

/// <summary>
/// How often the user picked one of the launchpad's starters in one place (a project, or outside projects). The
/// launchpad puts the user's habits in For you and the tabs they use first.
/// </summary>
public class StarterUse
{
    /// <summary>The starter's id in the launchpad's catalog.</summary>
    public string Id { get; set; } = "";
    public Guid? ProjectId { get; set; }
    public int Count { get; set; }

    /// <summary>The picks weighted by age as of <see cref="LastUsedAt"/>; each one's weight halves in two weeks.</summary>
    public double Score { get; set; }
    public DateTimeOffset LastUsedAt { get; set; }
}

/// <summary>
/// A starter the user keeps on the new chat (<see cref="AppData.PinnedSetups"/>), or a place they asked it not to
/// suggest (<see cref="AppData.HiddenSetups"/>, which only uses where: the project, agent and checkout).
/// </summary>
public class LaunchpadSetupPin
{
    /// <summary>Which kept starter it is, whatever it starts with: its card and the phone edit it by this.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid? ProjectId { get; set; }
    public Guid? AgentId { get; set; }
    public bool UseWorktree { get; set; }

    /// <summary>The model it starts with, or null for the user's default model, whatever that is when it's used.</summary>
    public string? ModelId { get; set; }

    /// <summary>Its reasoning effort, or null for the model's default.</summary>
    public string? Effort { get; set; }

    /// <summary>What the user named it ("UI dev"); null shows its place's name.</summary>
    public string? Name { get; set; }

    /// <summary>The icon the user gave it (<see cref="ViewModels.LaunchpadPlanner.StarterIcons"/>); null shows its place's badge.</summary>
    public string? Icon { get; set; }
}

/// <summary>
/// Lumi's own uses of AI, as Settings → AI Features lists them. Each runs in a helper session on the model the
/// user chose for it (<see cref="UserSettings.AiFeatureModels"/>), or on <see cref="UserSettings.BackgroundModel"/>.
/// </summary>
public static class AiFeatureIds
{
    public const string ChatTitles = "chat-titles";
    public const string FollowUps = "follow-ups";
    public const string Memories = "memories";
    public const string DailyBriefs = "daily-briefs";
    public const string SideQuestions = "side-questions";
    public const string SharedPrompts = "shared-prompts";
    public const string Welcome = "welcome";

    public static readonly IReadOnlyList<string> All =
        [ChatTitles, FollowUps, Memories, DailyBriefs, SideQuestions, SharedPrompts, Welcome];
}

public sealed record CopilotPrimaryAccount(string Id, string Login, string? Host);

public class UserSettings
{
    private List<ApprovalRule> _approvalRules = [];
    private SandboxSettings _sandbox = new();
    private Dictionary<string, string> _aiFeatureModels = [];
    private List<string>? _personalSkillDirectories;

    // ── General ──
    public string? UserName { get; set; }
    public string? UserSex { get; set; } // "male", "female", or null (prefer not to say)
    public bool IsOnboarded { get; set; }
    /// <summary>Setup suggestions (<c>SetupScenario.Id</c>) the user set up or dismissed; they aren't suggested again.</summary>
    public List<string> HandledSetupSuggestions { get; set; } = [];
    /// <summary>Whether Lumi may check app names at startup for setup suggestions (off when welcome wasn't allowed to).</summary>
    public bool AllowAppSetupSuggestions { get; set; } = true;
    public bool DefaultsSeeded { get; set; }
    public bool CodingLumiSeeded { get; set; }
    public bool CodingLumiBrowserToolsSeeded { get; set; }
    public bool CodeReviewerIndependenceSeeded { get; set; }
    public bool CurrentChatManagementToolSeeded { get; set; }
    public string Language { get; set; } = "en";
    public bool LaunchAtStartup { get; set; }
    public bool StartMinimized { get; set; }
    public bool MinimizeToTray { get; set; }
    public string GlobalHotkey { get; set; } = "";
    public bool NotificationsEnabled { get; set; } = true;

    /// <summary>
    /// Look on the clipboard for something to import when Lumi is activated (Lumi codes and packs) or
    /// the Import sheet opens, and offer a preview. Off by default on macOS, which can warn the user
    /// whenever an app reads the clipboard on its own.
    /// </summary>
    public bool OfferCopiedCapabilities { get; set; } = !OperatingSystem.IsMacOS();
    public string DismissedUpdateBannerToken { get; set; } = "";

    /// <summary>When true, check GitHub pre-releases in addition to stable releases.</summary>
    public bool IncludePrereleases { get; set; }

    /// <summary>
    /// The newest version whose What's new the user has seen (or that was current when they set Lumi up), as
    /// major.minor.patch. Empty in profiles from before What's new, which count from 1.0.
    /// </summary>
    public string LastSeenWhatsNewVersion { get; set; } = "";

    // ── Appearance ──
    public bool IsDarkTheme { get; set; } = true;

    /// <summary>Follow the operating system's light or dark mode; <see cref="IsDarkTheme"/> then mirrors it.</summary>
    public bool FollowSystemTheme { get; set; }

    public const string DefaultAccentColor = "lumi";

    /// <summary>Accent palette id (see <c>AccentPalettes</c>); "lumi" keeps Strata's own indigo.</summary>
    public string AccentColor { get; set; } = DefaultAccentColor;

    public const string WindowMaterialAuto = "auto";
    public const string WindowMaterialMica = "mica";
    public const string WindowMaterialSolid = "solid";

    /// <summary>Window backdrop: "auto" (acrylic, or the platform's blur), "mica" (Windows 11) or "solid".</summary>
    public string WindowMaterial { get; set; } = WindowMaterialAuto;

    public const string PresenceBrightnessSubtle = "subtle";
    public const string PresenceBrightnessBalanced = "balanced";
    public const string PresenceBrightnessVivid = "vivid";

    /// <summary>How bright the ambient presence glows: "subtle", "balanced" or "vivid".</summary>
    public string PresenceBrightness { get; set; } = PresenceBrightnessBalanced;

    public bool IsCompactDensity { get; set; }
    public int UiScalePercent { get; set; } = 100;
    [JsonPropertyName("fontSize")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LegacyFontSize { get; set; }
    public bool ShowAmbientPresence { get; set; } = true;
    public bool AnimatePresenceWhileWorking { get; set; }
    public bool ShowAnimations { get; set; } = true;

    // ── Chat ──
    public bool SendWithEnter { get; set; } = true;
    /// <summary>The language dictation listens for, as a Whisper language code; empty detects it.</summary>
    public string VoiceLanguage { get; set; } = "";
    public bool ShowTimestamps { get; set; } = true;
    public bool ShowToolCalls { get; set; } = true;
    public bool ShowReasoning { get; set; } = true;
    public bool ExpandReasoningWhileStreaming { get; set; } = true;
    public bool AutoGenerateTitles { get; set; } = true;

    public const int DefaultIdleSessionTimeoutMinutes = 60;
    public const int MinIdleSessionTimeoutMinutes = 1;
    public const int MaxIdleSessionTimeoutMinutes = 525_600;

    /// <summary>How long unused chat and suggestion sessions stay warm, in minutes.</summary>
    public int IdleSessionTimeoutMinutes { get; set; } = DefaultIdleSessionTimeoutMinutes;

    public bool EnableProgrammaticToolCalling { get; set; }

    /// <summary>Suggest follow-up prompts after Lumi replies. Each suggestion uses the background model.</summary>
    public bool SuggestFollowUps { get; set; } = true;

    /// <summary>Additional personal skill folders handed to Copilot, without copying their files.</summary>
    public List<string> PersonalSkillDirectories
    {
        get => _personalSkillDirectories ??= Services.Capabilities.PersonalSkillFolders.GetDefaults();
        set => _personalSkillDirectories = value;
    }

    // ── Permissions ──
    /// <summary>
    /// How much chats may do without asking. Full access was Lumi's only behavior before approvals
    /// existed, so it stays the default for new and existing users alike.
    /// </summary>
    public ApprovalMode DefaultApprovalMode { get; set; } = ApprovalMode.FullAccess;

    /// <summary>Approval rules for every chat.</summary>
    public List<ApprovalRule> ApprovalRules { get => _approvalRules; set => _approvalRules = value ?? []; }

    /// <summary>The sandbox projects follow unless they choose otherwise.</summary>
    public SandboxSettings Sandbox { get => _sandbox; set => _sandbox = value ?? new(); }

    public AwayApprovalBehavior AwayApprovalBehavior { get; set; } = AwayApprovalBehavior.Wait;

    public List<LocalApiKey> LocalApiKeys { get; set; } = [];
    public List<AcpGrant> AcpGrants { get; set; } = [];

    /// <summary>
    /// User preference for the companion Workspace panel. null = automatic (shows only on wide
    /// layouts when the chat has artifacts); true = always open; false = always closed. Set by the
    /// header toggle and persisted app-wide.
    /// </summary>
    public bool? WorkspacePanelOpen { get; set; }

    // ── AI & Models ──
    public string PreferredModel { get; set; } = "";

    // Keep the original Copilot account for unqualified model choices after another sign-in.
    public CopilotPrimaryAccount? CopilotPrimaryAccount { get; set; }

    public const string AutomaticBackgroundModel = "auto";

    /// <summary>Model for Lumi's internal AI helpers, independent of chat and agent model choices.</summary>
    public string BackgroundModel { get; set; } = AutomaticBackgroundModel;

    /// <summary>
    /// Models chosen for single AI features, by <see cref="AiFeatureIds"/> id. A feature without an entry runs on
    /// <see cref="BackgroundModel"/>.
    /// </summary>
    public Dictionary<string, string> AiFeatureModels { get => _aiFeatureModels; set => _aiFeatureModels = value ?? []; }

    /// <summary>The model chosen for <paramref name="feature"/>, or null when it follows <see cref="BackgroundModel"/>.</summary>
    public string? GetAiFeatureModel(string? feature)
        => feature is not null && AiFeatureModels.TryGetValue(feature, out var model) && !string.IsNullOrWhiteSpace(model)
            ? model.Trim()
            : null;

    /// <summary>
    /// Model ids the user pinned in the composer's model picker, in pin order. Pinned models are
    /// listed first in the picker. Ids that are no longer in the catalog are simply not rendered, so
    /// a retired favorite never has to be cleaned up.
    /// </summary>
    public List<string> FavoriteModelIds { get; set; } = [];
    public string ReasoningEffort { get; set; } = ""; // CLI-defined value, e.g. low, medium, high, xhigh, max
    public ResponseDetailLevel ResponseDetail { get; set; } = ResponseDetailLevel.Balanced;
    public PromptDetailLevel PromptDetail { get; set; } = PromptDetailLevel.Full;
    public string ContextWindowTier { get; set; } = ModelContextWindowTiers.Default;
    public string GlobalCustomInstructions { get; set; } = "";

    // ── Agents that chats run on with an account of their own ──
    public List<AgentConnection> Agents { get; set; } = [];

    /// <summary>
    /// The agent's model new chats start on, or null for the account model <see cref="PreferredModel"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultAgentModel { get; set; }

    /// <summary>The model a new chat starts on.</summary>
    [JsonIgnore]
    public string NewChatModel => DefaultAgentModel ?? PreferredModel;

    /// <summary>The model My Lumi talks on: the default one until another is chosen for it.</summary>
    [JsonIgnore]
    public string MyLumiModel => string.IsNullOrWhiteSpace(MyLumi.Model) ? NewChatModel : MyLumi.Model;

    // ── BYOK (Bring Your Own Key) ──
    public List<ByokEndpoint> ByokEndpoints { get; set; } = [];
    public List<ByokModel> ByokModels { get; set; } = [];

    /// <summary>
    /// This computer's stable, opaque identifier for ChatGPT sign-in (<c>ext_agent_host_id</c>),
    /// created before the first sign-in and reused for every later one. Not a credential.
    /// </summary>
    public string? ChatGptHostId { get; set; }

    /// <summary>
    /// When true, Lumi routes all conversation/inference traffic to configured BYOK providers
    /// and blocks inference requests that would otherwise hit GitHub's internal Copilot
    /// endpoints (chat inference, title generation, suggestions, memory agent, background /
    /// orchestration sends). This is the BYOK Only block. A non-BYOK model selected with this
    /// flag on surfaces a clear error instead of silently routing through Copilot.
    /// Privacy guarantee: no conversation or inference content ever leaves your own endpoints.
    /// This guarantee is scoped to inference: GitHub Copilot is still used for sign-in, model
    /// discovery, and quota / entitlement checks, none of which carry conversation content.
    /// Defaults to <c>false</c>. Existing data.json files that don't yet serialize this field
    /// pick up the default on load (System.Text.Json uses the C# initializer when a property
    /// is absent from the JSON).
    /// </summary>
    public bool UseBYOKOnly { get; set; } = false;

    // ── Image generation ──
    /// <summary>Chats can create and edit images when asked (Settings → AI &amp; Models → Image generation).</summary>
    public bool EnableImageGeneration { get; set; } = true;

    /// <summary>
    /// Where chats create images: null picks GitHub Copilot when it can run and else the first account that can
    /// (see <see cref="Services.ImageGeneration.ImageGenerationRouting"/>); <see cref="CopilotImageProvider"/> or a
    /// <see cref="ByokEndpoint.Id"/> picks one.
    /// </summary>
    public string? ImageGenerationProvider { get; set; }

    /// <summary>The image model an account's images use, or null for the newest one it offers.</summary>
    public string? ImageGenerationModel { get; set; }

    /// <summary>GitHub Copilot's visible "Made with AI" mark on the images it creates.</summary>
    public bool ImageGenerationWatermark { get; set; }

    public const string CopilotImageProvider = "copilot";
    // When true, local MCP servers are routed through Lumi's shared proxy so they
    // start once and are reused across chats. When false (default), MCP servers are
    // passed directly to Copilot and initialized per session.
    public bool UseMcpProxy { get; set; }
    public bool UseLazyMcpInitialization { get; set; }

    public const int DefaultMcpToolTimeoutSeconds = 180;
    public const int MinMcpToolTimeoutSeconds = 1;
    public const int MaxMcpToolTimeoutSeconds = 86_400;

    // Applied to session configurations only; explicit server timeouts still take precedence.
    public int McpToolTimeoutSeconds { get; set; } = DefaultMcpToolTimeoutSeconds;

    public const string DefaultMcpRegistryUrl = "https://api.mcp.github.com";

    /// <summary>MCP registries (the official registry API) that Customize → Discover lists servers from.</summary>
    public List<string> McpRegistryUrls { get; set; } = [DefaultMcpRegistryUrl];

    // ── Privacy & Data ──
    public bool EnableMemoryAutoSave { get; set; } = true;
    public bool EnableMemoryAutoMaintenance { get; set; } = true;
    /// <summary>Each morning Lumi reviews the chats since its last run, updates the briefs and tidies memories.</summary>
    public bool EnableDailyBriefs { get; set; } = true;
    public bool AutoSaveChats { get; set; } = true;

    // ── Window ──
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? SidebarWidth { get; set; }
    public bool SidebarCollapsed { get; set; }
    public bool ChatListGroupByStatus { get; set; }
    public bool IsMaximized { get; set; }

    // ── Browser ──
    public bool HasImportedBrowserCookies { get; set; }

    // ── Mobile companion (Lumi on your phone) ──
    /// <summary>
    /// When true Lumi listens on the local network so the Lumi mobile app can drive this
    /// desktop. Off by default; every device must still complete a pairing handshake.
    /// </summary>
    public bool RemoteAccessEnabled { get; set; }

    // Devices ("Hub" in code): Lumi on the user's other computers.
    /// <summary>Empty follows the system device name. This is a label, never an address or pairing identity.</summary>
    public string DeviceName { get; set; } = "";

    [JsonIgnore]
    public string DeviceDisplayName => string.IsNullOrWhiteSpace(DeviceName) ? Program.RemoteDeviceName : DeviceName;

    /// <summary>The user chose a network for Devices, so the title bar offers their other computers.</summary>
    public bool HubEnabled { get; set; }

    /// <summary>The user made this computer available: listed on the network, and open to connection requests.</summary>
    public bool HubDiscoverable { get; set; }

    [JsonIgnore]
    public bool IsDiscoverable => HubEnabled && HubDiscoverable && RemoteAccessEnabled;

    /// <summary>The one network Devices uses, for finding computers and for incoming connections.</summary>
    [JsonIgnore]
    public RemoteNetwork DeviceNetwork => RemoteUseDevTunnel ? RemoteNetwork.DevTunnel
        : RemoteAllowInsecureLan ? RemoteNetwork.LocalNetwork : RemoteNetwork.Tailscale;

    /// <summary>Tells paired devices this is still the same Lumi after a restart or an address change.</summary>
    public Guid RemoteHostId { get; set; }

    /// <summary>The computers this one can switch to.</summary>
    public List<HubComputer> HubComputers { get; set; } = [];

    /// <summary>TCP port for the remote listener. 0 means "use the protocol default".</summary>
    public int RemoteAccessPort { get; set; }

    /// <summary>
    /// Legacy persisted security gate for the user's selected mobile transport. True means the user
    /// explicitly selected Local Wi-Fi; false means only verified Tailscale sockets are accepted.
    /// </summary>
    public bool RemoteAllowInsecureLan { get; set; }

    /// <summary>Use an owner-only Microsoft Dev Tunnel with a loopback-only listener instead of LAN/Tailscale.</summary>
    public bool RemoteUseDevTunnel { get; set; }

    /// <summary>User explicitly opted into Lumi managing a Tailscale Serve HTTPS route for the web app.</summary>
    public bool RemoteTailscaleHttpsEnabled { get; set; }

    /// <summary>
    /// Stable, random Dev Tunnel route for this Lumi profile. Once assigned, the cluster-qualified
    /// ID keeps the web-app URL unchanged while the tunnel itself remains short-lived.
    /// </summary>
    public string RemoteDevTunnelId { get; set; } = "";

    /// <summary>Devices that completed pairing and hold a long-lived token.</summary>
    public List<RemotePairedDevice> RemotePairedDevices { get; set; } = [];

    /// <summary>
    /// This profile's Web Push signing key (P-256, PKCS#8 in base64). Browsers subscribe to its public
    /// half, so it stays the same for as long as the profile does.
    /// </summary>
    public string RemoteWebPushKey { get; set; } = "";

    /// <summary>
    /// Sends replies and questions to paired phones that turned notifications on, while the user is
    /// away from this PC.
    /// </summary>
    public bool PhoneNotificationsEnabled { get; set; } = true;

    /// <summary>Minutes without input after which the user counts as away from this PC.</summary>
    public int PhoneNotificationAwayMinutes { get; set; } = 2;

    // ── My Lumi ──
    /// <summary>The user's companion: off until they meet it, then its name, face and manner.</summary>
    public MyLumiSettings MyLumi { get => _myLumi; set => _myLumi = value ?? new(); }
    private MyLumiSettings _myLumi = new();

    // ── Quota (cached, refreshed periodically) ──
    [JsonIgnore] public double? QuotaRemainingPercentage { get; set; }
    [JsonIgnore] public double? QuotaUsedRequests { get; set; }
    [JsonIgnore] public double? QuotaEntitlementRequests { get; set; }
    [JsonIgnore] public string? QuotaResetDate { get; set; }
}

/// <summary>
/// My Lumi: the user's personal companion, one chat that reads like texting a person. Off until the
/// user meets it. Its conversation is a <see cref="Chat"/> with <see cref="Chat.IsCompanion"/> set.
/// </summary>
public sealed class MyLumiSettings
{
    public const string DefaultName = "Lumi";
    public const string PersonalityWarm = "warm";
    public const string PersonalityPlayful = "playful";
    public const string PersonalityCrisp = "crisp";
    public const string PersonalityProfessional = "professional";
    /// <summary>The avatar is Lumi's own mark, in the accent.</summary>
    public const string AvatarMark = "";

    public bool Enabled { get; set; }

    /// <summary>
    /// Whether <paramref name="chat"/> is My Lumi's while it is turned off: its conversation is kept, but nothing (a
    /// window, a phone, a job, another chat) starts a turn in it until it is turned on again.
    /// </summary>
    public bool IsAsleep(Chat? chat) => !Enabled && chat is { IsCompanion: true };

    /// <summary>The companion's conversation; kept when My Lumi is turned off, so turning it on again continues it.</summary>
    public Guid? ChatId { get; set; }

    public string Name { get; set; } = DefaultName;

    /// <summary>An emoji for the companion's face, or <see cref="AvatarMark"/> for Lumi's mark.</summary>
    public string AvatarGlyph { get; set; } = AvatarMark;

    /// <summary>The colour behind an emoji face, as an id of <c>RemoteCompanionProfile.Colors</c>.</summary>
    public string AvatarColor { get; set; } = "violet";

    /// <summary>A picture for the companion's face; overrides the glyph while the file exists.</summary>
    public string? AvatarImagePath { get; set; }

    /// <summary>How the companion talks: <see cref="PersonalityWarm"/>, playful, crisp or professional.</summary>
    public string Personality { get; set; } = PersonalityWarm;

    /// <summary>The model the companion talks on; empty follows the default chat model.</summary>
    public string? Model { get; set; }

    /// <summary>How hard the companion thinks before it answers. Low keeps it quick, as chatting should be.</summary>
    public string ReasoningEffort { get; set; } = "low";

    /// <summary>The user closed the sidebar's invitation to meet My Lumi before turning it on.</summary>
    public bool InviteDismissed { get; set; }

    /// <summary>The companion's follow-ups that turning it off paused, resumed when it comes back.</summary>
    public List<Guid> PausedJobIds { get; set; } = [];

    /// <summary>When the companion last heard what has been happening across Lumi (see <c>TakeCompanionDigest</c>).</summary>
    public DateTimeOffset? LastDigestAt { get; set; }

    public MyLumiSettings Clone()
    {
        var clone = (MyLumiSettings)MemberwiseClone();
        clone.PausedJobIds = [.. PausedJobIds];
        return clone;
    }
}

/// <summary>An outgoing desktop pairing. Its credential lives in the OS key store.</summary>
public sealed record HubComputer(string HostName, string BaseUrl, string DeviceId, Guid HostId);

/// <summary>A device authorized to use this desktop.</summary>
public class RemotePairedDevice
{
    /// <summary>Another Lumi computer, rather than a phone or browser.</summary>
    public bool IsComputer { get; set; }
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public bool AllowLiveBrowser { get; set; }
    public string Token { get; set; } = "";
    public DateTimeOffset PairedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>Where to push notifications when the device is a browser that turned them on.</summary>
    public RemoteWebPushSubscription? WebPush { get; set; }
}

/// <summary>A browser's Web Push subscription: its push service address and the keys to encrypt for.</summary>
public sealed record RemoteWebPushSubscription
{
    public string Endpoint { get; init; } = "";

    /// <summary>The browser's P-256 public key, base64url.</summary>
    public string P256dh { get; init; } = "";

    /// <summary>The browser's 16-byte authentication secret, base64url.</summary>
    public string Auth { get; init; } = "";
}

public class AppData
{
    public UserSettings Settings { get; set; } = new();
    public List<Chat> Chats { get; set; } = [];
    public List<ChatTag> ChatTags { get; set; } = [];
    public List<Project> Projects { get; set; } = [];
    public List<Skill> Skills { get; set; } = [];
    public List<LumiAgent> Agents { get; set; } = [];
    public List<McpServer> McpServers { get; set; } = [];
    public List<BackgroundJob> BackgroundJobs { get; set; } = [];
    /// <summary>The user's sources, besides the built-in ones, and the accounts connected to any of them.</summary>
    public List<Services.Sources.Source> Sources { get; set; } = [];
    public List<Services.Sources.SourceConnection> SourceConnections { get; set; } = [];
    public List<Memory> Memories { get; set; } = [];
    public List<ContextBrief> Briefs { get; set; } = [];
    public List<StarterUse> StarterUses { get; set; } = [];

    /// <summary>The setups the user keeps on the new chat, first, in the order they pinned them.</summary>
    public List<LaunchpadSetupPin> PinnedSetups { get; set; } = [];

    /// <summary>Places the new chat no longer suggests as one of the user's usual setups.</summary>
    public List<LaunchpadSetupPin> HiddenSetups { get; set; } = [];

    internal ChatTag? FindChatTagByName(string name, Guid? exceptId = null)
        => ChatTags.FirstOrDefault(tag => tag.Id != exceptId
            && string.Equals(tag.Name, name, StringComparison.OrdinalIgnoreCase));
}
