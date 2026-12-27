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
        if (!await FinishVoiceBeforeSendAsync() || _editingUserMessage is not null || !TryTakeFactoryCommand())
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
        if (_dataStore.Data.Settings.AutoSaveChats)
            QueueSaveChat(chat, saveIndex: false);
        SyncQueuedSends();
    }

    // A report holds its session for delivery but never takes precedence over a new user message.
    private bool HasLiveWaitingSends(Guid chatId, bool aheadOfUser = false)
        => CachedSession(chatId) is not null
           && _dataStore.Data.Chats.Find(chat => chat.Id == chatId) is { WaitingSends.Count: > 0 } chat
           && !HasUnfinishedSession(chat) && (!aheadOfUser || !OnlyWorkerUpdatesWait(chat));

    private static bool OnlyWorkerUpdatesWait(Chat chat) => chat.WaitingSends.Count > 0
        && chat.WaitingSends.TrueForAll(static message => message.JobRun is { IsWorkerUpdate: true });

    private bool HasPendingSends(Guid chatId)
        => _queuedBusySendPrompts.ContainsKey(chatId) || _dataStore.FindChat(chatId)?.WaitingSends.Count > 0;

    /// <summary>The queued messages the user sees: worker updates wait for a Factory's manager out of sight.</summary>
    private static IReadOnlyList<ChatMessage> ShownWaitingSends(Chat chat)
        => chat.WaitingSends.Exists(static message => message.JobRun is { IsWorkerUpdate: true })
            ? chat.WaitingSends.FindAll(static message => message.JobRun is not { IsWorkerUpdate: true }) : chat.WaitingSends;

    /// <summary>
    /// Takes the oldest queued message, the user's before a worker update, and adds it to the end of the transcript, ready to send.
    /// </summary>
    private bool TryTakeWaitingSend(Chat chat, bool afterExplicitStop, out ChatMessage message)
    {
        message = null!;
        if (chat.WaitingSends.Count == 0 || (!afterExplicitStop && HasUnfinishedSession(chat)))
            return false;

        if (ShownWaitingSends(chat) is [var shown, ..])
        {
            message = shown;
            chat.WaitingSends.Remove(message);
        }
        else
        {
            // Only worker reports remain. Take just those already waiting, without delaying an idle manager.
            message = chat.WaitingSends[0];
            message.RequiresFreshTurn = true;
            if (chat.WaitingSends.Count > 1)
                message.JobRun = message.JobRun! with { AdditionalReports = [.. chat.WaitingSends.Skip(1)] };
            chat.WaitingSends.Clear();
        }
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

    /// <summary>
    /// Keeps follow-ups for a resumable reply. Otherwise, surface them as not delivered as before. Worker updates stay
    /// queued until the user resumes the Factory.
    /// </summary>
    private void FailWaitingSends(Guid chatId)
    {
        if (_dataStore.Data.Chats.Find(chat => chat.Id == chatId) is not { } owner || HasUnfinishedSession(owner))
            return;

        foreach (var message in ShownWaitingSends(owner).ToArray())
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
    /// that hold after the sends already deferred, the order they would have been sent in. Worker updates
    /// stay queued.
    /// </summary>
    private void HoldWaitingSendsForPause(Chat chat)
    {
        if (ShownWaitingSends(chat).ToArray() is not { Length: > 0 } held)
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

        SaveWaitingSends(chat);
        FocusComposerAtEndRequested?.Invoke();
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
        IReadOnlyList<ChatMessage> waiting = CurrentChat is { } chat ? ShownWaitingSends(chat) : [];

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
