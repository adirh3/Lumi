using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using StrataTheme.Controls;

namespace Lumi.ViewModels;

internal static class TranscriptIds
{
    public static string Create(string prefix) => $"{prefix}:{Guid.NewGuid():N}";
}

// ── Base ─────────────────────────────────────────────

/// <summary>Base class for all items displayed in the chat transcript.</summary>
public abstract partial class TranscriptItem : ObservableObject
{
    private bool _isItemVisible = true;
    private long? _entranceRequestedAt;

    protected TranscriptItem(string stableId)
    {
        StableId = stableId;
    }

    public string StableId { get; }

    internal bool HasPendingEntranceAnimation => _entranceRequestedAt.HasValue;

    internal void RequestEntranceAnimation() => _entranceRequestedAt = Stopwatch.GetTimestamp();

    internal bool TryConsumeEntranceAnimation()
    {
        var requestedAt = _entranceRequestedAt;
        _entranceRequestedAt = null;

        // Background/offscreen arrivals must not replay when their history is opened later.
        return requestedAt is { } timestamp
            && Stopwatch.GetElapsedTime(timestamp) <= TimeSpan.FromSeconds(2);
    }

    /// <summary>
    /// Controls visibility of the host container in the turn layout.
    /// When false, the item takes zero space (no gap from StackPanel spacing).
    /// </summary>
    public bool IsItemVisible
    {
        get => _isItemVisible;
        set
        {
            if (value && !_isItemVisible && HasPendingEntranceAnimation)
                RequestEntranceAnimation();

            SetProperty(ref _isItemVisible, value);
        }
    }
}

// ── User message ─────────────────────────────────────

public partial class UserMessageItem : TranscriptItem, IMessageActionsHost
{
    private readonly ChatMessageViewModel _source;
    private readonly Action<ChatMessage>? _beginEditAction;
    private readonly Action<ChatMessage, bool>? _resendAction;
    private TranscriptMessageActions? _messageActions;

    /// <summary>True while the message is pinned in its chat; it then carries a pin and its menu offers Unpin.</summary>
    [ObservableProperty]
    private bool _isPinned;

    Guid IMessageActionsHost.MessageId => Message.Id;

    /// <summary>The pin on the message: unpins it.</summary>
    [RelayCommand]
    private void Unpin() => _messageActions?.TogglePinCommand.Execute(Message.Id);

    /// <summary>Pins the message, or unpins it when it already is (its menu's Pin / Unpin).</summary>
    public void TogglePin() => _messageActions?.TogglePinCommand.Execute(Message.Id);

    void IMessageActionsHost.AttachMessageActions(TranscriptMessageActions actions)
    {
        _messageActions = actions;
        IsPinned = actions.IsPinned(Message.Id);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContent))]
    private string _content;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimestampToolTip))]
    private string _timestampText;
    [ObservableProperty] private bool _isBeingEdited;
    [ObservableProperty] private bool _isEditEnabled = true;

    public string? Author => _source.Author;
    public string? ExternalSender => Lumi.Remote.Protocol.RemoteUserMessageContent.ExternalSenderLabel(Author, showMobileOrigin: true);
    public string? TimestampToolTip => string.IsNullOrEmpty(TimestampText) ? null : _source.TimestampToolTip;
    public ChatMessage Message => _source.Message;

    /// <summary>The backing message view-model, exposed so the transcript template can bind live
    /// transient state (e.g. steering-delivery status) that updates after the item is created.</summary>
    public ChatMessageViewModel Source => _source;
    public List<FileAttachmentItem> Attachments { get; }
    public List<SkillReference> Skills { get; }
    public List<SkillChipItem> SkillChips { get; }
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasSkills => Skills.Count > 0;
    public List<FileAttachmentItem>? DisplayAttachments => HasAttachments ? Attachments : null;
    public List<SkillChipItem>? DisplaySkills => HasSkills ? SkillChips : null;

    /// <summary>Command invoked when user clicks Edit on the message. Sets EditText to current content.</summary>
    public IRelayCommand BeginEditCommand { get; }

    /// <summary>Command invoked when user confirms an edit. Parameter is the new text string.</summary>
    public ICommand ConfirmEditCommand { get; }

    /// <summary>Command invoked when user clicks Regenerate/Retry on the message.</summary>
    public ICommand ResendCommand { get; }

    /// <summary>Command invoked from the inline "Send now" affordance beside an interruptible in-flight
    /// steering badge — forces the still-pending message through as a fresh turn.</summary>
    public IAsyncRelayCommand SendNowCommand { get; }

    /// <summary>What this message replies to, when it was sent as a reply.</summary>
    public MessageReply? Reply => _source.Message.ReplyTo;
    public bool HasReply => Reply is { Quote.Length: > 0 };
    public string ReplyAuthor => Reply?.Author ?? Loc.Author_Lumi;
    public string ReplyPreview => MessageReplyFormatter.BuildPreview(Reply);

    /// <summary>Non-null only for replies, so the quote block is built only for messages that have one.</summary>
    public UserMessageItem? DisplayReply => HasReply ? this : null;

    /// <summary>Scrolls to the replied-to message and highlights the quoted text.</summary>
    public IRelayCommand OpenReplySourceCommand { get; }

    /// <summary>A message sent with comments alone has no text of its own.</summary>
    public bool HasContent => !string.IsNullOrWhiteSpace(Content);

    /// <summary>The comments this message was sent with; each opens its excerpt.</summary>
    public List<SentCommentItem> Comments { get; }
    internal Action<BrowserCommentSource>? OpenBrowserComment { get; init; }
    public bool HasComments => Comments.Count > 0;
    public List<SentCommentItem>? DisplayComments => HasComments ? Comments : null;

    /// <summary>Other chats this message brought in. Each pill opens its chat.</summary>
    public List<LinkedChatChipItem> ReferencedChats { get; }
    public bool HasReferencedChats => ReferencedChats.Count > 0;
    public List<LinkedChatChipItem>? DisplayReferencedChats => HasReferencedChats ? ReferencedChats : null;

    /// <summary>Strategy options this message was sent with (Autopilot, Parallel, Research).</summary>
    public List<RunOptionChipItem> RunOptions { get; }
    public bool HasRunOptions => RunOptions.Count > 0;
    public List<RunOptionChipItem>? DisplayRunOptions => HasRunOptions ? RunOptions : null;

    public UserMessageItem(
        ChatMessageViewModel source,
        bool showTimestamps,
        List<SkillReference>? filteredSkills = null,
        Action<ChatMessage>? beginEditAction = null,
        Action<ChatMessage, bool>? resendAction = null,
        Action<SkillReference>? openSkillAction = null,
        Func<ChatMessageViewModel, Task>? sendSteeredNowAsync = null,
        Action<MessageReply>? openReplySourceAction = null,
        Action<Guid>? openChatAction = null)
        : base($"message:user:{source.Message.Id}")
    {
        _source = source;
        _beginEditAction = beginEditAction;
        _resendAction = resendAction;
        _content = source.Content;
        _timestampText = showTimestamps ? source.TimestampText : "";
        Attachments = source.Message.Attachments.Select(fp => new FileAttachmentItem(fp)).ToList();
        Skills = filteredSkills ?? source.Message.ActiveSkills.ToList();
        SkillChips = Skills.Select(s => new SkillChipItem(s, () => openSkillAction?.Invoke(s))).ToList();
        ReferencedChats = source.Message.ReferencedChats?
            .Select(reference => new LinkedChatChipItem(
                reference.ChatId,
                reference.Title,
                () => openChatAction?.Invoke(reference.ChatId)))
            .ToList() ?? [];
        RunOptions = RunOptionChipItem.FromOptions(source.Message.RunOptions);

        BeginEditCommand = new RelayCommand(
            () => _beginEditAction?.Invoke(_source.Message),
            () => IsEditEnabled);
        ConfirmEditCommand = new RelayCommand<string>(text => EditAndResend(text ?? Content));
        ResendCommand = new RelayCommand(ResendFromMessage);
        SendNowCommand = new AsyncRelayCommand(
            () => sendSteeredNowAsync?.Invoke(_source) ?? Task.CompletedTask);
        OpenReplySourceCommand = new RelayCommand(() =>
        {
            if (Reply is { } reply)
                openReplySourceAction?.Invoke(reply);
        });
        Comments = source.Message.Comments?
            .Where(static comment => !string.IsNullOrWhiteSpace(comment.Quote))
            .Select(comment => new SentCommentItem(comment, () =>
            {
                if (comment.BrowserSource is { } source)
                    OpenBrowserComment?.Invoke(source);
                else
                    openReplySourceAction?.Invoke(new MessageReply
                    {
                        MessageId = comment.MessageId,
                        Quote = comment.Quote,
                        IsSelection = true,
                        Author = comment.Author
                    });
            }))
            .ToList() ?? [];
    }

    public void ResendFromMessage() => _resendAction?.Invoke(_source.Message, false);

    public void UpdateEditState(Guid? editingMessageId, bool isBusy)
    {
        IsBeingEdited = editingMessageId == Message.Id;
        IsEditEnabled = !isBusy && (editingMessageId is null || IsBeingEdited);
        BeginEditCommand.NotifyCanExecuteChanged();
    }

    public void EditAndResend(string newContent)
    {
        _source.Message.Content = newContent;
        _source.NotifyContentChanged();
        Content = newContent;
        _resendAction?.Invoke(_source.Message, true);
    }
}

// ── Comment sent with a message (clickable; opens its excerpt) ──

/// <summary>A comment a user message was sent with: its excerpt on one line and what the user wrote.</summary>
public partial class SentCommentItem
{
    private readonly Action _openAction;

    public SentCommentItem(MessageComment comment, Action openAction)
    {
        QuotePreview = MessageCommentFormatter.BuildQuotePreview(comment);
        Text = comment.Text;
        _openAction = openAction;
    }

    public string QuotePreview { get; }
    public string Text { get; }
    public bool HasText => Text.Length > 0;

    [RelayCommand]
    private void Open() => _openAction();
}

// ── Skill chip (clickable; opens the skill markdown in the right-side island) ──

/// <summary>
/// A loaded-skill chip shown under a message. Clicking it opens the skill's
/// markdown in the preview island (same surface used for plans).
/// </summary>
public partial class SkillChipItem
{
    private readonly Action? _openAction;

    public string Name { get; }
    public string Description { get; }

    public SkillChipItem(SkillReference skill, Action? openAction)
    {
        Name = skill.Name;
        Description = Loc.GetBuiltInDescription(skill.Name, skill.Description);
        _openAction = openAction;
    }

    [RelayCommand]
    private void Open() => _openAction?.Invoke();
}

// ── Inline "skill loaded" chip (shown mid-turn when a skill is fetched at runtime) ──

/// <summary>
/// A turn-level item that renders a single skill chip inline, at the point in the
/// conversation where the skill was loaded (e.g. via a fetch_skill tool call).
/// </summary>
public sealed class SkillLoadedItem : TranscriptItem
{
    public SkillChipItem Chip { get; }

    public SkillLoadedItem(SkillChipItem chip, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("skill-loaded"))
    {
        Chip = chip;
    }
}

// ── Linked-chat chip (clickable; opens a chat Lumi orchestrated via manage_chats) ──

/// <summary>
/// A chip representing a chat that Lumi created or messaged through the
/// <c>manage_chats</c> orchestration tool. Clicking it opens that chat.
/// Rendered as a first-class transcript pill (like a loaded-skill chip), so the
/// affordance is always visible instead of buried inside the tool-call group.
/// </summary>
public partial class LinkedChatChipItem
{
    private readonly Action? _openAction;

    public Guid ChatId { get; }
    public string Title { get; }

    public LinkedChatChipItem(Guid chatId, string title, Action? openAction)
    {
        ChatId = chatId;
        Title = string.IsNullOrWhiteSpace(title) ? Loc.OpenChat : title;
        _openAction = openAction;
    }

    [RelayCommand]
    private void Open() => _openAction?.Invoke();
}

/// <summary>A Strategy option pill shown on a sent user message (Autopilot, Parallel, Research).</summary>
public sealed record RunOptionChipItem(string Label, string IconKey)
{
    public static List<RunOptionChipItem> FromOptions(ChatRunOptions options)
    {
        if (options == ChatRunOptions.None)
            return [];

        var items = new List<RunOptionChipItem>(2);
        if (options.HasFlag(ChatRunOptions.Autopilot))
            items.Add(new(Loc.Get("Composer_Autopilot"), TranscriptIcons.Bolt));
        if (options.HasFlag(ChatRunOptions.Parallel))
            items.Add(new(Loc.Get("Composer_Parallel"), TranscriptIcons.Branch));
        if (options.HasFlag(ChatRunOptions.Research))
            items.Add(new(Loc.Get("Composer_Research"), TranscriptIcons.Search));
        return items;
    }
}

/// <summary>
/// A duplicated, forked, or sub-chat's link back to the chat it came from, rendered as the leading
/// breadcrumb chip in the transcript. <paramref name="IsSubChat"/> marks a sub-chat nested under
/// its parent; otherwise <paramref name="FromMessage"/> distinguishes a branch taken from one
/// message ("forked from") from a whole-chat copy ("duplicated from").
/// </summary>
public readonly record struct ForkOrigin(Guid ChatId, string? Title, bool FromMessage, bool IsSubChat = false);

/// <summary>
/// A turn-level item that renders a single linked-chat chip inline, at the point
/// where Lumi orchestrated (created/messaged) another chat. Mirrors <see cref="SkillLoadedItem"/>.
/// </summary>
public sealed class LinkedChatItem : TranscriptItem
{
    public LinkedChatChipItem Chip { get; }

    public LinkedChatItem(LinkedChatChipItem chip, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("linked-chat"))
    {
        Chip = chip;
    }
}

// ── Background job wake event ──────────────────────────

/// <summary>What woke the chat, read from how <see cref="BackgroundJobService"/> words its trigger.</summary>
public enum JobWakeKind
{
    Other,
    Scheduled,
    RunManually,
    Script,
    ChatEvent,
}

/// <summary>
/// A background job's wake, the opening of the turn it started: which job, why it ran (its schedule,
/// a wake script's result or another chat's event) in words rather than the trigger text the model
/// reads, and, opened, the job's instructions, the script's output and its run times.
/// </summary>
public sealed partial class JobWakeItem : TranscriptItem
{
    private static readonly Regex ChatEventPattern = new(
        "^Chat event '(?<event>[^'\\r\\n]*)' occurred in source chat \"(?<title>[^\\r\\n]*)\" \\((?<id>[0-9a-fA-F-]{36})\\)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly string[] ScriptOutputHeaders = ["Runner:", "Exit code:", "Started:", "Completed:"];

    private readonly Action<string>? _openJob;
    private readonly Action<Guid>? _openChat;

    [ObservableProperty]
    private bool _isExpanded;

    public JobWakeKind Kind { get; }
    public string JobName { get; }
    public string TimestampText { get; }
    public string Instructions { get; }
    public string WakeSignal { get; }
    public string ExitCode { get; }
    public string StartedText { get; }
    public string CompletedText { get; }
    public string OutputText { get; }

    /// <summary>Why the job ran, in a few words: "Scheduled run", "“Docs” finished".</summary>
    public string ReasonText { get; }

    /// <summary>What a wake script said when it woke the chat; empty for triggers that say nothing of their own.</summary>
    public string BodyText { get; }

    /// <summary>How long a wake script ran before it woke the chat, such as "ran 2m 14s".</summary>
    public string DurationText { get; }

    /// <summary>When the script ran, such as "PowerShell · 09:12:03 – 09:14:17".</summary>
    public string RunText { get; }

    /// <summary>The script's output without the runner, exit code and times shown above it.</summary>
    public string DisplayOutput { get; }

    /// <summary>The chat whose event woke this one, when a chat event did.</summary>
    public Guid? SourceChatId { get; }
    public string SourceChatTitle { get; }

    public bool IsScheduled => Kind is JobWakeKind.Scheduled or JobWakeKind.RunManually;
    public bool IsScript => Kind == JobWakeKind.Script;
    public bool IsChatEvent => Kind == JobWakeKind.ChatEvent;

    /// <summary>
    /// The card is its job's status row (see <see cref="Lumi.Services.JobRunVisibility"/>): it says where
    /// things stand, when the job last checked and how many checks it stands for, instead of opening a reply.
    /// </summary>
    public bool IsStatusLine { get; }

    /// <summary>The status row's run is still checking.</summary>
    public bool IsChecking { get; }
    public bool IsFailed { get; }
    public bool HasTimestamp => TimestampText.Length > 0;
    public bool HasBody => BodyText.Length > 0;
    public bool HasDuration => DurationText.Length > 0;
    public bool HasRunText => RunText.Length > 0;
    public bool HasInstructions => !string.IsNullOrWhiteSpace(Instructions);
    public bool HasOutput => DisplayOutput.Length > 0;
    public bool CanOpenSourceChat => SourceChatId is not null && _openChat is not null;
    public bool CanOpenJob => _openJob is not null;
    public bool HasActions => CanOpenSourceChat || CanOpenJob;

    internal JobWakeItem(
        ChatMessageViewModel source,
        bool showTimestamps,
        Action<string>? openJob = null,
        Action<Guid>? openChat = null,
        Lumi.Services.JobRunRow? statusRow = null)
        : base($"message:job-wake:{source.Message.Id}")
    {
        _openJob = openJob;
        _openChat = openChat;
        var details = Lumi.Remote.Protocol.RemoteJobWake.Parse(
            source.Author,
            source.Content,
            fallbackJobName: Loc.Jobs_WakeFallbackName,
            fallbackWakeSignal: Loc.Jobs_WakeFallbackSignal);
        SearchText = TranscriptSearchText.JobWake(details);
        JobName = details.JobName;
        TimestampText = showTimestamps ? source.TimestampText : "";
        Instructions = details.Instructions;
        WakeSignal = details.WakeSignal;
        ExitCode = details.ExitCode;
        StartedText = details.StartedText;
        CompletedText = details.CompletedText;
        OutputText = details.OutputText;
        SourceChatTitle = "";
        BodyText = "";
        DurationText = "";
        RunText = "";
        DisplayOutput = OutputText.Trim();

        var chatEvent = ChatEventPattern.Match(source.Content ?? "");
        if (ExitCode.Length > 0)
        {
            Kind = JobWakeKind.Script;
            IsFailed = ExitCode != "0";
            ReasonText = IsFailed
                ? Loc.Get(nameof(Loc.JobWake_ScriptFailed), ExitCode)
                : Loc.JobWake_ScriptFinished;
            // A script that wrote nothing, or wrote JSON, is described by its output rather than quoted.
            BodyText = WakeSignal.StartsWith('{') || WakeSignal.StartsWith('[')
                      || WakeSignal.StartsWith("The script did not write output", StringComparison.Ordinal)
                ? ""
                : WakeSignal;
            var started = ParseRunTime(StartedText);
            var completed = ParseRunTime(CompletedText);
            if (started is { } from && completed is { } to && to >= from)
                DurationText = Loc.Get(nameof(Loc.JobWake_RanFor), TranscriptBuilder.FormatWorkDuration(to - from));
            DisplayOutput = WithoutScriptHeaders(OutputText, out var runner);
            // A failed script is best told by its error, unless it wrote a message of its own.
            if (IsFailed
                && FirstLineAfter(DisplayOutput, "stderr:") is { Length: > 0 } error
                && (BodyText.Length == 0 || BodyText == FirstLineAfter(DisplayOutput, "stdout:")))
            {
                BodyText = error;
            }

            // Output written only to stdout needs no stream label.
            if (DisplayOutput.StartsWith("stdout:\n", StringComparison.Ordinal)
                && !DisplayOutput.Contains("\nstderr:", StringComparison.Ordinal))
            {
                DisplayOutput = DisplayOutput["stdout:\n".Length..].Trim();
            }

            RunText = string.Join(" · ", new[]
            {
                runner,
                StartedText.Length > 0 || CompletedText.Length > 0
                    ? $"{FormatRunTime(started, StartedText)} – {FormatRunTime(completed, CompletedText)}".Trim(' ', '–')
                    : "",
            }.Where(static part => part.Length > 0));
        }
        else if (WakeSignal.StartsWith(BackgroundJobService.ScheduledRunContextPrefix, StringComparison.Ordinal))
        {
            Kind = JobWakeKind.Scheduled;
            ReasonText = Loc.JobWake_Scheduled;
        }
        else if (WakeSignal.StartsWith(BackgroundJobService.ManualChatEventRunContextPrefix, StringComparison.Ordinal))
        {
            Kind = JobWakeKind.RunManually;
            ReasonText = Loc.JobWake_RunManually;
        }
        else if (chatEvent.Success)
        {
            Kind = JobWakeKind.ChatEvent;
            SourceChatTitle = chatEvent.Groups["title"].Value.Trim();
            if (Guid.TryParse(chatEvent.Groups["id"].Value, out var sourceChatId))
                SourceChatId = sourceChatId;
            var title = SourceChatTitle.Length > 0 ? SourceChatTitle : Loc.Sidebar_NewChat;
            ReasonText = Loc.Get(chatEvent.Groups["event"].Value switch
            {
                ChatLifecycleEventTypes.Idle => nameof(Loc.JobWake_EventIdle),
                ChatLifecycleEventTypes.TurnStart => nameof(Loc.JobWake_EventTurnStart),
                ChatLifecycleEventTypes.TurnEnd => nameof(Loc.JobWake_EventTurnEnd),
                ChatLifecycleEventTypes.Error => nameof(Loc.JobWake_EventError),
                ChatLifecycleEventTypes.Aborted => nameof(Loc.JobWake_EventAborted),
                _ => nameof(Loc.JobWake_EventOther),
            }, title);
        }
        else
        {
            Kind = JobWakeKind.Other;
            ReasonText = Loc.Jobs_ChatWakeEyebrow;
            BodyText = WakeSignal;
        }

        if (statusRow is { } row)
        {
            IsStatusLine = true;
            IsChecking = row.IsPending;
            IsFailed = false;
            // The row says when it checked; the wake's own time would only repeat it.
            TimestampText = "";
            ReasonText = row.IsPending
                ? Loc.JobWake_StatusLineChecking
                : Loc.Get(nameof(Loc.JobWake_StatusLineChecked), FormatCheckedAt(row.At));
            BodyText = !string.IsNullOrWhiteSpace(row.Status)
                ? row.Status
                : row.IsPending ? "" : Loc.Get(nameof(Loc.JobWake_StatusLineNoStatus));
            DurationText = row.RunCount > 1
                ? Loc.Get(nameof(Loc.JobWake_StatusLineQuietRuns), row.RunCount)
                : "";
            if (BodyText.Length > 0)
                SearchText = string.IsNullOrEmpty(SearchText) ? BodyText : SearchText + "\n" + BodyText;
        }
    }

    private static string FormatCheckedAt(DateTimeOffset checkedAt)
    {
        var local = checkedAt.ToLocalTime();
        return local.Date == DateTimeOffset.Now.Date
            ? local.ToString("t", CultureInfo.CurrentCulture)
            : local.ToString("g", CultureInfo.CurrentCulture);
    }

    public static bool IsJobWakeMessage(ChatMessageViewModel source)
        => source.Role == "user"
           && Lumi.Remote.Protocol.RemoteJobWake.IsJobWake(source.Author, source.Content);

    /// <summary>What in-chat search finds in the wake (see <see cref="TranscriptSearchText"/>).</summary>
    public string SearchText { get; }

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void OpenJob() => _openJob?.Invoke(JobName);

    [RelayCommand]
    private void OpenSourceChat()
    {
        if (SourceChatId is { } chatId)
            _openChat?.Invoke(chatId);
    }

    private static DateTimeOffset? ParseRunTime(string text)
        => DateTimeOffset.TryParseExact(text, "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var value)
            ? value
            : null;

    private static string FormatRunTime(DateTimeOffset? time, string text)
        => time?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? text;

    /// <summary>
    /// The output a wake script printed, without the runner, exit code and times its wake lists first
    /// (<see cref="BackgroundJobService"/>'s script output), which the card already shows.
    /// </summary>
    private static string WithoutScriptHeaders(string output, out string runner)
    {
        runner = "";
        output = output.Replace("\r\n", "\n");
        // A JSON wake without a message of its own carries its output twice; show it once.
        var repeat = output.IndexOf("\nFull script output:", StringComparison.OrdinalIgnoreCase);
        if (repeat >= 0)
            output = output[..repeat];

        var lines = output.Split('\n');
        var start = 0;
        while (start < lines.Length)
        {
            var line = lines[start].Trim();
            var header = ScriptOutputHeaders.FirstOrDefault(prefix => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (header is null)
                break;
            if (header == "Runner:")
                runner = line[header.Length..].Trim();
            start++;
        }

        return string.Join('\n', lines[start..]).Trim();
    }

    /// <summary>The first line written under <paramref name="header"/> ("stdout:", "stderr:") in a script's output.</summary>
    private static string FirstLineAfter(string output, string header)
    {
        var lines = output.Split('\n');
        var at = Array.FindIndex(lines, line => line.Trim() == header);
        return at < 0
            ? ""
            : lines.Skip(at + 1).Select(static line => line.Trim()).FirstOrDefault(static line => line.Length > 0) ?? "";
    }
}

// ── Assistant message ────────────────────────────────

public partial class AssistantMessageItem : TranscriptItem, IMessageActionsHost
{
    private readonly ChatMessageViewModel _source;
    private readonly Action<SkillReference>? _openSkillAction;
    private TranscriptMessageActions? _messageActions;

    /// <summary>True while the message is pinned in its chat; it then carries a pin and its menu offers Unpin.</summary>
    [ObservableProperty]
    private bool _isPinned;

    Guid IMessageActionsHost.MessageId => MessageId;

    /// <summary>The pin on the message: unpins it.</summary>
    [RelayCommand]
    private void Unpin() => _messageActions?.TogglePinCommand.Execute(MessageId);

    /// <summary>Pins the message, or unpins it when it already is (its menu's Pin / Unpin).</summary>
    public void TogglePin() => _messageActions?.TogglePinCommand.Execute(MessageId);

    void IMessageActionsHost.AttachMessageActions(TranscriptMessageActions actions)
    {
        _messageActions = actions;
        IsPinned = actions.IsPinned(MessageId);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReply))]
    [NotifyPropertyChangedFor(nameof(CanComment))]
    [NotifyPropertyChangedFor(nameof(CanSharePrompt))]
    private string _content;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimestampToolTip))]
    private string _timestampText;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSharePrompt))]
    [NotifyPropertyChangedFor(nameof(CanComment))]
    private bool _isStreaming;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderLabel))]
    private string? _modelName;

    /// <summary>True while the composer holds a reply to this message.</summary>
    [ObservableProperty] private bool _isReplySource;

    /// <summary>The excerpts of this message the composer holds comments on, marked in its text; null for none.</summary>
    [ObservableProperty] private IReadOnlyList<StrataTheme.Controls.StrataCommentHighlight>? _commentHighlights;

    /// <summary>
    /// True when this message is a progress update written while working rather than part of the
    /// answer. It never carries the answer's actions. It stays in view while Lumi works, and folds into
    /// the turn's work, where it reads quieter, once the answer arrives or the turn ends; the last word
    /// of a turn that ends without an answer stays in view.
    /// </summary>
    [ObservableProperty] private bool _isProgress;

    /// <summary>Only an answer with text can be quoted; a bubble that just carries files cannot.</summary>
    public bool CanReply => !string.IsNullOrWhiteSpace(Content);

    /// <summary>A finished answer with text can be commented on; one still arriving keeps changing under the selection.</summary>
    public bool CanComment => CanReply && !IsStreaming;
    public bool CanSharePrompt => !IsStreaming && !string.IsNullOrWhiteSpace(Content)
        && _source.Message.ParentToolCallId is null;

    // Extras — populated when streaming ends
    [ObservableProperty] private bool _hasSkills;
    [ObservableProperty] private bool _hasFileAttachments;
    [ObservableProperty] private bool _hasSources;
    [ObservableProperty] private string _sourcesLabel = "";

    /// <summary>The sites the sources came from, at a glance: "rtings.com, lg.com +5".</summary>
    [ObservableProperty] private string? _sourcesDomains;

    partial void OnContentChanged(string value) => IsItemVisible = HasFileAttachments || !string.IsNullOrWhiteSpace(value);

    partial void OnHasSkillsChanged(bool value) => OnPropertyChanged(nameof(DisplaySkills));
    partial void OnHasFileAttachmentsChanged(bool value)
    {
        IsItemVisible = value || !string.IsNullOrWhiteSpace(Content);
        OnPropertyChanged(nameof(DisplayFileAttachments));
    }
    partial void OnHasSourcesChanged(bool value) => OnPropertyChanged(nameof(DisplaySourcesSection));

    public string? Author => _source.Author;
    public string HeaderLabel => string.IsNullOrWhiteSpace(ModelName) ? Loc.Chat_ModelNotRecorded : ModelName;
    public string? TimestampToolTip => string.IsNullOrEmpty(TimestampText) ? null : _source.TimestampToolTip;
    internal Guid MessageId => _source.Message.Id;
    internal DateTimeOffset Timestamp => _source.Message.Timestamp;
    /// <summary>The SDK's verdict on this message; null when it gave none (older history, or a message cut off mid-stream).</summary>
    internal bool? RecordedProgress => _source.Message.IsProgress;
    public IReadOnlyDictionary<string, string>? InteractionStates => _source.Message.InteractionStates;
    internal void RefreshInteractionState() => OnPropertyChanged(nameof(InteractionStates));
    public ObservableCollection<SkillReference> Skills { get; } = [];
    public ObservableCollection<SkillChipItem> SkillChips { get; } = [];
    public ObservableCollection<FileAttachmentItem> FileAttachments { get; } = [];
    public ObservableCollection<SourceItem> Sources { get; } = [];
    public ObservableCollection<SkillChipItem>? DisplaySkills => HasSkills ? SkillChips : null;
    public ObservableCollection<FileAttachmentItem>? DisplayFileAttachments => HasFileAttachments ? FileAttachments : null;
    public AssistantMessageItem? DisplaySourcesSection => HasSources ? this : null;

    public AssistantMessageItem(ChatMessageViewModel source, bool showTimestamps, Action<SkillReference>? openSkillAction = null)
        : base($"message:assistant:{source.Message.Id}")
    {
        _source = source;
        _openSkillAction = openSkillAction;
        _content = source.Content;
        _timestampText = showTimestamps ? source.TimestampText : "";
        _isStreaming = source.IsStreaming;
        _modelName = source.ModelName;
        _isProgress = source.Message.IsProgress == true;

        // Hide the bubble when content is only whitespace (e.g. the SDK sends "\n\n"
        // before tool calls / reasoning). Shows automatically when real content arrives.
        IsItemVisible = !string.IsNullOrWhiteSpace(_content);

        // Only subscribe while content is still changing (streaming).
        // Once streaming ends, content is final — unsubscribe to avoid leaks.
        if (source.IsStreaming)
            source.PropertyChanged += OnSourcePropertyChanged;
    }

    private void OnSourcePropertyChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatMessageViewModel.Content))
        {
            Content = _source.Content;
            // Skip expensive height estimation during streaming — content changes too fast.
            // Height is recalculated once when streaming ends.
        }
        else if (e.PropertyName == nameof(ChatMessageViewModel.IsStreaming) && !_source.IsStreaming)
        {
            IsStreaming = false;
            ModelName = _source.ModelName ?? ModelName;
            RefreshProgress();
            _source.PropertyChanged -= OnSourcePropertyChanged;
        }
    }

    /// <summary>Adopts the recorded role once the SDK has classified the finished message.</summary>
    internal void RefreshProgress()
    {
        if (_source.Message.IsProgress is { } recorded)
            IsProgress = recorded;
    }

    /// <summary>
    /// Populates extras from pending state. Called by the ChatViewModel
    /// when the assistant turn completes (or during transcript rebuild).
    /// </summary>
    public void ApplyExtras(
        List<FileAttachmentItem>? fileChips,
        HashSet<string>? shownSkillNames = null)
    {
        // Skills come from the persisted model. Keep the full list for data (clipboard).
        // Render a chip for each skill not already shown earlier in the transcript — e.g.
        // a skill attached to the user message, or one surfaced inline at its fetch_skill
        // load point. Skills the SDK reports via SkillInvokedEvent (no inline tool call)
        // still surface here at the end of the turn.
        Skills.Clear();
        SkillChips.Clear();
        foreach (var skill in _source.Message.ActiveSkills)
        {
            Skills.Add(skill);
            if (shownSkillNames is null || shownSkillNames.Add(skill.Name))
            {
                var captured = skill;
                SkillChips.Add(new SkillChipItem(captured, () => _openSkillAction?.Invoke(captured)));
            }
        }
        HasSkills = SkillChips.Count > 0;

        // File attachments
        if (fileChips is { Count: > 0 })
            AddFileAttachments(fileChips);

        // Sources come from the persisted model
        RefreshSources();
    }

    internal void AddFileAttachments(IEnumerable<FileAttachmentItem> files)
    {
        foreach (var file in files)
            FileAttachments.Add(file);
        HasFileAttachments = FileAttachments.Count > 0;
    }

    /// <summary>
    /// Re-reads sources from the persisted model and updates the observable sources section in
    /// place. Used when web sources are attached after the turn completes (on session idle) so the
    /// sources can appear without rebuilding — and re-parsing — the whole transcript.
    /// </summary>
    public void RefreshSources()
    {
        Sources.Clear();
        foreach (var src in _source.Message.Sources)
            Sources.Add(new SourceItem(src));
        HasSources = Sources.Count > 0;
        SourcesLabel = Sources.Count == 1 ? Loc.Sources_One : string.Format(Loc.Sources_N, Sources.Count);
        SourcesDomains = SummarizeDomains(Sources.Select(static source => source.Domain));
    }

    /// <summary>The first two distinct sites, and how many more there are.</summary>
    internal static string? SummarizeDomains(IEnumerable<string> domains)
    {
        var distinct = domains.Where(static domain => !string.IsNullOrWhiteSpace(domain))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinct.Count == 0)
            return null;

        var shown = string.Join(", ", distinct.Take(2));
        return distinct.Count > 2 ? $"{shown} +{distinct.Count - 2}" : shown;
    }
}

// ── Error message ────────────────────────────────────

public partial class ErrorMessageItem : TranscriptItem
{
    [ObservableProperty] private string _content;
    [ObservableProperty] private string _timestampText;
    [ObservableProperty] private bool _showRetryButton;

    public string? Author { get; }

    // Observable so a Retry affordance attached AFTER the card has already rendered — e.g. when
    // UpdateStuckChatRetryAffordance heals a reopened, previously-bricked chat — actually notifies
    // the button's Command binding instead of silently leaving it command-less.
    [ObservableProperty] private ICommand? _retryCommand;

    public ErrorMessageItem(ChatMessageViewModel source, bool showTimestamps)
        : base($"message:error:{source.Message.Id}")
    {
        Author = source.Author;
        _content = source.Content;
        _timestampText = showTimestamps ? source.TimestampText : "";
    }

    public ErrorMessageItem(string content, string? author = null)
        : base(TranscriptIds.Create("error"))
    {
        Author = author;
        _content = content;
        _timestampText = "";
    }
}

// ── Reasoning block ──────────────────────────────────

public partial class ReasoningItem : TranscriptItem
{
    private const int SummaryMaxLength = 180;

    [ObservableProperty] private string _content = "";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isExpanded;

    /// <summary>
    /// The reasoning at a glance, for the collapsed row: the line it is writing while it thinks, then the
    /// line it opened with. Hidden while the row is open, where the full text shows.
    /// </summary>
    [ObservableProperty] private string? _summary;

    private readonly List<string> _parts = [];
    private readonly Dictionary<ChatMessageViewModel, int> _streamingSources = [];
    private readonly bool _expandWhileStreaming;
    private bool _openedForStreaming;

    public ReasoningItem(ChatMessageViewModel source, bool expandWhileStreaming)
        : base($"message:reasoning:{source.Message.Id}")
    {
        MessageId = source.Message.Id;
        _expandWhileStreaming = expandWhileStreaming;
        AppendSource(source);
    }

    /// <summary>The first reasoning message the block shows.</summary>
    internal Guid MessageId { get; }
    internal bool IsReaderExpanded => IsExpanded && !_openedForStreaming;

    partial void OnIsActiveChanged(bool value) => RefreshSummary();

    partial void OnIsExpandedChanged(bool value)
    {
        _openedForStreaming = false;
        RefreshSummary();
    }

    public void AppendSource(ChatMessageViewModel source)
    {
        _parts.Add(source.Content);
        if (source.IsStreaming)
        {
            _streamingSources.Add(source, _parts.Count - 1);
            source.PropertyChanged += OnSourcePropertyChanged;
            if (!IsActive && _expandWhileStreaming && !IsExpanded)
            {
                IsExpanded = true;
                _openedForStreaming = true;
            }
            IsActive = true;
        }

        RefreshContent();
    }

    private void OnSourcePropertyChanged(object? s, PropertyChangedEventArgs e)
    {
        if (s is not ChatMessageViewModel source || !_streamingSources.TryGetValue(source, out var index))
            return;

        if (e.PropertyName is nameof(ChatMessageViewModel.Content) or nameof(ChatMessageViewModel.IsStreaming))
        {
            _parts[index] = source.Content;
            RefreshContent();
        }

        if (e.PropertyName == nameof(ChatMessageViewModel.IsStreaming) && !source.IsStreaming)
        {
            source.PropertyChanged -= OnSourcePropertyChanged;
            _streamingSources.Remove(source);
            IsActive = _streamingSources.Count > 0;
            if (!IsActive && _openedForStreaming)
                IsExpanded = false;
        }
    }

    private void RefreshContent()
    {
        Content = string.Join("\n\n", _parts.Where(static part => !string.IsNullOrWhiteSpace(part)));
        RefreshSummary();
    }

    private void RefreshSummary()
        => Summary = IsExpanded ? null : SummarizeReasoning(Content, fromEnd: IsActive);

    /// <summary>
    /// The first (or, while streaming, the last) line with words in it, without its markdown. Reasoning
    /// summaries open each section with a bold heading, which makes a good glance line. Scans only as far as
    /// that line, so a long trace stays cheap to summarize on every streamed token.
    /// </summary>
    internal static string? SummarizeReasoning(string content, bool fromEnd)
    {
        var text = content.AsSpan();
        while (!text.IsEmpty)
        {
            ReadOnlySpan<char> line;
            if (fromEnd)
            {
                var start = text.LastIndexOf('\n');
                line = text[(start + 1)..];
                text = start < 0 ? [] : text[..start];
            }
            else
            {
                var end = text.IndexOf('\n');
                line = end < 0 ? text : text[..end];
                text = end < 0 ? [] : text[(end + 1)..];
            }

            var cleaned = CleanSummaryLine(line);
            if (cleaned.Length > 0)
                return cleaned.Length > SummaryMaxLength ? cleaned[..SummaryMaxLength] : cleaned;
        }

        return null;
    }

    private static string CleanSummaryLine(ReadOnlySpan<char> line)
    {
        line = line.Trim().TrimStart("#>-*+ \t");
        if (line.IsEmpty)
            return "";

        return line.ToString().Replace("**", "", StringComparison.Ordinal)
            .Replace("__", "", StringComparison.Ordinal)
            .Replace("`", "", StringComparison.Ordinal)
            .Trim();
    }

    internal void DetachSources()
    {
        foreach (var source in _streamingSources.Keys)
            source.PropertyChanged -= OnSourcePropertyChanged;
        _streamingSources.Clear();
    }
}

// ── Tool group (collapsible container of tool calls) ─

public partial class ToolGroupItem : TranscriptItem
{
    private bool _hasRunningBackgroundShell;
    private bool _isBackgroundExpanded;

    [ObservableProperty] private string _label;
    [ObservableProperty] private string? _meta;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private double _progressValue = -1;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private IReadOnlyList<ToolActivityPreviewItem> _activityPreview = [];
    [ObservableProperty] private int _additionalActivityCount;

    /// <summary>What the group is doing: its plan while the plan has steps to go, the running step's kind
    /// while it works, then its plan or the kind its steps share, or mixed work. Drawn as the group's line
    /// icon.</summary>
    [ObservableProperty] private string _iconKey = TranscriptIcons.Mixed;

    /// <summary>True when a step in the group failed: its icon turns the danger colour.</summary>
    [ObservableProperty] private bool _hasFailures;

    public ObservableCollection<ToolCallItemBase> ToolCalls { get; } = [];
    // A plan's header represents its steps, not a single tool invocation.
    public bool IsSingleTool => ToolCalls.Count == 1 && ToolCalls[0] is not TodoProgressItem;
    public ToolCallItemBase? SingleTool => IsSingleTool ? ToolCalls[0] : null;
    internal bool HasExpandedContent => IsSingleTool
        ? SingleTool switch
        {
            ToolCallItem tool => tool.IsExpanded,
            TerminalPreviewItem terminal => terminal.IsExpanded && !terminal.IsBackgroundExpanded,
            _ => false,
        }
        : IsExpanded && !_isBackgroundExpanded;
    public bool HasActivityPreview => ActivityPreview.Count > 0;
    public string? AdditionalActivityLabel => AdditionalActivityCount > 0
        ? string.Format(Loc.ToolGroup_MoreRunning, AdditionalActivityCount)
        : null;
    public ChatMessageViewModel? Source { get; set; }

    public ToolGroupItem(string label, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("tool-group"))
    {
        _label = label;
        ToolCalls.CollectionChanged += (_, args) =>
        {
            if (ToolCalls.Count == 2 && args.NewStartingIndex == 1)
            {
                // The singleton's own card was visible before promotion. Keep inspected details
                // open without changing the normal "expand a group with collapsed children" behavior.
                switch (ToolCalls[0])
                {
                    case ToolCallItem { IsExpanded: true } tool:
                        IsExpanded = true;
                        tool.IsExpanded = true;
                        break;
                    case TerminalPreviewItem { IsExpanded: true, IsBackgroundExpanded: false } terminal:
                        IsExpanded = true;
                        _isBackgroundExpanded = false;
                        terminal.IsExpanded = true;
                        break;
                }
            }
            OnPropertyChanged(nameof(IsSingleTool));
            OnPropertyChanged(nameof(SingleTool));
        };
    }

    partial void OnIsExpandedChanged(bool value)
    {
        _isBackgroundExpanded = false;
        if (!value || IsSingleTool)
            return;

        foreach (var toolCall in ToolCalls)
        {
            switch (toolCall)
            {
                case ToolCallItem item:
                    item.IsExpanded = false;
                    break;
                case TerminalPreviewItem terminal:
                    terminal.IsExpanded = false;
                    break;
                case TodoProgressItem todo:
                    todo.IsExpanded = false;
                    break;
            }
        }
    }

    internal void UpdateBackgroundExpansion(bool hasRunningBackgroundShell)
    {
        if (_hasRunningBackgroundShell == hasRunningBackgroundShell)
            return;

        // Only undo the opening we caused; a reader's toggle takes ownership of the card.
        _hasRunningBackgroundShell = hasRunningBackgroundShell;
        if (hasRunningBackgroundShell && !IsExpanded)
        {
            IsExpanded = true;
            _isBackgroundExpanded = true;
        }
        else if (!hasRunningBackgroundShell && _isBackgroundExpanded)
        {
            _isBackgroundExpanded = false;
            IsExpanded = ToolCalls.Any(static call => call is ToolCallItem { IsExpanded: true }
                or TerminalPreviewItem { IsExpanded: true, IsBackgroundExpanded: false }
                or TodoProgressItem { IsExpanded: true });
        }
    }

    partial void OnActivityPreviewChanged(IReadOnlyList<ToolActivityPreviewItem> value)
        => OnPropertyChanged(nameof(HasActivityPreview));

    partial void OnAdditionalActivityCountChanged(int value)
        => OnPropertyChanged(nameof(AdditionalActivityLabel));
}

public sealed record ToolActivityPreviewItem(
    string Label,
    string? Detail,
    string IconKey = TranscriptIcons.Tool,
    IReadOnlyList<PlanStepItem>? Steps = null,
    DateTimeOffset? RunningSince = null)
{
    /// <summary>The detail is a command line, set in the console's typeface.</summary>
    public bool IsCommand => IconKey == TranscriptIcons.Terminal;

    /// <summary>A plan at work, shown as its steps rather than a row.</summary>
    public bool HasSteps => Steps is { Count: > 0 };
}

// ── Single tool (flattened — rendered as StrataThink pill) ─

public partial class SingleToolItem : TranscriptItem
{
    public ToolCallItemBase Inner { get; }
    private readonly ChatMessageViewModel? _source;

    [ObservableProperty] private bool _isExpanded;

    public string Label => Inner switch
    {
        ToolCallItem tc => tc.ToolName,
        TerminalPreviewItem tp => tp.ToolName,
        TodoProgressItem todo => todo.ToolName,
        _ => ""
    };

    public bool IsActive => Inner switch
    {
        ToolCallItem tc => tc.Status == StrataAiToolCallStatus.InProgress,
        TerminalPreviewItem tp => tp.Status == StrataAiToolCallStatus.InProgress,
        TodoProgressItem todo => todo.Status == StrataAiToolCallStatus.InProgress,
        _ => false
    };

    /// <summary>What kind of work this step is, drawn as its line icon.</summary>
    public string IconKey => Inner.IconKey;

    /// <summary>True when the step failed: its icon turns the danger colour.</summary>
    public bool HasError => Inner switch
    {
        ToolCallItem tc => tc.Status == StrataAiToolCallStatus.Failed,
        TerminalPreviewItem tp => tp.Status == StrataAiToolCallStatus.Failed,
        TodoProgressItem todo => todo.Status == StrataAiToolCallStatus.Failed,
        _ => false
    };

    /// <summary>The step's glance line: what it worked on (the file, query or command) and how long it took.</summary>
    public string? Meta
    {
        get
        {
            // A lone plan says how far it got, as its card does.
            if (Inner is TodoProgressItem { Steps.Count: > 0 } plan)
            {
                var done = plan.Steps.Count(static step => step.IsDone);
                var failed = plan.Steps.Count(static step => step.IsFailed);
                return failed > 0
                    ? string.Format(Loc.ToolTodo_MetaWithFailed, done, plan.Steps.Count, failed)
                    : string.Format(Loc.ToolTodo_Meta, done, plan.Steps.Count);
            }

            var detail = Inner switch
            {
                ToolCallItem tc => tc.Detail,
                TerminalPreviewItem tp => FirstLine(tp.Command),
                _ => null
            };
            double ms = Inner switch
            {
                ToolCallItem tc => tc.DurationMs,
                TerminalPreviewItem tp => tp.DurationMs,
                _ => 0
            };
            var duration = ms <= 0 ? null : ms >= 1000
                ? Loc.Get(nameof(Loc.Tool_DurationSeconds), ms / 1000)
                : Loc.Get(nameof(Loc.Tool_DurationMilliseconds), ms);
            var meta = string.IsNullOrWhiteSpace(detail)
                ? duration
                : duration is null ? detail : $"{detail} · {duration}";
            // A command named by its purpose keeps that name when stopped, and the chip has no status
            // of its own to say so (a failed one turns its icon the danger colour).
            if (Inner is TerminalPreviewItem { HasTitle: true, Status: StrataAiToolCallStatus.Stopped })
                meta = meta is null ? Loc.Status_Stopped : $"{Loc.Status_Stopped} · {meta}";
            return meta;
        }
    }

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        var newline = trimmed.IndexOfAny(['\r', '\n']);
        return newline < 0 ? trimmed : trimmed[..newline].TrimEnd() + " …";
    }

    public string? InputParameters => Inner is ToolCallItem tc ? tc.InputParameters : null;

    /// <summary>
    /// What the step reported beyond its glance line, for its opened details. A command's output shows
    /// in its console and a plan shows its steps instead.
    /// </summary>
    public string? ResultText => Inner is ToolCallItem tc ? tc.ResultText : null;

    /// <summary>A lone plan: opened, it lists its steps.</summary>
    public TodoProgressItem? Plan => Inner as TodoProgressItem;
    public bool IsPlan => Inner is TodoProgressItem;

    /// <summary>The step has fields or a result to show when opened (a command and a plan show their own).</summary>
    public bool HasDetails => !IsTerminal && !IsPlan
        && (!string.IsNullOrWhiteSpace(InputParameters) || !string.IsNullOrWhiteSpace(ResultText));

    // Terminal-specific
    public string? TerminalCommand => Inner is TerminalPreviewItem tp ? tp.Command : null;
    public string? TerminalOutput => Inner is TerminalPreviewItem tp && !string.IsNullOrWhiteSpace(tp.Output) ? tp.Output : null;
    public bool IsTerminal => Inner is TerminalPreviewItem;

    /// <summary>The message this flattened tool came from (needed to re-wrap it in a tool group).</summary>
    public ChatMessageViewModel? Source => _source;

    public bool HasDiff => Inner is ToolCallItem { HasDiff: true };

    /// <summary>A lone image step: opened, it shows the images it created.</summary>
    public ImageGenerationToolItem? ImageStep => Inner as ImageGenerationToolItem;
    public ICommand? ShowDiffCommand => Inner is ToolCallItem tc ? tc.ShowDiffCommand : null;
    public ICommand? HeaderCommand => Inner is ToolCallItem tc ? tc.HeaderCommand : null;

    public SingleToolItem(ToolCallItemBase inner)
        : base($"single:{inner.StableId}")
    {
        Inner = inner;
    }

    public SingleToolItem(ToolCallItemBase inner, ChatMessageViewModel? source)
        : this(inner)
    {
        _source = source;
    }

    internal void NotifyTerminalPresentationChanged()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(Meta));
        OnPropertyChanged(nameof(HeaderCommand));
    }
}

// ── Base for items inside a tool group ───────────────

public abstract partial class ToolCallItemBase : ObservableObject
{
    protected ToolCallItemBase(string stableId)
    {
        StableId = stableId;
    }

    public string StableId { get; }

    /// <summary>What kind of work this step is (a <see cref="TranscriptIcons"/> key), drawn as its line icon.</summary>
    public string IconKey { get; init; } = TranscriptIcons.Tool;

    /// <summary>When the underlying tool message was recorded. Used to order a sub-agent's tool
    /// activity against its assistant/reasoning messages in the read-only run transcript.</summary>
    public DateTimeOffset Timestamp { get; set; }
}

// ── Subagent card (standalone turn-level item) ─────────

public partial class SubagentToolCallItem : TranscriptItem
{
    /// <summary>A task longer than this folds to its opening lines on the run page.</summary>
    private const int PromptFoldLength = 320;
    private const int PromptFoldLines = 5;
    private const int PromptPreviewMaxLength = 1200;

    [ObservableProperty] private string _displayName;
    [ObservableProperty] private string? _taskDescription;
    [ObservableProperty] private string? _agentDescription;
    [ObservableProperty] private string? _currentIntent;
    [ObservableProperty] private string? _modeLabel;
    [ObservableProperty] private string? _modelDisplayName;
    [ObservableProperty] private string? _transcriptText;
    [ObservableProperty] private string? _reasoningText;
    [ObservableProperty] private string? _prompt;
    [ObservableProperty] private string? _meta;
    [ObservableProperty] private double _progressValue = -1;
    [ObservableProperty] private StrataAiToolCallStatus _status;
    [ObservableProperty] private double _durationMs;
    [ObservableProperty] private int _accentIndex = 1;
    [ObservableProperty] private DateTimeOffset? _startedAt;
    [ObservableProperty] private string? _latestActivityText;

    /// <summary>Whether the run page shows the whole task rather than its opening lines.</summary>
    [ObservableProperty] private bool _isPromptExpanded;

    /// <summary>Why a failed run failed (the error the SDK reported), shown on its run page.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorText;

    internal TodoProgressItem? TodoItem { get; set; }
    internal string TodoToolStatus { get; set; } = "InProgress";
    internal int TodoTotal { get; set; }
    internal int TodoCompleted { get; set; }
    internal int TodoFailed { get; set; }
    internal int TodoUpdateCount { get; set; }

    /// <summary>Opens this run as a read-only transcript in the split-view island.</summary>
    internal Action<SubagentToolCallItem>? OpenRunAction { get; set; }

    /// <summary>Non-null when this subagent is rendered inside a parallel fan-out group.</summary>
    internal SubagentGroupItem? OwningGroup { get; set; }

    /// <summary>True when this subagent is one of several shown together in a group.</summary>
    public bool IsGrouped => OwningGroup is { IsGrouped: true };

    public ObservableCollection<ToolCallItemBase> Activities { get; } = [];

    /// <summary>The tool call that launched this run, used to gather the messages it produced.</summary>
    internal string? ToolCallId { get; set; }

    /// <summary>
    /// The run's finalized assistant/reasoning log, in the order the agent produced it. Lives on the
    /// tool payload rather than in the chat, so the run island synthesizes messages from it.
    /// </summary>
    internal IReadOnlyList<SubagentRunEntry> RunEntries { get; private set; } = [];

    /// <summary>Raised whenever anything the run island renders changed.</summary>
    internal event Action? RunContentChanged;

    public string Title
        => !string.IsNullOrWhiteSpace(CurrentIntent)
            ? CurrentIntent!
            : !string.IsNullOrWhiteSpace(TaskDescription)
                ? TaskDescription!
                : DisplayName;

    public bool IsActive => Status == StrataAiToolCallStatus.InProgress;
    public bool HasModeLabel => !string.IsNullOrWhiteSpace(ModeLabel);
    public bool HasPrompt => !string.IsNullOrWhiteSpace(Prompt);
    private string? _reportedStatus;
    internal bool IsOutcomeUnsettled => _reportedStatus is "Unknown" or "Idle";
    internal bool IsWaiting => _reportedStatus == "Idle";

    internal void UpdateReportedStatus(string? status)
    {
        if (_reportedStatus == status)
            return;
        _reportedStatus = status;
        OnPropertyChanged(nameof(StatusText));
    }

    public bool HasProgressValue => ProgressValue >= 0;
    public bool IsInProgress => Status == StrataAiToolCallStatus.InProgress;
    public bool IsCompleted => Status == StrataAiToolCallStatus.Completed;
    public bool IsFailed => Status == StrataAiToolCallStatus.Failed;
    public bool HasError => IsFailed && !string.IsNullOrWhiteSpace(ErrorText);
    public string? DurationText => StrataAgentRun.FormatDuration(DurationMs) is { Length: > 0 } text ? text : null;

    /// <summary>
    /// The task with its markdown markers removed, for the run page's folded preview. Bounded, so a
    /// multi-page prompt costs a few lines of plain text until the reader asks for the rest.
    /// </summary>
    public string PromptPreview => _promptPreview ??= BuildPromptPreview(Prompt);

    /// <summary>True when the task is long enough that the run page folds it.</summary>
    public bool IsPromptLong
        => Prompt is { } prompt
           && (prompt.Length > PromptFoldLength || prompt.AsSpan().Count('\n') >= PromptFoldLines);

    /// <summary>
    /// The task rendered as markdown: always for a short task, and for a long one only once it is
    /// expanded, so a folded prompt is never parsed or laid out.
    /// </summary>
    public string? ExpandedPrompt => IsPromptLong && !IsPromptExpanded ? null : Prompt;

    public string PromptToggleLabel => IsPromptExpanded ? Loc.Subagent_ShowLessTask : Loc.Subagent_ShowFullTask;

    /// <summary>How many steps (tool calls) the run has taken so far.</summary>
    public int StepCount => _knownStepCount ?? Activities.Count;

    private int? _knownStepCount;

    /// <summary>
    /// The step count of a run whose <see cref="Activities"/> hold only some of its steps: a run of an
    /// older exchange, listed from its latest step until its page reads the rest. Zero hides the count
    /// while it is unknown; null counts <see cref="Activities"/>.
    /// </summary>
    internal int? KnownStepCount
    {
        get => _knownStepCount;
        set
        {
            if (_knownStepCount == value)
                return;

            _knownStepCount = value;
            OnPropertyChanged(nameof(StepCount));
            OnPropertyChanged(nameof(RunMetaText));
            OnPropertyChanged(nameof(HasRunMeta));
        }
    }

    /// <summary>"53 steps · Started 14:48" under the run page's headline.</summary>
    public string RunMetaText
    {
        get
        {
            var parts = new List<string>(2);
            if (StepCount > 0)
                parts.Add(StepCount == 1
                    ? Loc.Subagent_OneStep
                    : string.Format(Loc.Culture, Loc.Subagent_Steps, StepCount));
            if (StartedAt is { } startedAt)
                parts.Add(string.Format(Loc.Culture, Loc.Subagent_StartedAt, FormatStartedAt(startedAt)));
            return string.Join(" · ", parts);
        }
    }

    public bool HasRunMeta => StepCount > 0 || StartedAt is not null;

    private string? _promptPreview;

    /// <summary>Short status word shown in the card's state pill.</summary>
    public string StatusText => _reportedStatus switch
    {
        "Interrupted" => Loc.Get("Subagent_StatusInterrupted"),
        "Idle" => Loc.Get("Subagent_StatusWaiting"),
        _ => Status switch
        {
            StrataAiToolCallStatus.InProgress => Loc.Subagent_StatusRunning,
            StrataAiToolCallStatus.Failed => Loc.Subagent_StatusFailed,
            StrataAiToolCallStatus.Stopped => Loc.Subagent_StatusStopped,
            _ => Loc.Subagent_StatusDone,
        },
    };

    /// <summary>Single uppercase glyph for the agent avatar (first letter of the agent's role/name).</summary>
    public string Initial
    {
        get
        {
            var source = !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : Title;
            foreach (var ch in source)
                if (char.IsLetterOrDigit(ch))
                    return char.ToUpperInvariant(ch).ToString();
            return "•";
        }
    }

    /// <summary>"Role · Model" line shown under the agent's intent in a group lane.</summary>
    public string AgentSubtitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName) && !string.IsNullOrWhiteSpace(ModelDisplayName))
                return $"{DisplayName} · {ModelDisplayName}";
            return !string.IsNullOrWhiteSpace(ModelDisplayName) ? ModelDisplayName! : DisplayName;
        }
    }

    public SubagentToolCallItem(string displayName, StrataAiToolCallStatus status, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("subagent"))
    {
        _displayName = displayName;
        _status = status;
        _accentIndex = AccentIndexFor(displayName);
        Activities.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(StepCount));
            OnPropertyChanged(nameof(RunMetaText));
            OnPropertyChanged(nameof(HasRunMeta));
        };
    }

    /// <summary>
    /// A stable colour per kind of agent (a 1-based chart palette slot). Every "Code Review Agent"
    /// wears the same colour in the chat, the Workspace and on its run page, so kinds of agent are
    /// recognisable at a glance instead of being coloured by their position in a batch.
    /// </summary>
    internal static int AccentIndexFor(string? agentName)
    {
        if (string.IsNullOrWhiteSpace(agentName))
            return 1;

        // FNV-1a over the case-folded name: deterministic across runs and processes.
        var hash = 2166136261u;
        foreach (var ch in agentName.Trim())
        {
            hash ^= char.ToLowerInvariant(ch);
            hash *= 16777619u;
        }

        return (int)(hash % 6) + 1;
    }

    private static string FormatStartedAt(DateTimeOffset startedAt)
    {
        var local = startedAt.ToLocalTime();
        return local.Date == DateTime.Today
            ? local.ToString("HH:mm", Loc.Culture)
            : local.ToString("MMM d, HH:mm", Loc.Culture);
    }

    private static string BuildPromptPreview(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return "";

        var source = prompt.Length > PromptPreviewMaxLength * 2 ? prompt[..(PromptPreviewMaxLength * 2)] : prompt;
        var lines = MessageReplyFormatter.StripMarkdown(source)
            .Split('\n')
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0);
        var preview = string.Join("\n", lines);
        return preview.Length > PromptPreviewMaxLength ? preview[..PromptPreviewMaxLength] : preview;
    }

    partial void OnDisplayNameChanged(string value)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Initial));
        OnPropertyChanged(nameof(AgentSubtitle));
        AccentIndex = AccentIndexFor(value);
    }
    partial void OnTaskDescriptionChanged(string? value) => OnPropertyChanged(nameof(Title));
    partial void OnCurrentIntentChanged(string? value) => OnPropertyChanged(nameof(Title));
    partial void OnModelDisplayNameChanged(string? value) => OnPropertyChanged(nameof(AgentSubtitle));
    partial void OnModeLabelChanged(string? value) => OnPropertyChanged(nameof(HasModeLabel));
    partial void OnPromptChanged(string? value)
    {
        _promptPreview = null;
        OnPropertyChanged(nameof(HasPrompt));
        OnPropertyChanged(nameof(PromptPreview));
        OnPropertyChanged(nameof(IsPromptLong));
        OnPropertyChanged(nameof(ExpandedPrompt));
    }
    partial void OnIsPromptExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExpandedPrompt));
        OnPropertyChanged(nameof(PromptToggleLabel));
    }
    partial void OnStartedAtChanged(DateTimeOffset? value)
    {
        OnPropertyChanged(nameof(RunMetaText));
        OnPropertyChanged(nameof(HasRunMeta));
    }
    partial void OnProgressValueChanged(double value) => OnPropertyChanged(nameof(HasProgressValue));
    partial void OnDurationMsChanged(double value) => OnPropertyChanged(nameof(DurationText));

    partial void OnStatusChanged(StrataAiToolCallStatus value)
    {
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsInProgress));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(StatusText));

        // The live tail is only a streaming message while the run is in flight, and a run can reach a
        // terminal state without any further text arriving (a stopped or failed agent).
        RunContentChanged?.Invoke();
    }

    partial void OnTranscriptTextChanged(string? value) => RunContentChanged?.Invoke();
    partial void OnReasoningTextChanged(string? value) => RunContentChanged?.Invoke();

    [RelayCommand]
    private void OpenRun() => OpenRunAction?.Invoke(this);

    [RelayCommand]
    private void TogglePrompt() => IsPromptExpanded = !IsPromptExpanded;

    // ── Run content ───────────────────────────────────────

    /// <summary>Records a tool call this run made, so the card can summarize its latest step.</summary>
    internal void AddTimelineTool(ToolCallItemBase tool)
    {
        LatestActivityText = DescribeTool(tool);
        RunContentChanged?.Invoke();
    }

    /// <summary>
    /// Adopts the run's finalized assistant/reasoning log from the tool payload. The raw JSON is
    /// only re-parsed when it actually changed: a streaming sub-agent rewrites its payload ~20×/s
    /// but appends to this log only when a message finalizes, so the common flush is a no-op.
    /// </summary>
    internal void SyncRunEntries(string? entriesJson)
    {
        if (string.Equals(_runEntriesJson, entriesJson, StringComparison.Ordinal))
            return;

        _runEntriesJson = entriesJson;
        RunEntries = SubagentRunLog.Parse(entriesJson);
        RunContentChanged?.Invoke();
    }

    /// <summary>
    /// Sets what only the run's page shows of the run itself: the task it was given, its finalized
    /// log and the text it was last writing.
    /// </summary>
    internal void ApplyDetail(in SubagentPayload payload)
    {
        IsDetailReleased = false;
        // Not every sub-agent tool carries a full prompt (an `agent:` call may only supply the task
        // label). Falling back to the description guarantees the run always opens with the request
        // it was given rather than with nothing.
        Prompt = ToolDisplayHelper.GetSubagentPrompt(payload) ?? TaskDescription;
        TranscriptText = payload.Transcript;
        ReasoningText = payload.Reasoning;
        SyncRunEntries(payload.EntriesJson);
    }

    /// <summary>True while the run holds only what the Agents index lists (see <see cref="ReleaseDetail"/>).</summary>
    internal bool IsDetailReleased { get; private set; }

    /// <summary>True for a run of an older exchange, whose page detail lives in storage.</summary>
    internal bool KeepsDetailInStorage { get; private set; }

    /// <summary>
    /// Lets go of what only the run's page shows (see <see cref="ApplyDetail"/>). A run of an older
    /// exchange keeps its index row; its page reads the rest back with its steps when it opens.
    /// </summary>
    internal void ReleaseDetail()
    {
        KeepsDetailInStorage = true;
        IsDetailReleased = true;
        Prompt = null;
        TranscriptText = null;
        ReasoningText = null;
        _runEntriesJson = null;
        RunEntries = [];
    }

    /// <summary>Signals that one of this run's already-added tool cards changed presentation.</summary>
    internal void NotifyRunContentChanged() => RunContentChanged?.Invoke();

    private string? _runEntriesJson;

    private static string? DescribeTool(ToolCallItemBase tool) => tool switch
    {
        TerminalPreviewItem terminal => string.IsNullOrWhiteSpace(terminal.Command)
            ? terminal.ToolName
            : $"{terminal.ToolName} · {terminal.Command}",
        ToolCallItem call => call.ToolName,
        TodoProgressItem todo => todo.ToolName,
        _ => null,
    };
}

// ── Subagent group (parallel fan-out container) ────────

/// <summary>
/// Groups several sub-agents that were launched together (a parallel fan-out) into a single
/// scannable card with an aggregate header, instead of stacking disconnected agent cards.
/// Only created when 2+ sub-agents run back-to-back; a lone sub-agent stays a standalone card.
/// </summary>
public partial class SubagentGroupItem : TranscriptItem
{
    [ObservableProperty] private string _headerLabel = "";
    [ObservableProperty] private string? _meta;
    [ObservableProperty] private double _progressValue = -1;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _doneCount;
    [ObservableProperty] private int _runningCount;
    [ObservableProperty] private int _failedCount;

    public ObservableCollection<SubagentToolCallItem> Subagents { get; } = [];

    public int Count => Subagents.Count;
    public bool IsGrouped => Subagents.Count >= 2;
    public bool HasProgressValue => ProgressValue >= 0;
    public bool HasRunning => RunningCount > 0;
    public bool HasFailed => FailedCount > 0;
    public bool ShowDoneBadge => !IsActive && TotalCount > 0 && DoneCount == TotalCount;
    public bool ShowFailedBadge => !IsActive && FailedCount > 0;

    partial void OnProgressValueChanged(double value) => OnPropertyChanged(nameof(HasProgressValue));
    partial void OnRunningCountChanged(int value) => OnPropertyChanged(nameof(HasRunning));
    partial void OnFailedCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasFailed));
        OnPropertyChanged(nameof(ShowFailedBadge));
    }
    partial void OnIsActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDoneBadge));
        OnPropertyChanged(nameof(ShowFailedBadge));
    }
    partial void OnTotalCountChanged(int value) => OnPropertyChanged(nameof(ShowDoneBadge));
    partial void OnDoneCountChanged(int value) => OnPropertyChanged(nameof(ShowDoneBadge));

    private bool _isApplyingAutoExpansion;

    /// <summary>True once the reader has opened or closed this card themselves.</summary>
    private bool _expansionOwnedByUser;

    partial void OnIsExpandedChanged(bool value)
    {
        // Every write that isn't ours came through the header binding, i.e. the reader clicked.
        if (!_isApplyingAutoExpansion)
            _expansionOwnedByUser = true;
    }

    /// <summary>
    /// Applies the automatic open-while-working / fold-when-finished behaviour. The group's state is
    /// recomputed on *every* step its agents take, so this must never overwrite a card the reader
    /// opened themselves — otherwise inspecting a busy fan-out is impossible, because the next tool
    /// call slams it shut again.
    /// </summary>
    internal void ApplyAutoExpansion(bool isExpanded)
    {
        if (_expansionOwnedByUser || IsExpanded == isExpanded)
            return;

        _isApplyingAutoExpansion = true;
        try
        {
            IsExpanded = isExpanded;
        }
        finally
        {
            _isApplyingAutoExpansion = false;
        }
    }

    public SubagentGroupItem(string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("subagent-group"))
    {
        Subagents.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(Count));
            OnPropertyChanged(nameof(IsGrouped));
        };
    }
}

// ── Regular tool call ────────────────────────────────

public partial class ToolCallItem : ToolCallItemBase
{
    [ObservableProperty] private string _toolName;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveDetail))]
    [NotifyPropertyChangedFor(nameof(HeaderCommand))]
    private StrataAiToolCallStatus _status;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private string? _inputParameters;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultText))]
    private string? _moreInfo;
    [ObservableProperty] private double _durationMs;
    [ObservableProperty] private bool _hasDiff;
    [ObservableProperty] private bool _isCompact;

    /// <summary>The one fact worth seeing at a glance beside the tool's name: the file, query or page.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultText))]
    [NotifyPropertyChangedFor(nameof(LiveDetail))]
    private string? _detail;

    /// <summary>
    /// The latest progress message the tool reported while running (the SDK's
    /// <c>tool.execution_progress</c>), including its full markdown for the opened card. Transient: it
    /// is not persisted, and the row returns to its <see cref="Detail"/> once the step ends.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveDetail))]
    private string? _progressText;

    /// <summary>The first meaningful progress line while the tool runs, else its usual detail.</summary>
    public string? LiveDetail => Status == StrataAiToolCallStatus.InProgress && !string.IsNullOrWhiteSpace(ProgressText)
        ? ReasoningItem.SummarizeReasoning(MessageReplyFormatter.StripMarkdown(ProgressText), fromEnd: false) ?? Detail
        : Detail;

    /// <summary>
    /// What the step reported beyond its glance detail, for its opened details: an error or other output.
    /// The detail is already in the row, so it is not repeated there.
    /// </summary>
    public string? ResultText => WithoutGlanceDetail(MoreInfo, Detail);

    internal static string? WithoutGlanceDetail(string? info, string? detail)
    {
        if (string.IsNullOrWhiteSpace(info))
            return null;

        var text = info.Trim();
        if (string.IsNullOrWhiteSpace(detail))
            return text;

        var glance = detail.Trim();
        if (string.Equals(text, glance, StringComparison.Ordinal))
            return null;

        // A failure is reported as the detail, a blank line and the error: keep only the error.
        if (text.StartsWith(glance, StringComparison.Ordinal) && text[glance.Length] is '\r' or '\n')
            return text[glance.Length..].Trim();

        return text;
    }

    /// <summary>The call's authoritative start instant (<see cref="Models.ChatMessage.ToolStartedAt"/>).
    /// Bound to the card's <c>RunningSince</c> so the live elapsed readout is derived from a fixed
    /// point and stays correct across control recreation (chat switch, virtualization) instead of
    /// restarting from zero.</summary>
    [ObservableProperty] private DateTimeOffset? _runningSince;

    public string? DiffFilePath { get; set; }
    public string? DiffToolName { get; set; }
    public List<(string? OldText, string? NewText)>? DiffEdits { get; set; }
    public string? DiffOriginalContent { get; set; }
    public string? DiffCurrentContent { get; set; }
    public Action<FileChangeItem>? ShowFileChangeAction { get; set; }
    private ICommand? _headerCommand;
    public ICommand? HeaderCommand
    {
        get => Status is StrataAiToolCallStatus.Failed or StrataAiToolCallStatus.Stopped ? null : _headerCommand;
        set => _headerCommand = value;
    }

    public ToolCallItem(string toolName, StrataAiToolCallStatus status, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("tool"))
    {
        _toolName = toolName;
        _status = status;
    }

    [RelayCommand]
    private void ShowDiff()
    {
        if (DiffFilePath is null || ShowFileChangeAction is null) return;
        var isCreate = DiffToolName is not null && ToolDisplayHelper.IsFileCreateTool(DiffToolName);
        var item = new FileChangeItem(DiffFilePath, isCreate, null);
        if (DiffEdits is not null)
            foreach (var (old, @new) in DiffEdits)
                item.AddEdit(old, @new);
        if (DiffOriginalContent is not null || DiffCurrentContent is not null)
            item.SetSnapshots(DiffOriginalContent, DiffCurrentContent);
        ShowFileChangeAction.Invoke(item);
    }
}

// ── Image generation (a step that shows the images it created) ─

/// <summary>
/// An <c>image_generation</c> step: its row like any step, then the images it saved as thumbnails. The step
/// keeps them in the work trail; the model shows the ones meant for the user in its reply.
/// </summary>
public partial class ImageGenerationToolItem : ToolCallItem
{
    private Action<string>? _preview;

    public ObservableCollection<GeneratedImageItem> Images { get; } = [];

    [ObservableProperty] private bool _hasImages;

    public ImageGenerationToolItem(string toolName, StrataAiToolCallStatus status, string? stableId = null)
        : base(toolName, status, stableId)
    {
    }

    /// <summary>Shows the images the step's message records, adding only ones not shown yet.</summary>
    internal void ShowImages(IReadOnlyList<string>? paths, Action<string>? preview)
    {
        _preview = preview;
        if (paths is null)
            return;

        foreach (var path in paths)
        {
            if (!Images.Any(image => string.Equals(image.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                Images.Add(new GeneratedImageItem(path, _preview));
        }
        HasImages = Images.Count > 0;
    }
}

/// <summary>One image a step created: a thumbnail that opens it, decoded off the UI thread at the size it is shown.</summary>
public sealed partial class GeneratedImageItem : ObservableObject
{
    /// <summary>Thumbnails are drawn up to 168 px tall; decoded at twice that for high-density screens.</summary>
    private const int ThumbnailDecodeWidth = 400;

    private readonly Action<string>? _preview;

    public string FilePath { get; }
    public string FileName { get; }

    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _thumbnail;
    [ObservableProperty] private bool _isMissing;

    public GeneratedImageItem(string filePath, Action<string>? preview)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        _preview = preview;
        _ = LoadThumbnailAsync();
    }

    private async Task LoadThumbnailAsync()
    {
        var path = FilePath;
        var bitmap = await Task.Run(() =>
        {
            try
            {
                using var stream = File.OpenRead(path);
                return Avalonia.Media.Imaging.Bitmap.DecodeToWidth(stream, ThumbnailDecodeWidth,
                    Avalonia.Media.Imaging.BitmapInterpolationMode.MediumQuality);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
                                           or NotSupportedException)
            {
                return null;
            }
        }).ConfigureAwait(false);
        Dispatcher.UIThread.Post(() =>
        {
            Thumbnail = bitmap;
            IsMissing = bitmap is null;
        });
    }

    /// <summary>Opens the image in the chat's preview, or the default app where the surface has none.</summary>
    [RelayCommand]
    private void Preview()
    {
        if (_preview is not null && File.Exists(FilePath))
            _preview(FilePath);
        else
            FileAttachmentItem.OpenWithDefaultApp(FilePath);
    }

    [RelayCommand]
    private void Open() => FileAttachmentItem.OpenWithDefaultApp(FilePath);

    [RelayCommand]
    private void ShowInFolder() => FileAttachmentItem.RevealInFolder(FilePath);

    /// <summary>Copies the image file, to paste into a folder or another app.</summary>
    [RelayCommand]
    private Task Copy() => Services.ClipboardHelper.CopyFileAsync(FilePath);
}

// ── Terminal preview (powershell output) ─────────────

public partial class TerminalPreviewItem : ToolCallItemBase
{
    private readonly string _runningToolName;
    [ObservableProperty] private string _toolName;
    [ObservableProperty] private string _command;
    [ObservableProperty] private string _output = "";
    [ObservableProperty] private StrataAiToolCallStatus _status;
    [ObservableProperty] private double _durationMs;
    [ObservableProperty] private bool _isExpanded;

    /// <summary>True when the tool call has returned but the shell it launched (an <c>async</c>
    /// command the agent left running past its turn) is still executing in the background. Keeps the
    /// card visibly "running" instead of prematurely reading "Completed".</summary>
    [ObservableProperty] private bool _isRunningInBackground;

    /// <summary>The command's authoritative start instant — the tool call's start
    /// (<see cref="Models.ChatMessage.ToolStartedAt"/>), replaced by the shell's real start from the
    /// Tasks API once it is known to still be running in the background. Bound to the card's
    /// <c>RunningSince</c> so the live elapsed readout is derived from this fixed instant and stays
    /// correct across control recreation (chat switch, virtualization) and manual collapse, rather
    /// than restarting from zero each time the control loads.</summary>
    [ObservableProperty] private DateTimeOffset? _runningSince;

    /// <param name="title">The purpose the agent gave the command (<see cref="Services.ToolDisplayHelper.GetCommandTitle"/>).
    /// When set it names the card in every state, and the row's status says how it ended.</param>
    public TerminalPreviewItem(string toolName, string command, StrataAiToolCallStatus status, string? stableId = null, string? title = null)
        : base(stableId ?? TranscriptIds.Create("terminal"))
    {
        HasTitle = !string.IsNullOrWhiteSpace(title);
        _runningToolName = HasTitle ? title! : toolName;
        _toolName = _runningToolName;
        _command = command;
        _status = status;
        IconKey = TranscriptIcons.Terminal;
        UpdateToolName();
    }

    /// <summary>The command is named by the purpose the agent gave it rather than by how it ended.</summary>
    internal bool HasTitle { get; }
    internal bool IsBackgroundExpanded { get; private set; }

    internal void SetBackgroundExpansion(bool expanded)
    {
        if (expanded ? IsExpanded : !IsBackgroundExpanded)
            return;

        IsExpanded = expanded;
        IsBackgroundExpanded = expanded;
    }

    internal void KeepExpanded()
    {
        IsExpanded = true;
        IsBackgroundExpanded = false;
    }

    partial void OnIsExpandedChanged(bool value) => IsBackgroundExpanded = false;
    partial void OnStatusChanged(StrataAiToolCallStatus value) => UpdateToolName();
    partial void OnIsRunningInBackgroundChanged(bool value) => UpdateToolName();

    private void UpdateToolName()
    {
        var key = Status switch
        {
            StrataAiToolCallStatus.Stopped => "Chat_CommandInterrupted",
            StrataAiToolCallStatus.Failed => "Chat_CommandFailed",
            StrataAiToolCallStatus.Completed when !IsRunningInBackground => "Chat_CommandCompleted",
            _ => null
        };
        ToolName = key is null || HasTitle ? _runningToolName : Loc.Get(key);
    }
}

// ── Todo progress (inside tool group) ────────────────

public partial class TodoProgressItem : ToolCallItemBase
{
    [ObservableProperty] private string _toolName;
    [ObservableProperty] private StrataAiToolCallStatus _status;
    [ObservableProperty] private bool _isExpanded;

    /// <summary>The plan's steps, as its card lists them.</summary>
    [ObservableProperty] private IReadOnlyList<PlanStepItem> _steps = [];

    public TodoProgressItem(string toolName, StrataAiToolCallStatus status, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("todo"))
    {
        _toolName = toolName;
        _status = status;
        IconKey = TranscriptIcons.Plan;
    }

    /// <summary>The step being worked on, if any.</summary>
    public string? CurrentStepTitle => Steps.FirstOrDefault(static step => step.IsCurrent)?.Title;

    /// <summary>
    /// The steps a live card shows at a glance: all of a short plan, or four around the step at work
    /// (the one before it and those after). Kept as one list until the steps change.
    /// </summary>
    public IReadOnlyList<PlanStepItem> GlanceSteps { get; private set; } = [];

    private const int GlanceStepCount = 4;

    partial void OnStepsChanged(IReadOnlyList<PlanStepItem> value)
    {
        GlanceSteps = BuildGlanceSteps(value);
        OnPropertyChanged(nameof(GlanceSteps));
        OnPropertyChanged(nameof(CurrentStepTitle));
    }

    private static IReadOnlyList<PlanStepItem> BuildGlanceSteps(IReadOnlyList<PlanStepItem> steps)
    {
        if (steps.Count <= GlanceStepCount)
            return steps;

        var focus = IndexOf(steps, static step => step.IsCurrent);
        if (focus < 0)
            focus = IndexOf(steps, static step => !step.IsDone);
        if (focus < 0)
            focus = steps.Count - 1;

        var start = Math.Clamp(focus - 1, 0, steps.Count - GlanceStepCount);
        return steps.Skip(start).Take(GlanceStepCount).ToList();
    }

    private static int IndexOf(IReadOnlyList<PlanStepItem> steps, Func<PlanStepItem, bool> match)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            if (match(steps[i]))
                return i;
        }

        return -1;
    }
}

/// <summary>One step of a plan: done, being worked on, failed, blocked, or still to come.</summary>
public sealed record PlanStepItem(string Title, bool IsDone, bool IsCurrent, bool IsFailed, bool IsBlocked = false);

// ── Question card ────────────────────────────────────

public partial class QuestionItem : TranscriptItem
{
    private readonly Action<string, string>? _submitAction;
    private bool _isSubmitting;

    public string QuestionId { get; }

    internal static string StableIdFor(string questionId) => $"question:{questionId}";
    [ObservableProperty] private string _question;
    [ObservableProperty] private string _options;
    [ObservableProperty] private IList<string>? _optionsList;
    [ObservableProperty] private bool _allowFreeText;
    [ObservableProperty] private bool _allowMultiSelect;
    [ObservableProperty] private string? _selectedAnswer;
    [ObservableProperty] private bool _isAnswered;
    [ObservableProperty] private bool _isExpired;

    /// <summary>Whether the reader opened the answered card back to its whole question and options.</summary>
    [ObservableProperty] private bool _isExpanded;

    public QuestionItem(string questionId, string question, IList<string> optionsList, bool allowFreeText,
        Action<string, string>? submitAction = null, bool allowMultiSelect = false)
        : base(StableIdFor(questionId))
    {
        QuestionId = questionId;
        _question = question;
        _options = string.Join(",", optionsList);
        _optionsList = optionsList;
        _allowFreeText = allowFreeText;
        _allowMultiSelect = allowMultiSelect;
        _submitAction = submitAction;
    }

    partial void OnIsAnsweredChanged(bool value)
    {
        if (value && !_isSubmitting && !string.IsNullOrEmpty(SelectedAnswer))
        {
            _isSubmitting = true;
            _submitAction?.Invoke(QuestionId, SelectedAnswer);
            _isSubmitting = false;
        }
    }

    public void Submit(string answer)
    {
        _isSubmitting = true;
        SelectedAnswer = answer;
        IsAnswered = true;
        _submitAction?.Invoke(QuestionId, answer);
        _isSubmitting = false;
    }

    public void ApplyAnswer(string answer)
    {
        var wasSubmitting = _isSubmitting;
        _isSubmitting = true;
        try
        {
            SelectedAnswer = answer;
            IsAnswered = true;
        }
        finally
        {
            _isSubmitting = wasSubmitting;
        }
    }
}

// ── Approval card ────────────────────────────────────

/// <summary>
/// A native permission request shown where the work waits for it. Once answered it stays as a
/// receipt of the decision.
/// </summary>
public sealed class ApprovalItem : TranscriptItem
{
    public PermissionRequestViewModel Request { get; }

    public ApprovalItem(PermissionRequestViewModel request)
        : base($"approval:{request.SessionId}:{request.RequestId}")
    {
        Request = request;
    }
}

// ── Typing indicator ─────────────────────────────────

public partial class TypingIndicatorItem : TranscriptItem
{
    [ObservableProperty] private string _label;
    [ObservableProperty] private bool _isActive;

    /// <summary>In My Lumi the indicator is a chat bubble of three dots, without a label.</summary>
    public bool IsBubble { get; init; }

    /// <summary>An optional action offered beside the indicator, such as sending without a connector sign-in.</summary>
    [ObservableProperty] private string? _actionLabel;
    [ObservableProperty] private ICommand? _actionCommand;

    public TypingIndicatorItem(string label)
        : base("typing-indicator")
    {
        _label = label;
        _isActive = true;
    }
}

// ── Turn summary (collapses tool groups + reasoning) ─

public partial class TurnSummaryItem : TranscriptItem
{
    [ObservableProperty] private string _label;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _hasFailures;

    private ObservableCollection<TranscriptItem> _innerItems = [];

    public ObservableCollection<TranscriptItem> InnerItems => _innerItems;

    /// <summary>
    /// True while Lumi itself holds the row open, to keep a live plan in view as it works. The
    /// reader's own toggle clears it, so their choice is never overridden.
    /// </summary>
    internal bool IsAutoExpanded { get; private set; }

    public TurnSummaryItem(string label, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("turn-summary"))
    {
        _label = label;
    }

    internal void OpenAutomatically()
    {
        IsExpanded = true;
        IsAutoExpanded = true;
    }

    internal void EndAutoExpansion(bool keepOpen)
    {
        IsAutoExpanded = false;
        IsExpanded = keepOpen;
    }

    /// <summary>
    /// True while the row's folded work is not built. Older exchanges keep only what a collapsed row
    /// shows; expanding it builds the inner steps again from the exchange's messages.
    /// </summary>
    public bool HasDeferredItems => _deferredItemsLoader is not null;

    private Action<TurnSummaryItem>? _deferredItemsLoader;

    /// <summary>
    /// While the row's steps are not built, the questions, forms and approvals among them as the transcript
    /// rail maps them, by the id of the item that shows each once built.
    /// </summary>
    internal IReadOnlyList<(string ItemId, TranscriptRailMarks.InputMark Mark)> DeferredRailInputs { get; private set; } = [];

    internal void DeferInnerItems(Action<TurnSummaryItem> loader)
    {
        DeferredRailInputs = InnerItems
            .Select(static item => (item.StableId, Mark: TranscriptRailMarks.Describe(item)))
            .Where(static input => input.Mark is not null)
            .Select(static input => (input.StableId, input.Mark!))
            .ToList();
        InnerItems.Clear();
        _deferredItemsLoader = loader;
        OnPropertyChanged(nameof(HasDeferredItems));
    }

    internal void RestoreDeferredItems(IEnumerable<TranscriptItem> items)
    {
        _deferredItemsLoader = null;
        DeferredRailInputs = [];
        // A new collection rather than adds, so the open row's list shows them a page at a time
        // like any row that opens.
        _innerItems = new ObservableCollection<TranscriptItem>(items);
        OnPropertyChanged(nameof(InnerItems));
        OnPropertyChanged(nameof(HasDeferredItems));
    }

    partial void OnIsExpandedChanged(bool value)
    {
        IsAutoExpanded = false;
        if (value && _deferredItemsLoader is { } loader)
            loader(this);
    }
}

// ── File attachment display item ─────────────────────

public partial class FileAttachmentItem : ObservableObject
{
    private readonly Action<string>? _removeAction;

    public string FilePath { get; }
    public string FileName { get; }
    public string? FileSize { get; }
    public bool IsRemovable { get; }

    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _iconImage;
    [ObservableProperty] private bool _isPreviewable;
    [ObservableProperty] private bool _isEdited;

    /// <param name="resolveIconLater">
    /// Shows the file at once and its icon a moment later, for a batch of files listed together.
    /// </param>
    public FileAttachmentItem(
        string filePath,
        bool isRemovable = false,
        Action<string>? removeAction = null,
        bool isPreviewable = false,
        bool isEdited = false,
        bool resolveIconLater = false)
    {
        FilePath = filePath;
        FileName = ToolDisplayHelper.GetDisplayFileName(filePath);
        IsRemovable = isRemovable;
        _isPreviewable = isPreviewable;
        _isEdited = isEdited;
        _removeAction = removeAction;

        try
        {
            var info = new FileInfo(filePath);
            if (info.Exists)
                FileSize = ToolDisplayHelper.FormatFileSize(info.Length);
        }
        catch { /* ignore */ }

        if (resolveIconLater)
            ResolveIconLater();
        else
            _iconImage = Services.FileIconHelper.GetFileIcon(filePath);
    }

    // As the Library does: a picture's thumbnail is decoded off the UI thread; a file type's icon,
    // resolved from its extension and cached, on the UI thread at idle priority.
    private void ResolveIconLater()
    {
        var path = FilePath;
        if (Services.FileIconHelper.IsImageExtension(Path.GetExtension(path)))
        {
            _ = Task.Run(() => Services.FileIconHelper.GetFileIcon(path))
                .ContinueWith(
                    task => Dispatcher.UIThread.Post(() => IconImage = task.Result),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion,
                    TaskScheduler.Default);
            return;
        }

        Dispatcher.UIThread.Post(() => IconImage = Services.FileIconHelper.GetFileIcon(path), DispatcherPriority.Background);
    }

    [RelayCommand]
    private void Open() => OpenWithDefaultApp(FilePath);

    internal static void OpenWithDefaultApp(string filePath)
    {
        try { Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true }); }
        catch { /* ignore if file doesn't exist */ }
    }

    /// <summary>Opens the containing folder, selecting the file when it still exists.</summary>
    [RelayCommand]
    private void ShowInFolder() => RevealInFolder(FilePath);

    internal static void RevealInFolder(string filePath)
    {
        try
        {
            // explorer.exe /select only honors backslash separators, and announced paths
            // frequently arrive with forward slashes from tool output — normalize first.
            var path = filePath;
            try { path = Path.GetFullPath(filePath); } catch { /* keep original */ }

            if (OperatingSystem.IsWindows() && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
                return;
            }

            // macOS: `open -R` reveals the file in Finder with it selected, matching Windows' /select.
            // ArgumentList avoids manual quoting for paths with spaces/special characters.
            if (OperatingSystem.IsMacOS() && File.Exists(path))
            {
                var revealPsi = new ProcessStartInfo("open") { UseShellExecute = false };
                revealPsi.ArgumentList.Add("-R");
                revealPsi.ArgumentList.Add(path);
                Process.Start(revealPsi);
                return;
            }

            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch { /* ignore */ }
    }

    /// <summary>Copies the file itself so it can be pasted into another folder.</summary>
    [RelayCommand]
    private Task Copy() => Services.ClipboardHelper.CopyFileAsync(FilePath);

    /// <summary>Copies the full file path as text.</summary>
    [RelayCommand]
    private Task CopyPath() => Services.ClipboardHelper.CopyTextAsync(FilePath);

    /// <summary>Copies just the file name as text.</summary>
    [RelayCommand]
    private Task CopyName() => Services.ClipboardHelper.CopyTextAsync(FileName);

    [RelayCommand]
    private void Remove()
    {
        if (IsRemovable)
            _removeAction?.Invoke(FilePath);
    }
}

// ── Source citation display item ─────────────────────

public partial class SourceItem : ObservableObject
{
    public string Title { get; }
    public string Domain { get; }
    public string Url { get; }

    /// <summary>Single glyph shown in the source's favicon-style chip.</summary>
    public string InitialLetter { get; }

    /// <summary>Deterministic accent fill for the favicon-style chip (stable per domain).</summary>
    public Avalonia.Media.IBrush AccentBrush { get; }

    public SourceItem(SearchSource source)
        : this(source.Title, source.Url)
    {
    }

    public SourceItem(string title, string url)
    {
        Url = url;
        Domain = ExtractDomain(url);
        Title = string.IsNullOrWhiteSpace(title) ? Domain : title.Trim();
        InitialLetter = ComputeInitial(Domain, Title);
        AccentBrush = ComputeAccent(Domain);
    }

    [RelayCommand]
    private void Open()
    {
        try { Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true }); }
        catch { /* ignore */ }
    }

    private static string ExtractDomain(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return uri.Host.Replace("www.", "");
        return url;
    }

    internal static string ComputeInitial(string domain, string title)
    {
        var basis = !string.IsNullOrWhiteSpace(domain) ? domain : title;
        foreach (var ch in basis)
        {
            if (char.IsLetterOrDigit(ch))
                return char.ToUpperInvariant(ch).ToString();
        }
        return "?";
    }

    private static readonly Avalonia.Media.Color[] AccentPalette =
    [
        Avalonia.Media.Color.FromRgb(0x6E, 0x8B, 0xFF),
        Avalonia.Media.Color.FromRgb(0x35, 0xC2, 0xA8),
        Avalonia.Media.Color.FromRgb(0xF2, 0xA1, 0x4E),
        Avalonia.Media.Color.FromRgb(0xF2, 0x6D, 0x8B),
        Avalonia.Media.Color.FromRgb(0xA9, 0x7B, 0xFF),
        Avalonia.Media.Color.FromRgb(0x4E, 0xB6, 0xF2),
        Avalonia.Media.Color.FromRgb(0x5F, 0xCB, 0x7A),
        Avalonia.Media.Color.FromRgb(0xFF, 0x8A, 0x5C),
    ];

    internal static Avalonia.Media.IBrush ComputeAccent(string key)
    {
        // FNV-1a over the domain → stable index (process-independent, unlike GetHashCode).
        uint hash = 2166136261;
        foreach (var ch in key)
        {
            hash ^= ch;
            hash *= 16777619;
        }
        var color = AccentPalette[(int)(hash % (uint)AccentPalette.Length)];
        return new Avalonia.Media.SolidColorBrush(color);
    }
}

// ── File change display item ─────────────────────────

public partial class FileChangeItem : ObservableObject
{
    public string FilePath { get; }
    public string FileName { get; }
    public string ActionLabel { get; }
    public string? Directory { get; }
    public bool IsCreate { get; }
    public int LinesAdded { get; private set; }
    public int LinesRemoved { get; private set; }
    public string StatsAdded => $"+{LinesAdded}";
    public string StatsRemoved => LinesRemoved > 0 ? $"−{LinesRemoved}" : "";
    public bool HasRemovals => LinesRemoved > 0;
    public string? OriginalContent { get; private set; }
    public string? CurrentContent { get; private set; }
    public bool HasSnapshots { get; private set; }

    /// <summary>
    /// The edits held for this file (old text → new text pairs). A file an older exchange changed holds
    /// none; its diff reads them (<see cref="ReadEdits"/>).
    /// </summary>
    public List<(string? OldText, string? NewText)> Edits { get; } = [];

    private readonly Action<FileChangeItem>? _showDiffAction;
    private readonly Func<IReadOnlyList<(string? OldText, string? NewText)>>? _readStoredEdits;

    public FileChangeItem(string filePath, bool isCreate, Action<FileChangeItem>? showDiffAction = null)
    {
        FilePath = filePath;
        FileName = ToolDisplayHelper.GetDisplayFileName(filePath);
        Directory = Path.GetDirectoryName(filePath);
        IsCreate = isCreate;
        _showDiffAction = showDiffAction;

        ActionLabel = isCreate ? Loc.FileChange_Created : Loc.FileChange_Modified;
    }

    /// <summary>
    /// A file an older exchange changed, as the Workspace lists it: its line counts, with its edits
    /// left in storage until its diff reads them with <paramref name="readStoredEdits"/>.
    /// </summary>
    internal FileChangeItem(
        string filePath,
        bool isCreate,
        int linesAdded,
        int linesRemoved,
        Func<IReadOnlyList<(string? OldText, string? NewText)>> readStoredEdits,
        Action<FileChangeItem>? showDiffAction)
        : this(filePath, isCreate, showDiffAction)
    {
        LinesAdded = linesAdded;
        LinesRemoved = linesRemoved;
        _readStoredEdits = readStoredEdits;
    }

    /// <summary>The edits the file's diff shows: those held, or those read from storage. Call off the UI thread.</summary>
    public IReadOnlyList<(string? OldText, string? NewText)> ReadEdits() => _readStoredEdits?.Invoke() ?? Edits;

    /// <summary>The folder, shortened to its last two levels for the row; the row's tooltip has the full path.</summary>
    public string? DirectoryHint => CompactDirectory(Directory);

    internal static string? CompactDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        var parts = directory.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2)
            return directory;

        var separator = directory.Contains('\\') ? "\\" : "/";
        return "\u2026" + separator + string.Join(separator, parts[^2..]);
    }

    /// <summary>Created or edited, drawn as the row's line icon.</summary>
    public string IconKey => IsCreate ? TranscriptIcons.Create : TranscriptIcons.Edit;

    /// <summary>Adds an edit and updates line stats.</summary>
    public void AddEdit(string? oldText, string? newText)
    {
        Edits.Add((oldText, newText));
        LinesAdded += CountLines(newText);
        LinesRemoved += CountLines(oldText);
        OnPropertyChanged(nameof(LinesAdded));
        OnPropertyChanged(nameof(LinesRemoved));
        OnPropertyChanged(nameof(StatsAdded));
        OnPropertyChanged(nameof(StatsRemoved));
        OnPropertyChanged(nameof(HasRemovals));
    }

    public void SetSnapshots(string? originalContent, string? currentContent)
    {
        OriginalContent = originalContent;
        CurrentContent = currentContent;
        HasSnapshots = true;
    }

    public void MergeFrom(FileChangeItem other)
    {
        foreach (var (oldText, newText) in other.Edits)
            AddEdit(oldText, newText);

        if (other.HasSnapshots)
            SetSnapshots(HasSnapshots ? OriginalContent : other.OriginalContent, other.CurrentContent);
    }

    /// <summary>
    /// For created files where we couldn't extract content from tool args,
    /// read the file to get accurate line count.
    /// </summary>
    public void EnsureStatsForCreatedFile()
    {
        if (!IsCreate || LinesAdded > 0) return;
        LinesAdded = CountFileLines(FilePath);
    }

    /// <summary>The lines of a file on disk, or 0 when it cannot be read.</summary>
    internal static int CountFileLines(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                return File.ReadAllLines(filePath).Length;
        }
        catch { /* ignore */ }

        return 0;
    }

    /// <summary>A file's text on disk, or empty when it cannot be read.</summary>
    internal static string ReadFileText(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                return File.ReadAllText(filePath);
        }
        catch { /* ignore */ }

        return "";
    }

    internal static int CountLines(string? text)
        => string.IsNullOrEmpty(text) ? 0 : text.AsSpan().Count('\n') + 1;

    [RelayCommand]
    private void ShowDiff() => _showDiffAction?.Invoke(this);
}

// ── File changes summary (standalone transcript item at end of turn) ──

public partial class FileChangesSummaryItem : TranscriptItem
{
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _totalStatsAdded = "";
    [ObservableProperty] private string _totalStatsRemoved = "";
    [ObservableProperty] private bool _hasTotalRemovals;

    public ObservableCollection<FileChangeItem> FileChanges { get; } = [];

    public FileChangesSummaryItem(List<FileChangeItem> fileChanges, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("file-changes"))
    {
        foreach (var fc in fileChanges)
            FileChanges.Add(fc);

        RefreshSummary();
    }

    public void MergeChanges(IEnumerable<FileChangeItem> fileChanges)
    {
        foreach (var fileChange in fileChanges)
        {
            var existing = FileChanges.FirstOrDefault(existing =>
                string.Equals(existing.FilePath, fileChange.FilePath, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
                FileChanges.Add(fileChange);
            else
                existing.MergeFrom(fileChange);
        }

        RefreshSummary();
    }

    private void RefreshSummary()
    {
        var fileChanges = FileChanges.ToList();
        var totalAdded = fileChanges.Sum(fc => fc.LinesAdded);
        var totalRemoved = fileChanges.Sum(fc => fc.LinesRemoved);
        TotalStatsAdded = $"+{totalAdded}";
        TotalStatsRemoved = totalRemoved > 0 ? $"−{totalRemoved}" : "";
        HasTotalRemovals = totalRemoved > 0;
        Label = fileChanges.Count == 1 ? Loc.FileChanges_One : string.Format(Loc.FileChanges_N, fileChanges.Count);
    }
}

// ── Plan card (inline indicator when agent creates/updates a plan) ──

public partial class PlanCardItem : TranscriptItem
{
    private readonly Action? _openAction;

    [ObservableProperty] private string _statusText;

    public PlanCardItem(string statusText, Action? openAction, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("plan-card"))
    {
        _statusText = statusText;
        _openAction = openAction;
    }

    [RelayCommand]
    private void Open() => _openAction?.Invoke();
}

// ── Turn model label (end of turn) ──────────────────

public partial class TurnModelItem : TranscriptItem
{
    [ObservableProperty] private string _modelName;

    public TurnModelItem(string modelName, string? stableId = null)
        : base(stableId ?? TranscriptIds.Create("turn-model"))
    {
        _modelName = modelName;
    }
}
