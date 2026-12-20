using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>A message the PC holds to send once the reply finishes, as a row above the phone's composer.</summary>
public sealed partial class QueuedMessageItemViewModel : ObservableObject, IQueuedSend
{
    private readonly MobileChatViewModel _owner;

    internal QueuedMessageItemViewModel(MobileChatViewModel owner, Guid id)
    {
        _owner = owner;
        Id = id;
    }

    public Guid Id { get; }

    [ObservableProperty] private int _position;

    [ObservableProperty] private string _text = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttachments))]
    private int _attachmentCount;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditCommand))]
    private bool _canEdit;

    /// <summary>
    /// Steer now applies, as the PC says: not for a message with a strategy, which waits for the reply,
    /// nor while the PC shows another chat.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SteerNowCommand))]
    private bool _canSteerNow;

    /// <summary>The PC is still answering an action on this message.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SteerNowCommand), nameof(EditCommand), nameof(RemoveCommand))]
    private bool _isPending;

    public bool HasAttachments => AttachmentCount > 0;
    ICommand IQueuedSend.SteerNowCommand => SteerNowCommand;
    ICommand IQueuedSend.EditCommand => EditCommand;
    ICommand IQueuedSend.RemoveCommand => RemoveCommand;

    /// <summary>The PC's last status still lists this message.</summary>
    internal bool IsListed { get; set; } = true;

    private bool CanAct() => !IsPending && !_owner.HasUnfinishedQueuedEdit(Id);

    private bool CanSteer() => CanSteerNow && CanAct();

    private bool CanEditNow() => CanEdit && !IsPending;

    [RelayCommand(CanExecute = nameof(CanSteer))]
    private Task SteerNowAsync() => _owner.SteerQueuedMessageAsync(this);

    [RelayCommand(CanExecute = nameof(CanEditNow))]
    private Task EditAsync() => _owner.EditQueuedMessageAsync(this);

    [RelayCommand(CanExecute = nameof(CanAct))]
    private Task RemoveAsync() => _owner.RemoveQueuedMessageAsync(this);
}

public sealed partial class MobileChatViewModel : IQueuedSends
{
    // A request is sent again with its id only after a failure that may have reached the PC. Edit's
    // request also holds the whole message it copied from the PC until the PC has taken it out or sent it.
    private sealed record QueuedActionRequest(string RequestId, QueuedMessageItemViewModel Item, string? Text = null);

    // Edit's copy and the removal it waits on share one request, kept apart from Remove's.
    private const string QueuedEdit = "edit";

    private readonly Dictionary<(Guid ChatId, Guid MessageId, string Action), QueuedActionRequest> _queuedActionRequests = [];

    /// <summary>The messages the PC holds for after this reply, in the order it will send them.</summary>
    public ObservableCollection<QueuedMessageItemViewModel> QueuedMessages { get; } = [];

    ICollection IQueuedSends.QueuedSends => QueuedMessages;

    public bool HasQueuedSends => QueuedMessages.Count > 0;
    public string QueuedSendActionLabel => ComposerWords.QueuedSendAction(IsBusy);
    public string? QueuedSendActionHelp => ComposerWords.QueuedSendActionHelp(IsBusy);

    /// <summary>Edit put a queued message back in the composer, so the caret should follow it.</summary>
    public event Action? ComposerFocusRequested;

    internal void FocusComposer() => ComposerFocusRequested?.Invoke();

    /// <summary>
    /// A queue request the PC turned down put its text back ahead of the draft, so typing should go on
    /// after it, without focusing the composer.
    /// </summary>
    public event Action? ComposerCaretToEndRequested;

    private void OnQueuedMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(HasQueuedSends));

    /// <summary>
    /// Matches the rows to the PC's queue in place, so a row that stays keeps its state. A row whose
    /// Edit holds the phone's copy stays until the PC has taken that message out or sent it, even once
    /// the PC no longer lists it, so tapping Edit again can ask once more.
    /// </summary>
    private void SyncQueuedMessages(IEnumerable<RemoteQueuedMessage>? queued)
    {
        var messages = (queued ?? []).DistinctBy(message => message.Id).ToList();
        var ids = messages.Select(message => message.Id).ToHashSet();
        foreach (var (key, request) in _queuedActionRequests)
        {
            if (key.ChatId == ChatId && key.Action == QueuedEdit
                && !QueuedMessages.Contains(request.Item))
                QueuedMessages.Add(request.Item);
        }

        for (var index = QueuedMessages.Count - 1; index >= 0; index--)
        {
            var item = QueuedMessages[index];
            item.IsListed = ids.Contains(item.Id);
            if (!item.IsListed && !HasUnfinishedQueuedEdit(item.Id))
                QueuedMessages.RemoveAt(index);
        }

        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            var existing = -1;
            for (var search = index; search < QueuedMessages.Count; search++)
            {
                if (QueuedMessages[search].Id == message.Id)
                {
                    existing = search;
                    break;
                }
            }

            QueuedMessageItemViewModel item;
            if (existing < 0)
            {
                item = new QueuedMessageItemViewModel(this, message.Id);
                QueuedMessages.Insert(index, item);
            }
            else
            {
                item = QueuedMessages[existing];
                if (existing != index)
                    QueuedMessages.Move(existing, index);
            }

            item.IsListed = true;
            item.Text = message.Text;
            item.AttachmentCount = message.AttachmentCount;
            item.CanEdit = message.CanEdit;
            item.CanSteerNow = message.CanSteerNow;
        }

        RenumberQueuedMessages();
        foreach (var key in _queuedActionRequests.Keys
                     .Where(key => key.ChatId == ChatId && !QueuedMessages.Any(item => item.Id == key.MessageId))
                     .ToList())
        {
            _queuedActionRequests.Remove(key);
        }
    }

    internal bool HasUnfinishedQueuedEdit(Guid messageId) =>
        _queuedActionRequests.ContainsKey((ChatId, messageId, QueuedEdit));

    private bool HasUnfinishedQueuedEdits => _queuedActionRequests.Keys.Any(key => key.Action == QueuedEdit);

    /// <summary>
    /// The Edits still holding a copy the PC hasn't confirmed taking out, for the web app to keep across a
    /// reload. Null when there are none.
    /// </summary>
    internal IReadOnlyList<MobileResumeQueuedEdit>? CaptureQueuedEdits()
    {
        var edits = _queuedActionRequests
            .Where(entry => entry.Key.Action == QueuedEdit && entry.Value.Text is { Length: > 0 })
            .Select(entry => new MobileResumeQueuedEdit(entry.Key.ChatId, entry.Key.MessageId,
                entry.Value.RequestId, entry.Value.Text!, entry.Value.Item.Text, entry.Value.Item.AttachmentCount))
            .ToList();
        return edits.Count > 0 ? edits : null;
    }

    /// <summary>
    /// Brings back the Edits a reload interrupted, each with its copy and request, so its row returns even
    /// once the PC no longer lists a message it already took out, and Edit asks the PC the same question.
    /// </summary>
    internal void RestoreQueuedEdits(IReadOnlyList<MobileResumeQueuedEdit>? edits)
    {
        if (edits is not { Count: > 0 })
            return;

        foreach (var edit in edits)
        {
            var key = (edit.ChatId, edit.MessageId, QueuedEdit);
            if (edit.ChatId == Guid.Empty || edit.MessageId == Guid.Empty || string.IsNullOrEmpty(edit.RequestId)
                || string.IsNullOrEmpty(edit.Copy) || _queuedActionRequests.ContainsKey(key))
                continue;

            var item = new QueuedMessageItemViewModel(this, edit.MessageId)
            {
                Text = edit.Text ?? "",
                AttachmentCount = edit.AttachmentCount,
                CanEdit = true,
                IsListed = false
            };
            _queuedActionRequests[key] = new QueuedActionRequest(edit.RequestId, item, edit.Copy);
            if (edit.ChatId == ChatId && QueuedMessages.All(row => row.Id != edit.MessageId))
                QueuedMessages.Add(item);
        }

        RenumberQueuedMessages();
        OnPropertyChanged(nameof(HasUnsentWork));
    }

    private void RenumberQueuedMessages()
    {
        for (var index = 0; index < QueuedMessages.Count; index++)
            QueuedMessages[index].Position = index + 1;
    }

    internal async Task SteerQueuedMessageAsync(QueuedMessageItemViewModel item)
    {
        if (CanStartQueuedAction(item, edit: false)
            && await SendQueuedActionAsync(CurrentSurface, item, RemoteProtocol.Actions.SteerQueuedMessage, "SteerFailed")
                is { Ok: true })
            ForgetQueuedMessage(item);
    }

    internal async Task RemoveQueuedMessageAsync(QueuedMessageItemViewModel item)
    {
        if (CanStartQueuedAction(item, edit: false)
            && await SendQueuedActionAsync(CurrentSurface, item, RemoteProtocol.Actions.RemoveQueuedMessage, "QueuedRemoveFailed")
                is { Ok: true })
            ForgetQueuedMessage(item);
    }

    /// <summary>
    /// Copies the whole message from the PC, has the PC take it out of the queue, and only then puts the
    /// copy in the composer. The copy moves only once the PC confirms the message left the queue unsent,
    /// and goes once the PC says it was sent. Until then, whether the answer was lost or refused (a tunnel
    /// asking to sign in again, say), the copy stays on the row so Edit can ask again, and the web app
    /// keeps it, with its request, across a reload such as signing in.
    /// </summary>
    internal async Task EditQueuedMessageAsync(QueuedMessageItemViewModel item)
    {
        if (!CanStartQueuedAction(item, edit: true))
            return;

        var surface = CurrentSurface;
        var key = (surface.ChatId, item.Id, QueuedEdit);
        if (!_queuedActionRequests.TryGetValue(key, out var edit))
        {
            if (await SendQueuedActionAsync(surface, item, RemoteProtocol.Actions.GetQueuedMessage, "MessageEditFailed")
                is not { Ok: true, Text: { Length: > 0 } copy })
                return;

            _queuedActionRequests[key] = edit = new QueuedActionRequest(Guid.NewGuid().ToString("N"), item, copy);
        }

        var removed = await SendQueuedActionAsync(
            surface, item, RemoteProtocol.Actions.RemoveQueuedMessage, "MessageEditFailed", QueuedEdit);
        if (removed is not ({ Ok: true } or { QueuedMessageSent: true }))
            return;

        ForgetQueuedMessage(item);
        if (removed.Ok && edit.Text is { } text)
            ReturnQueuedMessageToComposer(surface, text);
    }

    private bool CanStartQueuedAction(QueuedMessageItemViewModel item, bool edit) =>
        !item.IsPending && ChatId != Guid.Empty && QueuedMessages.Contains(item)
        && (edit || !HasUnfinishedQueuedEdit(item.Id));

    /// <summary>
    /// Sends one action on a queued message for the chat it belongs to and returns the PC's answer, even if
    /// the user has opened another chat meanwhile, or null once the phone is connected to another PC. A
    /// failure is shown in the chat it was for. An answer that may not have arrived keeps the request, so
    /// asking again repeats it under the same id.
    /// </summary>
    private async Task<RemoteCommandResult?> SendQueuedActionAsync(
        ChatSurfaceIdentity surface,
        QueuedMessageItemViewModel item,
        string action,
        string failureKey,
        string? requestKind = null)
    {
        var activation = _surfaceActivationGeneration;
        var host = Volatile.Read(ref _hostGeneration);
        var key = (surface.ChatId, item.Id, requestKind ?? action);
        if (!_queuedActionRequests.TryGetValue(key, out var request))
            _queuedActionRequests[key] = request = new QueuedActionRequest(Guid.NewGuid().ToString("N"), item);

        item.IsPending = true;
        OnPropertyChanged(nameof(HasUnsentWork));
        RemoteCommandResult result;
        try
        {
            result = await _sink.SendCommandAsync(new RemoteCommand(action)
            {
                RequestId = request.RequestId
            }.With("chatId", surface.ChatId.ToString()).With("messageId", item.Id.ToString()));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Queued message action {action} failed: {ex}");
            result = new RemoteCommandResult { Error = Strings.Get(failureKey), IsOutcomeUnknown = true };
        }

        if (!IsCurrentHost(host))
        {
            item.IsPending = false;
            return null;
        }

        if (!IsAmbiguousFailure(result))
        {
            // Refused, Edit's message is still queued on the PC, so its copy stays for Edit to ask again,
            // under a new id since this one has its answer.
            if (requestKind == QueuedEdit && !result.Ok && !result.QueuedMessageSent)
                _queuedActionRequests[key] = request with { RequestId = Guid.NewGuid().ToString("N") };
            else
                _queuedActionRequests.Remove(key);
        }

        item.IsPending = false;
        OnPropertyChanged(nameof(HasUnsentWork));
        if (IsCurrentSurfaceActivation(surface, activation))
            ErrorText = result.Ok ? null : result.Error ?? Strings.Get(failureKey);
        return result;
    }

    /// <summary>Takes a row out as soon as the PC answers; its next status says the same.</summary>
    private void ForgetQueuedMessage(QueuedMessageItemViewModel item)
    {
        if (QueuedMessages.Remove(item))
            RenumberQueuedMessages();
    }

    /// <summary>
    /// Takes the draft the app saved for a chat that hasn't opened since (across a reload or a switch to another
    /// computer), for text handed back to that chat to join. Set by the shell.
    /// </summary>
    internal Func<Guid, (string Prompt, RemoteChatReference[] References)?>? TakeSavedDraft { get; init; }

    /// <summary>
    /// Puts a queued message back in front of the draft, with its files, as Edit does on the PC.
    /// A chat the user has left meanwhile keeps it in that chat's draft, which first takes in the draft saved for
    /// that chat, so the chat has one draft and opening it can't replace the message.
    /// </summary>
    private void ReturnQueuedMessageToComposer(ChatSurfaceIdentity surface, string content)
    {
        var (text, files) = RemoteUserMessageContent.Parse(content, "Lumi Mobile");
        var returned = files.Select(file => new PendingAttachment(file.FileName, file.Path)).ToList();
        surface = ResolveSurface(surface);

        if (IsCurrentSurface(surface))
        {
            PromptText = PrependReturnedText(text, PromptText);
            foreach (var attachment in returned)
            {
                if (!Attachments.Contains(attachment))
                    Attachments.Add(attachment);
            }

            ClearPendingRetryIfPayloadChanged();
            OnPropertyChanged(nameof(HasAttachments));
            NotifySendCommandsCanExecuteChanged();
            StoreDraft(surface, CaptureCurrentDraft());
            ComposerFocusRequested?.Invoke();
            return;
        }

        var draft = GetDraft(surface);
        if (!surface.IsBlank && TakeSavedDraft?.Invoke(surface.ChatId) is { } saved)
            draft = draft with
            {
                PromptText = PrependReturnedText(draft.PromptText, saved.Prompt),
                ChatReferences = draft.ChatReferences.Length > 0 ? draft.ChatReferences : saved.References
            };
        var prompt = PrependReturnedText(text, draft.PromptText);
        var attachments = draft.Attachments.ToList();
        foreach (var attachment in returned)
        {
            if (!attachments.Contains(attachment))
                attachments.Add(attachment);
        }

        var retry = draft.PendingRetry;
        if (retry is not null && !retry.Payload.Matches(prompt, attachments, GetDraftRunOptions(draft.Configuration, retry),
                draft.ChatReferences, draft.Quotes))
            retry = retry with { PayloadEdited = true };

        StoreDraft(surface, draft with
        {
            PromptText = prompt,
            Attachments = [.. attachments],
            PendingRetry = retry
        });
    }

    private static string PrependReturnedText(string returned, string draft) =>
        string.IsNullOrWhiteSpace(draft) ? returned
        : string.IsNullOrWhiteSpace(returned) || string.Equals(returned, draft, StringComparison.Ordinal) ? draft
        : returned + "\n\n" + draft;
}
