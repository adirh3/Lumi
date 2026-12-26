using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.MyLumi;
using Lumi.UI;
using Microsoft.Extensions.AI;
using StrataTheme.Controls;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

/// <summary>
/// My Lumi in the chat surface: the companion's own tools (a message while it works, a reaction), what
/// the user does to its bubbles (react, reply, edit, copy), and what it looks like it is doing — online,
/// typing, checking something.
/// </summary>
public partial class ChatViewModel : ICompanionEdit
{
    ICommand ICompanionEdit.CancelCompanionEditCommand => CancelCompanionEditCommand;

    // The user's reactions to Lumi's messages, told to it with their next message, by chat. Shared by every
    // surface (and the phone), since the next message may be sent from any of them. UI thread only.
    private static readonly Dictionary<Guid, List<string>> CompanionNotes = new();

    /// <summary>Who My Lumi is: its name and face, shared with the sidebar, Settings and every window.</summary>
    public MyLumiProfile CompanionProfile => MyLumiProfile.Current;

    /// <summary>The open chat is My Lumi, shown as chat bubbles.</summary>
    public bool IsCompanionChat => CurrentChat?.IsCompanion == true;

    /// <summary>What the header says under the companion's name: online, typing, checking something.</summary>
    public string CompanionStatusText
    {
        get
        {
            if (!IsCompanionChat)
                return "";
            if (IsPaused)
                return Loc.Chat_Paused;
            if (IsBusy)
            {
                if (_transcriptBuilder.HasRunningCompanionWork)
                    return Loc.MyLumi_StatusChecking;
                if (_transcriptBuilder.IsCompanionTypingShown)
                    return Loc.MyLumi_StatusTyping;
                return Loc.MyLumi_StatusOnline;
            }

            return _transcriptBuilder.HasRunningCompanionWork || HasBackgroundActivity
                ? Loc.MyLumi_StatusWorking
                : Loc.MyLumi_StatusOnline;
        }
    }

    /// <summary>The companion's face wears a ring while it works and a dot while it is free.</summary>
    public StrataAvatarPresence CompanionPresence => IsBusy || HasBackgroundActivity || _transcriptBuilder.HasRunningCompanionWork
        ? StrataAvatarPresence.Busy
        : StrataAvatarPresence.Online;

    public bool IsCompanionStatusActive => IsCompanionChat && (IsBusy || HasBackgroundActivity || _transcriptBuilder.HasRunningCompanionWork);

    /// <summary>What the companion's composer invites.</summary>
    public string CompanionPlaceholder => Loc.Get(nameof(Loc.MyLumi_ComposerPlaceholder),
        CompanionProfile.DisplayName);

    // ── Editing a sent message ──

    /// <summary>The user's message being edited in the composer, in My Lumi.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompanionEditing))]
    [NotifyPropertyChangedFor(nameof(CompanionEditingPreview))]
    private ChatMessage? _companionEditingMessage;

    // What the user was writing when the edit began.
    private string? _draftBeforeCompanionEdit;
    private List<ChatReference>? _referencesBeforeCompanionEdit;

    public bool IsCompanionEditing => CompanionEditingMessage is not null;

    /// <summary>The composer is editing a sent message: an earlier turn, or a bubble in My Lumi.</summary>
    public bool IsComposerEditing => IsEditingMessage || IsCompanionEditing;

    /// <summary>What sending an edit does: resend from there, or just change the bubble in My Lumi.</summary>
    public string ComposerEditSubmitLabel => IsCompanionEditing ? Loc.MyLumi_EditSubmit : Loc.Chat_EditSubmit;

    public string CompanionEditingPreview => CompanionEditingMessage is { } message
        ? MessageReplyFormatter.BuildPreview(new MessageReply { Quote = message.Content })
        : "";

    private void NotifyCompanionChanged()
    {
        OnPropertyChanged(nameof(IsCompanionChat));
        NotifyCompanionStatusChanged();
        OnPropertyChanged(nameof(CompanionPlaceholder));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(IsComposerBusy));
        if (!IsCompanionChat)
        {
            CompanionEditingMessage = null;
            _draftBeforeCompanionEdit = null;
            _referencesBeforeCompanionEdit = null;
        }
    }

    partial void OnCompanionEditingMessageChanged(ChatMessage? value)
    {
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(IsComposerEditing));
        OnPropertyChanged(nameof(ComposerEditSubmitLabel));
    }

    private void NotifyCompanionStatusChanged()
    {
        OnPropertyChanged(nameof(CompanionStatusText));
        OnPropertyChanged(nameof(CompanionPresence));
        OnPropertyChanged(nameof(IsCompanionStatusActive));
    }

    partial void OnIsStreamingChanged(bool value)
    {
        NotifyCompanionStatusChanged();
    }

    /// <summary>
    /// The companion's name, face or manner changed. Its name and manner live in its session's prompt, so a surface
    /// that has its session builds the prompt again with the next message, keeping the conversation (a reply under
    /// way finishes as it began).
    /// </summary>
    internal void RefreshCompanionProfile(Chat? companion = null)
    {
        OnPropertyChanged(nameof(CompanionPlaceholder));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(ShowContinuationStatus));
        if (companion is { IsCompanion: true } && (CurrentChat?.Id == companion.Id || _sessionCache.ContainsKey(companion.Id)))
            InvalidateSessionConfiguration(companion);
    }

    // The name and manner the companion last spoke with, from the first change until its next message tells it what
    // changed. Shared by every surface, like the reactions, since the next message may come from any. UI thread only.
    private static readonly Dictionary<Guid, (string Name, string? Personality)> CompanionProfileBefore = new();

    /// <summary>Keeps the name and manner the companion went by before a change, until its next message.</summary>
    internal static void NoteCompanionProfileChange(Chat companion, string previousName, string? previousPersonality)
        => CompanionProfileBefore.TryAdd(companion.Id, (previousName, previousPersonality));

    /// <summary>What changed about the companion since it last spoke, for its next message, taken once.</summary>
    private string TakeCompanionProfileNote(Chat chat)
        => chat.IsCompanion && CompanionProfileBefore.Remove(chat.Id, out var before)
            ? MyLumiPrompt.BuildProfileChangeNote(_dataStore.Data.Settings.MyLumi, before.Name, before.Personality)
            : "";

    /// <summary>The companion's model changed in Settings: the open companion chat takes it as the picker would.</summary>
    internal void ApplyCompanionModel(Chat chat)
    {
        if (CurrentChat?.Id == chat.Id)
            ApplyModelSelection(chat.LastModelUsed, chat.LastReasoningEffortUsed, chat.LastContextWindowTierUsed);
    }

    // ── Tools only the companion has ──

    private IEnumerable<AIFunction> BuildCompanionTools(Guid chatId)
    {
        yield return AIFunctionFactory.Create(
            ([Description("What to tell the user now, as a short chat message.")] string message) =>
                string.IsNullOrWhiteSpace(message) ? "Nothing was sent: the message was empty." : "Sent.",
            CompanionText.SendMessageTool,
            "Send the user a short chat message right now and keep working: a heads-up before a slow step (\"on it, checking 👀\"), "
            + "news while work runs, or the first of two messages when you have two separate things to say. Text written alongside "
            + "tool calls is never shown, so this is how the user hears from you before your final reply. One or two sentences.",
            Lumi.Models.AppDataJsonContext.Default.Options);

        yield return AIFunctionFactory.Create(
            async ([Description("One emoji, such as 👍, ❤️, 😂, 😮, 🙏 or ✅.")] string emoji) =>
                await Dispatcher.UIThread.InvokeAsync(() => ReactToLatestUserMessage(chatId, emoji)),
            CompanionText.ReactTool,
            "React to the user's latest message with an emoji, as in a messaging app. Use it to acknowledge a message "
            + "that needs no words (thanks, ok, good news) — then usually reply with exactly NO_REPLY. A new reaction "
            + "replaces the previous one.",
            Lumi.Models.AppDataJsonContext.Default.Options);
    }

    private string ReactToLatestUserMessage(Guid chatId, string emoji)
    {
        var reaction = emoji?.Trim() is { Length: > 0 and <= 16 } trimmed ? trimmed : null;
        if (reaction is null)
            return "Nothing was sent: react takes a single emoji.";

        var chat = _dataStore.Data.Chats.Find(candidate => candidate.Id == chatId);
        var target = chat?.Messages.LastOrDefault(message =>
            message.Role == "user" && CompanionText.IsUsersOwnMessage(message.Author, message.Content));
        if (chat is null || target is null)
            return "There is no message of the user's to react to.";

        target.Reaction = reaction;
        QueueSaveChat(chat, saveIndex: false);
        if (CurrentChat?.Id == chatId)
            RefreshCompanionBubbles(target);
        return $"Reacted {reaction}.";
    }

    // ── What the user does to a bubble ──

    /// <summary>Reacts to a bubble; the same emoji again takes the reaction back. Lumi hears of it with the next message.</summary>
    internal void ReactToCompanionMessage(ChatMessage message, string emoji)
    {
        if (CurrentChat is { IsCompanion: true } chat)
            ReactToCompanionMessage(chat, message, emoji);
    }

    /// <summary>
    /// Reacts to a message of My Lumi's chat, open here or not (a phone reacts without opening it on the PC).
    /// The save tells the phone; a surface showing the chat updates its bubble.
    /// </summary>
    internal void ReactToCompanionMessage(Chat chat, ChatMessage message, string emoji)
    {
        if (!chat.IsCompanion)
            return;

        var removing = string.Equals(message.Reaction, emoji, StringComparison.Ordinal);
        message.Reaction = removing ? null : emoji;
        QueueSaveChat(chat, saveIndex: false);
        if (CurrentChat?.Id == chat.Id)
            RefreshCompanionBubbles(message);

        // Only a reaction to Lumi's own words is news to Lumi.
        if (!removing && message.Role != "user")
        {
            var excerpt = MessageReplyFormatter.BuildPreview(new MessageReply
            {
                Quote = message.Role == "tool" ? CompanionText.ReadSendMessageText(message.Content) ?? "" : message.Content
            });
            if (!CompanionNotes.TryGetValue(chat.Id, out var notes))
                CompanionNotes[chat.Id] = notes = [];
            notes.Add(MyLumiPrompt.BuildReactionNote(emoji, excerpt));
        }
    }

    /// <summary>
    /// A message's reaction, text or edit mark changed: every bubble showing it updates, in the live exchange or an
    /// older one built from storage (which shows its own copy of the message).
    /// </summary>
    private void RefreshCompanionBubbles(ChatMessage message, string? text = null)
    {
        foreach (var turn in TranscriptTurns)
        {
            foreach (var bubble in turn.EnumerateItems().OfType<CompanionBubbleItem>())
            {
                if (bubble.Message.Id != message.Id)
                    continue;
                if (!ReferenceEquals(bubble.Message, message))
                {
                    bubble.Message.Reaction = message.Reaction;
                    bubble.Message.EditedAt = message.EditedAt;
                }
                bubble.RefreshFromMessage(bubble.IsOutgoing ? text : null);
            }
        }
    }

    private void ReplyToCompanionMessage(ChatMessage message, string text, bool isPart)
        => BeginReply(message.Id, text, isPart, CompanionProfile.DisplayName);

    internal void BeginCompanionEdit(ChatMessage message)
    {
        if (CurrentChat is not { IsCompanion: true } || message.Role != "user")
            return;

        if (CompanionEditingMessage is null)
        {
            _draftBeforeCompanionEdit = PromptText;
            _referencesBeforeCompanionEdit = PeekReferencedChats();
        }
        CompanionEditingMessage = message;
        PromptText = message.Content;
        ReplaceReferencedChats(message.ReferencedChats);
        FocusComposerAtEndRequested?.Invoke();
    }

    /// <summary>Ends an edit of one of the user's bubbles: the composer gets back the draft it held before.</summary>
    private void EndCompanionEdit()
    {
        if (CompanionEditingMessage is null)
            return;

        CompanionEditingMessage = null;
        PromptText = _draftBeforeCompanionEdit ?? "";
        _draftBeforeCompanionEdit = null;
        ReplaceReferencedChats(_referencesBeforeCompanionEdit);
        _referencesBeforeCompanionEdit = null;
    }

    private static void CopyCompanionText(string text) => _ = ClipboardHelper.CopyTextAsync(text);

    /// <summary>The header asks to change the companion's name and face.</summary>
    public event Action? CompanionProfileEditRequested;

    /// <summary>The header asks for My Lumi's settings.</summary>
    public event Action? CompanionSettingsRequested;

    [RelayCommand]
    private void EditCompanionProfile() => CompanionProfileEditRequested?.Invoke();

    [RelayCommand]
    private void OpenCompanionSettings() => CompanionSettingsRequested?.Invoke();

    [RelayCommand]
    private void CancelCompanionEdit()
    {
        if (CompanionEditingMessage is null)
            return;

        EndCompanionEdit();
        FocusComposerRequested?.Invoke();
    }

    /// <summary>
    /// Sends an edit made in the composer. A message Lumi has not taken yet is simply changed; one it has
    /// read is changed in place and Lumi is told, steering what it is doing or starting a turn of its own.
    /// </summary>
    private async Task SendCompanionEditAsync()
    {
        if (CompanionEditingMessage is not { } message || CurrentChat is not { IsCompanion: true } chat)
            return;

        var edited = PromptText?.Trim() ?? "";
        var references = PeekReferencedChats(edited) ?? [];
        EndCompanionEdit();
        await ApplyCompanionEditAsync(chat, message, edited, references);
    }

    /// <summary>
    /// Changes one of the user's messages in My Lumi in place, from this composer or a phone: My Lumi's
    /// conversation is never rewound and sent again, as an ordinary chat's edit is.
    /// </summary>
    internal async Task ApplyCompanionEditAsync(
        Chat chat, ChatMessage message, string edited, List<ChatReference>? references = null)
    {
        var previous = message.Content;
        references ??= message.ReferencedChats?.Where(reference => reference.IsInPrompt(edited)).ToList() ?? [];
        if (edited.Length == 0 || (string.Equals(edited, previous.Trim(), StringComparison.Ordinal)
            && (message.ReferencedChats ?? []).Select(reference => (reference.ChatId, reference.InlineText))
                .SequenceEqual(references.Select(reference => (reference.ChatId, reference.InlineText)))))
            return;

        message.Content = edited;
        message.ReferencedChats = references.Count > 0 ? references : null;
        message.EditedAt = DateTimeOffset.Now;
        Messages.FirstOrDefault(candidate => ReferenceEquals(candidate.Message, message))?.NotifyContentChanged();
        RefreshCompanionBubbles(message, edited);
        QueueSaveChat(chat, saveIndex: false);

        // Still waiting to be delivered: the new text is what goes.
        if (message.SteerDelivery == MessageSteerState.Queued)
            return;

        await SendCompanionEventAsync(chat, MyLumiPrompt.BuildEditNote(previous, edited),
            referencedChats: message.ReferencedChats);
    }

    /// <summary>
    /// Tells the companion something the user did not type (its greeting cue, an edit): into the turn it is
    /// working on, or as a turn of its own. It shows in no bubble. A cue that asks Lumi to speak
    /// (<paramref name="expectsReply"/>, its hello) shows it typing at once, rather than once its words stream.
    /// </summary>
    internal async Task SendCompanionEventAsync(
        Chat chat, string prompt, bool expectsReply = false, List<ChatReference>? referencedChats = null)
    {
        try
        {
            if (CurrentChat?.Id == chat.Id && IsChatRuntimeActive(chat.Id))
            {
                await SteerExternalMessageAsync(chat, prompt, CompanionText.EventAuthor, referencedChats: referencedChats);
                ExpectCompanionReply(chat, expectsReply);
                return;
            }

            // Accepted means the cue is in the transcript and the turn has begun, before its session is set up.
            var result = await StartExternalMessageAsync(chat, prompt, CompanionText.EventAuthor,
                referencedChats: referencedChats);
            if (!result.Accepted)
                System.Diagnostics.Trace.TraceWarning($"[MyLumi] Event not delivered: {result.Error}");
            else
                ExpectCompanionReply(chat, expectsReply);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning($"[MyLumi] Event not delivered: {ex.Message}");
        }
    }

    private void ExpectCompanionReply(Chat chat, bool expectsReply)
    {
        if (expectsReply && CurrentChat?.Id == chat.Id)
            _transcriptBuilder.ExpectCompanionReply();
    }

    /// <summary>The reactions the user gave since their last message, told with whatever reaches the companion next; taken once.</summary>
    private string TakeCompanionNotes(Chat? chat)
    {
        if (chat is not { IsCompanion: true } || !CompanionNotes.Remove(chat.Id, out var notes) || notes.Count == 0)
            return "";

        return string.Join("\n", notes);
    }

    // How much of its chat the companion takes along to a new session, and how far back to look for that among its work.
    private const int CompanionHandoverMessages = 40;
    private const int CompanionHandoverRows = 200;

    /// <summary>
    /// The latest bubbles, for a session that starts without the old one's history. The chat goes back for months, and what
    /// matters of that is in its memories. Its work on an answer, and the cues it got, stay out.
    /// </summary>
    private async Task<List<ChatMessage>> ReadCompanionHandoverAsync(Chat chat, List<ChatMessage> tailContext, CancellationToken ct)
    {
        var recent = await _dataStore.ReadRecentChatMessagesAsync(chat, chat.Messages.Count + CompanionHandoverRows, cancellationToken: ct);
        return [.. recent.Except(chat.Messages).Concat(tailContext)
            .Select(static message => (Message: message, Text: CompanionText.ShownText(message))).Where(static shown => shown.Text is not null)
            .TakeLast(CompanionHandoverMessages)
            .Select(static shown => shown.Message.Role == "tool" ? new ChatMessage { Role = "assistant", Content = shown.Text! } : shown.Message)];
    }

    // How often, at most, the companion hears what has been happening across Lumi, and how many chats it hears of.
    private static readonly TimeSpan CompanionDigestInterval = TimeSpan.FromMinutes(20);
    private const int CompanionDigestChats = 10;

    /// <summary>
    /// What has been happening across Lumi since the companion last heard — the chats active since then, how they
    /// stand, which it started, and the brief across projects when the curator rewrote it — so it knows what the
    /// user is up to. Its session lives for weeks, so the brief its prompt started with goes stale. At most every
    /// <see cref="CompanionDigestInterval"/>, and only when something changed.
    /// </summary>
    internal string TakeCompanionDigest(Chat chat)
    {
        if (!chat.IsCompanion)
            return "";

        var settings = _dataStore.Data.Settings.MyLumi;
        var now = DateTimeOffset.Now;
        if (settings.LastDigestAt is { } last && now - last < CompanionDigestInterval)
            return "";

        var since = settings.LastDigestAt ?? now.AddDays(-1);
        var startedHere = _dataStore.SnapshotBackgroundJobs()
            .Where(job => job.ChatId == chat.Id && job.SourceChatId is not null)
            .Select(job => job.SourceChatId!.Value)
            .ToHashSet();
        var projects = _dataStore.Data.Projects.ToDictionary(project => project.Id, project => project.Name);
        var recent = _dataStore.Data.Chats.ToArray()
            .Where(other => !other.IsCompanion
                            && other.UpdatedAt > since
                            && (other.MessageCount > 0 || other.Messages.Count > 0))
            .OrderByDescending(other => other.UpdatedAt)
            .Take(CompanionDigestChats)
            .Select(other => new MyLumiPrompt.DigestChat(
                other.Id,
                other.Title,
                other.ProjectId is { } projectId && projects.TryGetValue(projectId, out var project) ? project : null,
                MyLumiPrompt.DescribeChatState(other),
                startedHere.Contains(other.Id)))
            .ToList();
        // The first note leaves the brief to the prompt the session started with; later ones bring a rewritten one.
        var brief = settings.LastDigestAt is not null && _dataStore.Data.Settings.EnableDailyBriefs
            ? _dataStore.Data.Briefs.ToArray().FirstOrDefault(item => item.ProjectId is null && item.UpdatedAt > since)
            : null;

        var digest = MyLumiPrompt.BuildActivityDigest(recent, brief, since);
        if (digest.Length == 0)
            return "";

        settings.LastDigestAt = now;
        _ = _dataStore.SaveAsync();
        return digest;
    }

    private bool IsCompanionChatId(Guid chatId)
        => _dataStore.Data.Chats.Find(chat => chat.Id == chatId)?.IsCompanion == true;

    /// <summary>
    /// Has a chat the companion handed work to wake it when that chat goes quiet or fails, so it can tell the user how
    /// the work went without being asked: a one-shot chat-event job, resumed if the chat had one. Called once the message
    /// starts its turn in that chat, past every check its send makes (on the UI thread, before the turn can end, since a
    /// chat's end only wakes the jobs present then). Returns whether the companion now follows the chat, and the change to
    /// save when the job had to be added or resumed.
    /// </summary>
    private (bool Following, FeatureChangeResult? Change) FollowDelegatedChat(
        Guid companionChatId, Guid workerChatId, string? workerTitle)
    {
        var title = string.IsNullOrWhiteSpace(workerTitle) ? workerChatId.ToString("N")[..8] : workerTitle.Trim();
        var existing = _dataStore.SnapshotBackgroundJobs().FirstOrDefault(job =>
            job.ChatId == companionChatId
            && job.SourceChatId == workerChatId
            && job.TriggerType == BackgroundJobTriggerTypes.ChatEvent);
        if (existing is { IsEnabled: true })
            return (true, null);

        var result = existing is not null
            ? FeatureManager.ManageJobs("resume", existing.Id.ToString())
            : FeatureManager.ManageJobs(
                "create",
                // Stored job data stays canonical: the Jobs page shows it, and the model reads it back.
                name: string.Format(CultureInfo.InvariantCulture, Loc.GetEnglish(nameof(Loc.MyLumi_FollowJobName)),
                    title, workerChatId.ToString("N")[..4]),
                description: string.Format(CultureInfo.InvariantCulture,
                    Loc.GetEnglish(nameof(Loc.MyLumi_FollowJobDescription)), title),
                prompt: MyLumiPrompt.BuildReportBackCue(title, workerChatId),
                chatIdentifier: companionChatId.ToString(),
                triggerType: BackgroundJobTriggerTypes.ChatEvent,
                isTemporary: true,
                defaultChatId: companionChatId,
                sourceChatIdentifier: workerChatId.ToString(),
                // A chat that fails is as much worth reporting as one that finishes.
                chatEventTypes: ["idle", "error"]);
        return result.DataChanged ? (true, result) : (false, null);
    }

    /// <summary>What the companion is told once it follows a chat it handed work to.</summary>
    private const string FollowNote =
        "\n\nYou'll be woken when that chat finishes, so you can tell the user how it went. Let them know you're on it, then end your turn.";
}
