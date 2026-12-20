using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

/// <summary>A pinned message as the Workspace's "Pinned" section lists it.</summary>
public sealed class PinnedMessageItem
{
    public PinnedMessageItem(PinnedMessage pin, IRelayCommand<Guid> jump, IRelayCommand<Guid> unpin)
    {
        MessageId = pin.MessageId;
        Author = pin.Role == "user" ? Loc.Author_You : Loc.Author_Lumi;
        Preview = string.IsNullOrWhiteSpace(pin.Preview) ? "…" : pin.Preview;
        PinnedAt = pin.PinnedAt;
        JumpCommand = jump;
        UnpinCommand = unpin;
    }

    public Guid MessageId { get; }
    public string Author { get; }
    public string Preview { get; }
    public DateTimeOffset PinnedAt { get; }
    public IRelayCommand<Guid> JumpCommand { get; }
    public IRelayCommand<Guid> UnpinCommand { get; }
}

public partial class ChatViewModel
{
    private TranscriptMessageActions? _messageActions;

    /// <summary>Pin and Unpin on the transcript's messages.</summary>
    private TranscriptMessageActions MessageActions => _messageActions ??= new TranscriptMessageActions(
        isPinned: id => CurrentChat is { } chat && MessagePins.IsPinned(chat, id),
        togglePin: TogglePinMessage);

    /// <summary>Pins the message, or unpins it when it already is.</summary>
    internal void TogglePinMessage(Guid messageId)
    {
        if (CurrentChat is not { } chat)
            return;

        var wasPinned = MessagePins.IsPinned(chat, messageId);
        if (EnumerateShownMessages(chat).FirstOrDefault(m => m.Id == messageId) is { } message)
            MessagePins.Toggle(chat, message, DateTimeOffset.Now);
        else
            MessagePins.Remove(chat, messageId);
        if (MessagePins.IsPinned(chat, messageId) != wasPinned)
            SavePins(chat);
    }

    [RelayCommand]
    private void JumpToPinnedMessage(Guid messageId)
    {
        if (CurrentChat is { } chat && MessagePins.IsPinned(chat, messageId))
            RequestMessageJump(messageId);
    }

    [RelayCommand]
    private void UnpinMessage(Guid messageId)
    {
        if (CurrentChat is { } chat && MessagePins.Remove(chat, messageId))
            SavePins(chat);
    }

    /// <summary>
    /// A jump found no such message. A pinned one is gone (its turn was edited away, for instance), so its pin is
    /// dropped and the reader told why nothing happened.
    /// </summary>
    internal void OnMessageJumpMissed(Guid messageId)
    {
        if (CurrentChat is not { } chat || !MessagePins.Remove(chat, messageId))
            return;
        SavePins(chat);
        StatusText = Loc.Chat_PinnedMessageGone;
    }

    private void SavePins(Chat chat)
    {
        _dataStore.MarkChatChanged(chat);
        _ = _dataStore.SaveAsync();
        RefreshPinnedMessages();
    }

    /// <summary>
    /// Drops the pins on messages an edit just cut away; the resent turn's save writes the change. Returns whether any
    /// pin was dropped.
    /// </summary>
    private bool DropCutPins(Chat chat, IEnumerable<Guid> cutMessageIds)
    {
        if (!MessagePins.RemoveAll(chat, cutMessageIds))
            return false;
        if (ReferenceEquals(CurrentChat, chat))
            RefreshPinnedMessages();
        return true;
    }

    /// <summary>
    /// After stored history was cut, drops the pins whose message no longer exists. A lookup that fails keeps its pin;
    /// jumping to it later removes it then.
    /// </summary>
    private async Task DropPinsCutFromHistoryAsync(Chat chat)
    {
        if (chat.PinnedMessages.Count == 0)
            return;

        var gone = new List<Guid>();
        foreach (var pin in chat.PinnedMessages.ToList())
        {
            try
            {
                if (await _dataStore.FindChatMessageAsync(chat, pin.MessageId) is null)
                    gone.Add(pin.MessageId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.TraceWarning("[Chat] Could not check a pinned message after cutting history: {0}", ex.Message);
            }
        }
        DropCutPins(chat, gone);
    }

    /// <summary>
    /// Rebuilds the Workspace's pinned section from the current chat (newest pin first, like every other section) and
    /// marks the transcript's pinned messages.
    /// </summary>
    private void RefreshPinnedMessages()
    {
        var pins = CurrentChat?.PinnedMessages ?? [];
        WorkspacePinned.SetItems(Enumerable.Reverse(pins)
            .Select(pin => new PinnedMessageItem(pin, JumpToPinnedMessageCommand, UnpinMessageCommand))
            .ToList());
        NotifyWorkspaceVisibilityChanged();
        WorkspaceContentChanged?.Invoke();

        foreach (var host in TranscriptTurns
                     .SelectMany(static turn => turn.EnumerateItems())
                     .OfType<IMessageActionsHost>())
        {
            host.IsPinned = MessageActions.IsPinned(host.MessageId);
        }
    }
}
