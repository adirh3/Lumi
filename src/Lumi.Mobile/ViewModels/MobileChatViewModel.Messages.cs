using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>What the chat's messages and agents ask of it: opening what they name, and sending a message again.</summary>
public sealed partial class MobileChatViewModel
{
    private MessageSource? _messages;

    internal MessageSource Messages => _messages ??= new MessageSource
    {
        ShowsLikePc = ShowsLikePc,
        DisplayModel = model => DisplayModel(model) ?? (ShowsLikePc ? Strings.Get("Chat_ModelNotRecorded") : null),
        OpenActions = OpenMessageActions,
        CanEdit = message => ShowsLikePc && !IsBusy && CanEdit(message.Id, message.Text)
            && (!IsComposerEditing || message.IsBeingEdited),
        Edit = EditMessage,
        Retry = error => _ = TryAgainAsync(error),
        SendNow = message => SendSteeredNowCommand.Execute(message),
        EditSteer = message => RunOnce(EditSteeredMessageCommand, message),
        QueueSteer = message => RunOnce(QueueSteeredMessageCommand, message),
        CancelSteer = message => RunOnce(CancelSteeredMessageCommand, message),
        OpenPage = url => PageRequested?.Invoke(url),
        ReadSourcesAsync = _sink is IRemoteActivityDetailSink sink
            ? (messageId, token) => sink.GetSourcesAsync(ChatId, messageId, token)
            : null,
        OpenChat = (chatId, title) => LinkedChatOpenRequested?.Invoke(chatId, title),
        ShowMessage = messageId => MessageRequested?.Invoke(messageId),
        OpenJob = name => JobRequested?.Invoke(name, null),
    };

    /// <summary>A web page a message names is to open.</summary>
    public event Action<string>? PageRequested;

    /// <summary>A Workspace row knows the job's id. A wake knows only the name it had then.</summary>
    public event Action<string, Guid?>? JobRequested;

    internal void OpenWorkspaceJob(RemoteWorkspaceJob job) => JobRequested?.Invoke(job.Name, job.Id);

    /// <summary>A message of this chat is to come into view.</summary>
    public event Action<Guid>? MessageRequested;

    /// <summary>
    /// Runs a chat command from a message's button only while it isn't already waiting for the PC: the button doesn't
    /// show that wait, and a second tap would ask again, and hear that the message is gone.
    /// </summary>
    private static void RunOnce(IAsyncRelayCommand command, object? message)
    {
        if (command.CanExecute(message))
            command.Execute(message);
    }

    /// <summary>The chat shows in a desktop's window, where its messages offer what the PC's own do.</summary>
    internal bool ShowsLikePc => (_sink as IRemoteActivityDetailSink)?.ShowsLikePc == true;

    private void RefreshMessageActions()
    {
        if (!ShowsLikePc)
            return;
        foreach (var message in Turns.SelectMany(static turn => turn.Items).OfType<UserTurnItemViewModel>())
            message.RefreshActions();
    }

    /// <summary>
    /// Edits a message without the menu that leads to it on a phone: in the composer in a desktop's window, otherwise in
    /// a sheet. One already being edited comes first.
    /// </summary>
    private void EditMessage(TranscriptItemViewModel message)
    {
        if (ReturnToEdit() || HasOpenSheet)
            return;

        SelectedMessage = message;
        if (!CanEditSelectedMessage)
        {
            SelectedMessage = null;
            return;
        }

        // What was being said still lands in the draft, which waits behind the edit.
        FinishVoiceForLeaving();
        EditedMessageText = SelectedMessageText;
        MessageActionError = null;
        IsEditingMessage = true;
        IsMessageActionsOpen = true;
        ReturnToComposer();
    }

    /// <summary>The PC owns the retry decision and the original prompt, including anything not in this window.</summary>
    private async Task TryAgainAsync(ErrorItemViewModel error)
    {
        if (AwaitsPc || IsLoading || !HasChat || !IsLatestWindow || IsWorking || IsPaused
            || !Turns.Any(turn => turn.Items.Contains(error)))
        {
            error.FinishRetry(accepted: false);
            return;
        }

        var surface = CurrentSurface;
        var activation = _surfaceActivationGeneration;
        var host = Volatile.Read(ref _hostGeneration);
        ErrorText = null;
        RemoteCommandResult result;
        try
        {
            result = await _sink.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.RetryError)
            {
                RequestId = error.RetryRequestId ??= Guid.NewGuid().ToString("N")
            }.With("chatId", surface.ChatId.ToString()).With("errorId", error.Id));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Retry failed: {ex}");
            result = new RemoteCommandResult { Error = Strings.Get("ActionIncomplete"), IsOutcomeUnknown = true };
        }
        if (!IsAmbiguousFailure(result))
            error.RetryRequestId = null;
        error.FinishRetry(result.Ok);
        if (!IsCurrentHost(host) || !IsCurrentSurfaceActivation(surface, activation))
            return;

        if (!result.Ok)
            ErrorText = result.Error ?? Strings.Get("ActionIncomplete");
        else
            MessageEditAccepted?.Invoke(surface.ChatId);
    }
}
