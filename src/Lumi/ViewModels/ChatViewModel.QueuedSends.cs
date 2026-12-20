using System.Collections;
using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.UI;
using StrataTheme.Controls;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

/// <summary>A message queued to be sent once Lumi's reply finishes, shown above the composer.</summary>
public sealed partial class QueuedSendItem : ObservableObject, IQueuedSend
{
    internal QueuedSendItem(ChatMessage message, ChatViewModel owner)
    {
        Message = message;
        CanSteerNow = message.RunOptions == ChatRunOptions.None && owner.SelectedCapabilities.CanSteer;
        Text = string.Join(' ', message.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        // A message sent with comments alone shows what it carries.
        if (Text.Length == 0 && message.Comments is { Count: > 0 } comments)
            Text = MessageCommentFormatter.DescribeCount(comments.Count);
        SteerNowCommand = new AsyncRelayCommand(() => owner.SteerQueuedSendNowAsync(message));
        EditCommand = new RelayCommand(() => owner.EditQueuedSend(message));
        RemoveCommand = new RelayCommand(() => owner.RemoveQueuedSend(message));
    }

    internal ChatMessage Message { get; }

    /// <summary>The message on one line.</summary>
    public string Text { get; }

    /// <summary>Its place in the queue, from 1: the order the messages will be sent in.</summary>
    [ObservableProperty]
    private int _position;

    public int AttachmentCount => Message.Attachments.Count;

    public bool HasAttachments => AttachmentCount > 0;
    public bool CanSteerNow { get; }

    public IAsyncRelayCommand SteerNowCommand { get; }

    public IRelayCommand EditCommand { get; }

    public IRelayCommand RemoveCommand { get; }

    bool IQueuedSend.IsPending => false;
    ICommand IQueuedSend.SteerNowCommand => SteerNowCommand;
    ICommand IQueuedSend.EditCommand => EditCommand;
    ICommand IQueuedSend.RemoveCommand => RemoveCommand;
}

public partial class ChatViewModel : IQueuedSends
{
    /// <summary>The current chat's queued messages, oldest first.</summary>
    public ObservableCollection<QueuedSendItem> QueuedSends { get; } = [];
    ICollection IQueuedSends.QueuedSends => QueuedSends;

    public bool HasQueuedSends => QueuedSends.Count > 0;

    public string QueuedSendActionLabel => ComposerWords.QueuedSendAction(IsBusy);
    public string? QueuedSendActionHelp => ComposerWords.QueuedSendActionHelp(IsBusy);

    /// <summary>
    /// Queues the draft to be sent after the reply Lumi is writing, instead of steering it into that reply.
    /// When nothing is running it is an ordinary send.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task QueueMessage()
    {
        if (!await FinishVoiceBeforeSendAsync() || _editingUserMessage is not null || !TryTakeStrategyCommand())
            return;

        var prompt = PromptText?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(prompt) && !(CurrentChat is { } draftChat && HasPendingCommentsFor(draftChat.Id)))
            return;

        // A paused chat already holds every send until it resumes.
        if (CurrentChat is not { } chat
            || chat.IsPaused
            || !HasWorkSendsWaitFor(chat.Id)
            || CanStartTurnOnReadySession(chat))
        {
            await SendMessageCore(prompt, consumeComposerPrompt: true);
            return;
        }

        if (BlockSendForByokOnly(chat, ResolveSelectedModelForChat(chat), prompt, consumeComposerPrompt: true))
            return;
        if (BlockComposerResearchForModel(chat, DraftRunOptions, ResolveSelectedModelForChat(chat)))
            return;

        QueueComposerDraftAfterReply(chat, prompt);
    }

    private void QueueComposerDraftAfterReply(Chat chat, string prompt)
    {
        var message = BuildQueuedSend(chat, prompt, runOptions: TakeDraftRunOptions());
        if (message is null)
            return;

        PromptText = "";
        _chatDrafts.Remove(chat.Id);
        AddWaitingSend(chat, message);
    }

    private void AddWaitingSend(Chat chat, ChatMessage message)
    {
        chat.WaitingSends.Add(message);
        SaveWaitingSends(chat);
    }

    private void SaveWaitingSends(Chat chat)
    {
        chat.NotifyQueueChanged();
        if (CurrentChat == chat)
            OnPropertyChanged(nameof(ShowContinuationStatus));
        if (_dataStore.Data.Settings.AutoSaveChats)
            QueueSaveChat(chat, saveIndex: false);
        SyncQueuedSends();
    }

    private void ApplyDelivery(Chat chat, ChatMessage message)
    {
        if (message.SenderChatId is not { } sender)
            return;
        if (ChatQueue.Inbox(_dataStore, chat, message, sender) is { } activity)
        {
            message.Activity = activity;
            message.RequiresFreshTurn = true;
        }
        else
            message.ReplyToSender = ConfigurationFor(chat)?.ReplyToSender?.Invoke(sender) == true;
    }

    private bool RestoreUnsubmittedInput(Chat chat, ChatMessage? message)
    {
        if (message is null || chat.PendingInputId != message.Id || HasUnfinishedSession(chat) || !chat.Messages.Contains(message))
            return false;

        RemoveQueuedBusySend(chat.Id, message);
        ChatQueue.Restore(chat, message);
        SaveWaitingSends(chat);
        return true;
    }

    // Cancelling a paused task drops its internal inputs, not drafts the person still wants to send.
    private bool DiscardPausedInputs(Chat chat)
    {
        var changed = chat.WaitingSends.RemoveAll(ChatQueue.IsAvailableActivity) > 0;
        if (changed)
            chat.NotifyQueueChanged();
        if (!_queuedBusySendPrompts.TryGetValue(chat.Id, out var held))
            return changed;
        foreach (var message in held.Where(static message => message.ReplyToSender || message.Activity is not null).ToArray())
        {
            held.Remove(message);
            MarkQueuedBusySendFailed(message);
            changed = true;
        }
        if (held.Count == 0)
            _queuedBusySendPrompts.Remove(chat.Id);
        return changed;
    }

    // Background inputs hold a session for delivery but never take precedence over the user.
    private bool HasLiveWaitingSends(Guid chatId, bool aheadOfUser = false)
        => CachedSession(chatId) is not null
           && _dataStore.FindChat(chatId) is { } chat && ChatQueue.Next(chat) is { } next
           && !HasUnfinishedSession(chat) && (!aheadOfUser || next.Activity is null);

    private bool HasPendingSends(Guid chatId)
        => _queuedBusySendPrompts.ContainsKey(chatId) || ChatQueue.Next(_dataStore.FindChat(chatId)) is not null;

    private bool HasPendingFollowUps(Chat chat)
        => chat.WaitingSends.Exists(ChatQueue.IsFollowUp)
           || _queuedBusySendPrompts.GetValueOrDefault(chat.Id)?.Exists(ChatQueue.IsFollowUp) == true;

    /// <summary>Takes the next queued turn and adds it to the end of the transcript, ready to send.</summary>
    private bool TryTakeWaitingSend(Chat chat, bool afterExplicitStop, out ChatMessage message)
    {
        message = null!;
        if (ChatQueue.Next(chat) is not { } next || (!afterExplicitStop && HasUnfinishedSession(chat))
            || !ChatQueue.IsFollowUp(next) && WaitsForSessionIdle(chat))
            return false;

        message = next;
        ChatQueue.Take(chat, message);
        EnterTranscript(chat, message);
        return true;
    }

    private void EnterTranscript(Chat chat, ChatMessage message)
    {
        message.Timestamp = DateTimeOffset.Now;
        message.SteerDelivery = MessageSteerState.Queued;
        message.CanSendNowWhenQueued = false;
        message.IsPendingPausedSend = chat.IsPaused;
        // Save the dequeue and the transcript append together.
        AddQueuedSendToTranscript(chat, message);
        SyncQueuedSends();
    }

    /// <summary>Only a follow-up can become a failed user message. Internal inputs wait for Resume.</summary>
    private void FailWaitingSends(Guid chatId)
    {
        if (_dataStore.Data.Chats.Find(chat => chat.Id == chatId) is not { } owner || HasUnfinishedSession(owner))
            return;

        foreach (var message in owner.WaitingSends.Where(ChatQueue.IsFollowUp).ToArray())
        {
            owner.WaitingSends.Remove(message);
            EnterTranscript(owner, message);
            MarkQueuedBusySendFailed(message);
        }
    }

    /// <summary>Drops a deleted chat's queued messages without writing them into it.</summary>
    private void DiscardWaitingSends(Guid chatId)
    {
        if (_dataStore.Data.Chats.Find(chat => chat.Id == chatId) is { WaitingSends.Count: > 0 } chat)
        {
            chat.WaitingSends.Clear();
            SyncQueuedSends();
        }
    }

    /// <summary>
    /// A paused chat holds its sends in the transcript, where they survive a restart; queued messages join
    /// that hold after the sends already deferred, the order they would have been sent in. Activities stay queued.
    /// </summary>
    private void HoldWaitingSendsForPause(Chat chat)
    {
        if (ChatQueue.Visible(chat).ToArray() is not { Length: > 0 } held)
            return;

        if (!_queuedBusySendPrompts.TryGetValue(chat.Id, out var deferred))
            _queuedBusySendPrompts[chat.Id] = deferred = [];

        foreach (var message in held)
        {
            chat.WaitingSends.Remove(message);
            EnterTranscript(chat, message);
            deferred.Add(message);
        }
    }

    internal void RemoveQueuedSend(ChatMessage message)
    {
        if (CurrentChat is { } chat && chat.WaitingSends.Remove(message))
            SaveWaitingSends(chat);
    }

    /// <summary>
    /// Takes a queued message back into the composer to change it. Whatever the composer already held is
    /// kept after it, so nothing typed is lost; sending again steers or queues it as the user chooses.
    /// </summary>
    internal void EditQueuedSend(ChatMessage message)
    {
        if (IsEditingMessage || CurrentChat is not { } chat || !chat.WaitingSends.Remove(message))
            return;

        PutBackInComposer(message);
        SaveWaitingSends(chat);
        FocusComposerAtEndRequested?.Invoke();
    }

    /// <summary>Puts a message in front of what the composer holds, with its files, reply, comments, chats and options.</summary>
    private void PutBackInComposer(ChatMessage message)
    {
        var returned = message.Content;
        if (message.ReferencedChats is { Count: > 0 } references)
        {
            var merged = InlineChatReferenceText.Merge(
                returned, references, PromptText ?? "", PeekReferencedChats() ?? [],
                reference => reference.ChatId, reference => reference.InlineText,
                (reference, marker) => new ChatReference { ChatId = reference.ChatId, Title = reference.Title, InlineText = marker });
            returned = merged.Text;
            ReplaceReferencedChats(merged.References);
        }
        PromptText = string.IsNullOrWhiteSpace(PromptText)
            ? returned
            : returned + Environment.NewLine + Environment.NewLine + PromptText;
        foreach (var path in message.Attachments)
            AddAttachment(path);
        PendingReply ??= message.ReplyTo;
        AppendPendingComments(message.Comments);
        if (message.RunOptions != ChatRunOptions.None)
            SetDraftRunOptions(message.RunOptions);
    }

    /// <summary>Steers a queued message into the running reply now, instead of waiting for it to finish.</summary>
    internal async Task SteerQueuedSendNowAsync(ChatMessage message)
    {
        if (CurrentChat is not { } chat || IsExternalSendReserved(chat.Id))
            return;

        if ((message.RunOptions != ChatRunOptions.None || !SelectedCapabilities.CanSteer)
            && HasWorkSendsWaitFor(chat.Id) && !CanStartTurnOnReadySession(chat))
        {
            StatusText = Loc.Get("Composer_RunWaitsForReply");
            return;
        }
        if (!chat.WaitingSends.Remove(message))
            return;

        EnterTranscript(chat, message);

        if (chat.IsPaused || !HasWorkSendsWaitFor(chat.Id) || CanStartTurnOnReadySession(chat))
        {
            // The reply already finished: send it next, as it was about to be.
            QueueBusySendPrompt(chat.Id, message.Content, message);
            ScheduleQueuedBusySendDrain(chat.Id);
            return;
        }

        await SteerActiveTurnAsync(chat, message.Content, consumeComposerPrompt: false, message);
    }

    /// <summary>Shows the current chat's queued messages, updating the list in place.</summary>
    private void SyncQueuedSends()
    {
        IReadOnlyList<ChatMessage> waiting = CurrentChat is { } chat ? ChatQueue.Visible(chat) : [];

        for (var i = QueuedSends.Count - 1; i >= 0; i--)
        {
            if (!waiting.Contains(QueuedSends[i].Message))
                QueuedSends.RemoveAt(i);
        }

        for (var i = 0; i < waiting.Count; i++)
        {
            if (i < QueuedSends.Count && ReferenceEquals(QueuedSends[i].Message, waiting[i]))
                continue;

            QueuedSends.Insert(i, new QueuedSendItem(waiting[i], this));
        }

        for (var i = 0; i < QueuedSends.Count; i++)
            QueuedSends[i].Position = i + 1;

        OnPropertyChanged(nameof(HasQueuedSends));
    }
}
