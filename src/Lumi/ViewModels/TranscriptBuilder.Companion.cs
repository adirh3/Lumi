using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Lumi.Services;
using Lumi.Services.MyLumi;

namespace Lumi.ViewModels;

/// <summary>
/// My Lumi's transcript: a chat of bubbles. The user's messages and Lumi's replies (and the messages it
/// sends with <c>send_message</c> while it works) become bubbles; everything else the session does —
/// reasoning, tool calls, words written alongside them — stays out of the conversation. A reminder or
/// a finished chat that woke Lumi is a quiet line between them.
/// </summary>
public partial class TranscriptBuilder
{
    private readonly CompanionBubbleActions? _companionActions;

    /// <summary>
    /// The chat this builder lays out is My Lumi's: bubbles instead of turns. Whoever gives the builder its chat sets
    /// it: a surface's own builder as the chat it shows changes (before anything of that chat is laid out, a new chat's
    /// first message included), a builder of an older exchange for the chat it reads, whatever is shown meanwhile.
    /// </summary>
    internal bool IsCompanionChat { get; set; }
    // Which side the last bubble was on, so a bubble that follows its own side tucks in; null after
    // anything that is not a bubble.
    private bool? _lastBubbleOutgoing;
    // Lumi is composing: from a message the user sent until Lumi's reply (or a message it sends while it
    // works) arrives, and again once the words of a reply start to stream. A turn a reminder or an event
    // started is quiet until then, since Lumi may decide to say nothing. The dots show only once Lumi has
    // seen the user's message, as a person's would.
    private bool _companionComposing;
    private readonly HashSet<string> _companionRunningTools = new(StringComparer.Ordinal);
    private readonly List<CompanionBubbleItem> _companionBubbles = [];

    // Calls every turn makes on its way (stating its intent, ticking its plan): not work worth "checking…".
    private static readonly HashSet<string> CompanionBookkeepingTools = new(StringComparer.Ordinal)
    {
        "report_intent", "task_complete", "update_todo", "manage_todo_list", "fetch_skill", "announce_file",
    };

    // A pause this long between the user's messages (or Lumi's wakes) puts the time over the next one.
    private static readonly TimeSpan CompanionTimeGap = TimeSpan.FromMinutes(30);

    private static readonly HashSet<string> CompanionImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    // When the exchange before this one started, for the gap that puts a time over the next item.
    private DateTimeOffset? _companionPreviousExchangeAt;
    private string? _pendingCompanionTimeHeader;
    // The user's newest bubble while nothing has answered it: it says how far it got.
    private CompanionBubbleItem? _companionReceiptBubble;
    private readonly HashSet<string> _shownCompanionCards = new(StringComparer.Ordinal);
    private readonly HashSet<string> _shownCompanionDeliverables = new(StringComparer.Ordinal);

    /// <summary>
    /// The chat's own builder, which follows the live tail: only it says how far the user's newest message got.
    /// An older exchange built on its own never shows a receipt.
    /// </summary>
    internal bool FollowsLiveTail { get; set; }

    /// <summary>True while this builder lays out My Lumi's bubbles.</summary>
    internal bool IsCompanionMode => IsCompanionChat;

    /// <summary>Lumi is working on something (a tool, a background agent) rather than writing.</summary>
    internal bool HasRunningCompanionWork => _companionRunningTools.Count > 0;

    /// <summary>The typing bubble is showing.</summary>
    internal bool IsCompanionTypingShown => IsCompanionChat && _typingIndicator is { IsItemVisible: true };

    /// <summary>Raised when what Lumi looks like it is doing changes: typing, checking, or neither.</summary>
    internal event Action? CompanionActivityChanged;

    private void ResetCompanionState()
    {
        foreach (var bubble in _companionBubbles)
            bubble.Detach();
        _companionBubbles.Clear();
        _lastBubbleOutgoing = null;
        _companionComposing = false;
        _companionRunningTools.Clear();
        _companionPreviousExchangeAt = null;
        _pendingCompanionTimeHeader = null;
        _companionReceiptBubble = null;
        _shownCompanionCards.Clear();
        _shownCompanionDeliverables.Clear();
        CompanionActivityChanged?.Invoke();
    }

    /// <summary>Where a build that starts mid-chat picks up: when the exchange before it started.</summary>
    private void ApplyCompanionSeed(TranscriptSeed seed) => _companionPreviousExchangeAt = seed.PreviousExchangeAt;

    // Messages that moved to the stored history: their bubbles stay on screen, the history's to keep or let go.
    private void ForgetCompanionMessages(HashSet<Guid> messageIds)
    {
        _companionBubbles.RemoveAll(bubble => messageIds.Contains(bubble.Message.Id));
        if (_companionReceiptBubble is { } receipt && messageIds.Contains(receipt.Message.Id))
            _companionReceiptBubble = null;
    }

    private void ProcessCompanionMessage(ChatMessageViewModel msgVm)
    {
        var message = msgVm.Message;
        switch (msgVm.Role)
        {
            case "user":
                FinalizeCurrentTurn();
                _requestedAt = message.Timestamp;
                NoteCompanionExchange(message.Timestamp);
                if (JobWakeItem.IsJobWakeMessage(msgVm))
                {
                    _companionComposing = false;
                    _lastBubbleOutgoing = null;
                    var wake = new CompanionEventItem(msgVm, _openJobAction, _openChatAction);
                    TakeCompanionTimeHeader(wake);
                    AppendToCurrentTurn(wake, TurnStableIdFor($"companion-event:{message.Id}"));
                    FinalizeCurrentTurn();
                    UpdateCompanionTyping();
                    return;
                }

                if (string.Equals(message.Author, CompanionText.EventAuthor, StringComparison.Ordinal))
                {
                    _companionComposing = false;
                    UpdateCompanionTyping();
                    return;
                }

                // Another chat wrote to Lumi (one it started, reporting back): Lumi relays it, so it reads as a quiet
                // line, never as the user's words.
                if (Lumi.Remote.Protocol.RemoteChatSender.TitleOf(message.Author) is { } sender)
                {
                    _companionComposing = false;
                    _lastBubbleOutgoing = null;
                    var update = new CompanionEventItem(message, sender,
                        MessageSenderItem.Of(message, _dataStore.Data, _openChatAction));
                    TakeCompanionTimeHeader(update);
                    AppendToCurrentTurn(update, TurnStableIdFor($"companion-event:{message.Id}"));
                    FinalizeCurrentTurn();
                    UpdateCompanionTyping();
                    return;
                }

                if (message.InteractionReceipt is not null)
                {
                    _lastBubbleOutgoing = null;
                    _companionComposing = true;
                    AppendToCurrentTurn(new InteractionReceiptItem(message), TurnStableIdFor($"message:{message.Id}"));
                }
                else
                {
                    AppendCompanionBubbles(msgVm, [msgVm.Content], isOutgoing: true);
                }

                FinalizeCurrentTurn();
                UpdateCompanionTyping();
                return;

            case "assistant":
                MarkCompanionSeen();
                if (!msgVm.IsStreaming)
                {
                    ShowCompanionReply(msgVm);
                    return;
                }

                // A reply shows once it is whole, the way a person's message arrives; until then the
                // typing bubble stands in for it, from its first words.
                NoteCompanionWords(msgVm.Content);
                PropertyChangedEventHandler? handler = null;
                handler = (_, args) =>
                {
                    if (args.PropertyName == nameof(ChatMessageViewModel.Content) && msgVm.IsStreaming)
                    {
                        NoteCompanionWords(msgVm.Content);
                        return;
                    }

                    if (args.PropertyName != nameof(ChatMessageViewModel.IsStreaming) || msgVm.IsStreaming)
                        return;
                    msgVm.PropertyChanged -= handler;
                    RemovePendingHandler(msgVm, handler);
                    ShowCompanionReply(msgVm);
                };
                msgVm.PropertyChanged += handler;
                _pendingToolHandlers.Add((msgVm, handler));
                return;

            case "tool":
                MarkCompanionSeen();
                ProcessCompanionTool(msgVm);
                return;

            case "error":
                _lastBubbleOutgoing = null;
                AppendToCurrentTurn(new ErrorMessageItem(msgVm, showTimestamps: false), TurnStableIdFor($"message:{message.Id}"));
                return;
        }
    }

    private void ShowCompanionReply(ChatMessageViewModel msgVm)
    {
        // Words written alongside tool calls are the session working, not a message to the user: Lumi
        // says those with send_message.
        if (msgVm.Message.IsProgress == true)
            return;

        var parts = CompanionText.SplitIntoBubbles(msgVm.Content);
        if (parts.Count > 0)
            AppendCompanionBubbles(msgVm, parts, isOutgoing: false);
    }

    private void ProcessCompanionTool(ChatMessageViewModel msgVm)
    {
        switch (msgVm.ToolName)
        {
            case CompanionText.SendMessageTool:
                var text = CompanionText.ReadSendMessageText(msgVm.Content);
                var parts = CompanionText.SplitIntoBubbles(text);
                if (parts.Count > 0)
                    AppendCompanionBubbles(msgVm, parts, isOutgoing: false);
                return;

            case CompanionText.ReactTool:
                // The reaction lives on the message it reacts to; the tool call itself shows nothing.
                return;

            case "ask_question" or "ask_input":
                _lastBubbleOutgoing = null;
                EndCompanionReceipt();
                ProcessToolMessage(msgVm, showToolCalls: false, showTimestamps: false);
                return;
        }

        // A sub-agent's steps are its own work, never part of the conversation.
        if (msgVm.Message.ParentToolCallId is not null)
            return;

        TryShowCompanionChatCard(msgVm);
        if (IsTerminalToolStatus(msgVm.ToolStatus))
        {
            TryShowCompanionDeliverables(msgVm);
            return;
        }

        var toolCallId = msgVm.Message.ToolCallId;
        var tracked = (!IsRebuildingTranscript || _rebuildingLiveSession)
                      && toolCallId is { Length: > 0 }
                      && !(msgVm.ToolName is { } toolName && CompanionBookkeepingTools.Contains(toolName));
        if (tracked)
        {
            _companionRunningTools.Add(toolCallId!);
            UpdateCompanionTyping();
        }

        PropertyChangedEventHandler? handler = null;
        handler = (_, args) =>
        {
            if (args.PropertyName != nameof(ChatMessageViewModel.ToolStatus) || !IsTerminalToolStatus(msgVm.ToolStatus))
                return;
            msgVm.PropertyChanged -= handler;
            RemovePendingHandler(msgVm, handler);
            if (tracked && _companionRunningTools.Remove(toolCallId!))
                UpdateCompanionTyping();
            TryShowCompanionDeliverables(msgVm);
        };
        msgVm.PropertyChanged += handler;
        _pendingToolHandlers.Add((msgVm, handler));
    }

    /// <summary>
    /// A chat Lumi started or handed work to shows as a card in the conversation, once the call has linked it
    /// (the link lands just after the call returns).
    /// </summary>
    private void TryShowCompanionChatCard(ChatMessageViewModel msgVm)
    {
        if (msgVm.ToolName != "manage_chats")
            return;

        if (msgVm.LinkedChatId is { } linked)
        {
            AppendCompanionChatCard(msgVm, linked);
            return;
        }

        if (IsTerminalToolStatus(msgVm.ToolStatus) && IsRebuildingTranscript)
            return;

        PropertyChangedEventHandler? handler = null;
        handler = (_, args) =>
        {
            if (args.PropertyName != nameof(ChatMessageViewModel.LinkedChatId) || msgVm.LinkedChatId is not { } chatId)
                return;
            msgVm.PropertyChanged -= handler;
            RemovePendingHandler(msgVm, handler);
            AppendCompanionChatCard(msgVm, chatId);
        };
        msgVm.PropertyChanged += handler;
        _pendingToolHandlers.Add((msgVm, handler));
    }

    private void AppendCompanionChatCard(ChatMessageViewModel msgVm, Guid chatId)
    {
        var key = msgVm.Message.ToolCallId ?? msgVm.Message.Id.ToString();
        if (!_shownCompanionCards.Add(key))
            return;

        var card = new CompanionChatCardItem(
            chatId,
            msgVm.Message.LinkedChatTitle,
            _dataStore.Data.Chats.Find(chat => chat.Id == chatId),
            isContinuation: _lastBubbleOutgoing == false,
            _openChatAction,
            $"companion-chat:{key}");
        TakeCompanionTimeHeader(card);
        EndCompanionReceipt();
        AppendToCurrentTurn(card, TurnStableIdFor($"companion-chat:{key}"));
        _lastBubbleOutgoing = false;
    }

    /// <summary>
    /// What a finished call shared with the user shows as a message of its own: a picture as the picture, any other
    /// file as its attachment. A picture it generated shows when it puts it in its words, as in any chat, so one made
    /// along the way stays out and the one it shares shows once.
    /// </summary>
    private void TryShowCompanionDeliverables(ChatMessageViewModel msgVm)
    {
        if (msgVm.ToolStatus != "Completed"
            || msgVm.ToolName != "announce_file"
            || ToolDisplayHelper.ExtractJsonField(msgVm.Content, "filePath") is not { Length: > 0 } announced
            || !System.IO.Path.IsPathFullyQualified(announced))
        {
            return;
        }

        var key = msgVm.Message.ToolCallId ?? msgVm.Message.Id.ToString();
        if (!_shownCompanionDeliverables.Add(key))
            return;

        if (CompanionImageExtensions.Contains(System.IO.Path.GetExtension(announced)))
            AppendCompanionBubbles(msgVm, [CompanionText.ImageMarkdown(announced)], isOutgoing: false);
        else
            AppendCompanionBubbles(msgVm, [""], isOutgoing: false, sharedFiles: [announced]);
    }

    private void AppendCompanionBubbles(
        ChatMessageViewModel msgVm,
        IReadOnlyList<string> parts,
        bool isOutgoing,
        IReadOnlyList<string>? sharedFiles = null)
    {
        var playsEntrance = !IsRebuildingTranscript && _dataStore.Data.Settings.ShowAnimations;
        CompanionBubbleItem? last = null;
        for (var part = 0; part < parts.Count; part++)
        {
            var isLastPart = part == parts.Count - 1;
            var item = new CompanionBubbleItem(
                msgVm,
                parts[part],
                isOutgoing,
                part,
                isLastPart,
                isContinuation: part > 0 || _lastBubbleOutgoing == isOutgoing,
                isSeen: IsRebuildingTranscript,
                playsEntrance,
                _companionActions,
                isLastPart ? sharedFiles : null);
            if (part == 0)
                TakeCompanionTimeHeader(item);
            _companionBubbles.Add(item);
            AppendToCurrentTurn(item, TurnStableIdFor($"companion:{msgVm.Message.Id}"));
            last = item;
        }

        _lastBubbleOutgoing = isOutgoing;
        EndCompanionReceipt();
        if (isOutgoing && FollowsLiveTail && last is not null)
        {
            last.ShowsDelivery = true;
            _companionReceiptBubble = last;
        }

        // The user's message is waiting for an answer; Lumi's message is the answer, until it writes again.
        _companionComposing = isOutgoing;
        if (!IsRebuildingTranscript)
            UpdateCompanionTyping();
    }

    // A user-role message starts an exchange: after a pause, or on another day, its first item carries the time.
    private void NoteCompanionExchange(DateTimeOffset at)
    {
        _pendingCompanionTimeHeader = StartsAfterPause(at, _companionPreviousExchangeAt)
            ? CompanionTranscriptItem.FormatTimeHeader(at)
            : null;
        _companionPreviousExchangeAt = at;
    }

    /// <summary>True when an exchange at <paramref name="at"/> carries the time: the first one, one on another day, or one after a pause.</summary>
    internal static bool StartsAfterPause(DateTimeOffset at, DateTimeOffset? previous)
        => previous is not { } before
           || at.ToLocalTime().Date != before.ToLocalTime().Date
           || at - before >= CompanionTimeGap;

    private void TakeCompanionTimeHeader(CompanionTranscriptItem item)
    {
        if (_pendingCompanionTimeHeader is null)
            return;
        item.TimeHeader = _pendingCompanionTimeHeader;
        _pendingCompanionTimeHeader = null;
    }

    // Lumi answered: the user's message no longer needs to say how far it got.
    private void EndCompanionReceipt()
    {
        if (_companionReceiptBubble is null)
            return;
        _companionReceiptBubble.ShowsDelivery = false;
        _companionReceiptBubble = null;
    }

    /// <summary>The model has the user's messages: their ticks turn to seen, and Lumi may start typing.</summary>
    internal void MarkCompanionSeen()
    {
        var changed = false;
        for (var index = _companionBubbles.Count - 1; index >= 0; index--)
        {
            var bubble = _companionBubbles[index];
            if (!bubble.IsOutgoing)
                continue;
            if (bubble.Delivery == StrataTheme.Controls.StrataBubbleDelivery.Seen)
                break;
            bubble.MarkSeen();
            changed = true;
        }

        if (changed)
            UpdateCompanionTyping();
    }

    // Words of a reply are streaming. Ones that could still turn out to be the silence marker don't count,
    // or Lumi would look like typing before choosing to say nothing.
    private void NoteCompanionWords(string? streamed)
    {
        if (_companionComposing || string.IsNullOrWhiteSpace(streamed))
            return;

        var start = streamed.Trim().TrimStart('`', '*', '_');
        if (start.Length <= CompanionText.SilenceMarker.Length
            && CompanionText.SilenceMarker.StartsWith(start, StringComparison.OrdinalIgnoreCase))
            return;
        if (CompanionText.IsSilence(streamed))
            return;

        _companionComposing = true;
        UpdateCompanionTyping();
    }

    /// <summary>
    /// Lumi was asked to speak (its hello): it looks like typing from now until its words land, instead of from its
    /// first streamed words. A cue alone doesn't do this, since Lumi may answer an edit with silence.
    /// </summary>
    internal void ExpectCompanionReply()
    {
        if (!IsCompanionChat || _companionComposing)
            return;
        _companionComposing = true;
        UpdateCompanionTyping();
    }

    private bool IsLatestOutgoingSeen()
    {
        for (var index = _companionBubbles.Count - 1; index >= 0; index--)
        {
            if (_companionBubbles[index].IsOutgoing)
                return _companionBubbles[index].Delivery == StrataTheme.Controls.StrataBubbleDelivery.Seen;
        }

        return true;
    }

    private void UpdateCompanionTyping()
    {
        if (IsCompanionChat && _typingIndicator is { } typing)
            typing.IsItemVisible = _companionComposing && IsLatestOutgoingSeen();

        CompanionActivityChanged?.Invoke();
    }
}
