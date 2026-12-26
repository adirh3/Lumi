using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileChatViewModel
{
    private long _messageActionsVersion;
    private string? _messageEditRequestId;
    private string? _submittedMessageEditText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUserMessageSelected), nameof(SelectedMessageText),
        nameof(HasSelectedMessageText), nameof(CanEditSelectedMessage),
        nameof(MessageEditUnavailableReason), nameof(HasMessageEditUnavailableReason),
        nameof(CanReactToSelectedMessage), nameof(CanReplyToSelectedMessage))]
    private TranscriptItemViewModel? _selectedMessage;

    /// <summary>A message's actions are in use: its menu, or the editor its Edit opened.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet), nameof(IsMessageMenuOpen), nameof(IsMessageEditorOpen),
        nameof(IsComposerEditing))]
    [NotifyCanExecuteChangedFor(nameof(SaveMessageEditCommand))]
    private bool _isMessageActionsOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMessageMenuOpen), nameof(IsMessageEditorOpen), nameof(IsComposerEditing))]
    [NotifyCanExecuteChangedFor(nameof(SaveMessageEditCommand))]
    private bool _isEditingMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveMessageEditCommand))]
    private string _editedMessageText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditSelectedMessage))]
    [NotifyCanExecuteChangedFor(nameof(SaveMessageEditCommand))]
    private bool _isSavingMessageEdit;

    [ObservableProperty] private string? _messageActionError;

    public bool IsUserMessageSelected => SelectedUserMessage is not null;

    // The user's own message that is pressed: one of their turns, or one of their bubbles in My Lumi, whose message
    // the phone receives whole.
    private (string Id, string Text)? SelectedUserMessage => SelectedMessage switch
    {
        UserTurnItemViewModel user => (user.Id, user.Text),
        CompanionBubbleItemViewModel { IsOutgoing: true } bubble => (bubble.Id, bubble.Text),
        _ => null
    };

    /// <summary>A bubble of Lumi's in My Lumi is pressed: its menu leads with reactions, once the desktop confirms it.</summary>
    public bool CanReactToSelectedMessage =>
        SelectedMessage is CompanionBubbleItemViewModel { CanReact: true } && !IsConfirmingTranscript;

    /// <summary>A bubble of Lumi's in My Lumi is pressed: its menu offers Reply, as a messaging app's does.</summary>
    public bool CanReplyToSelectedMessage => SelectedMessage is CompanionBubbleItemViewModel && ReplyTarget(SelectedMessage) is not null;

    /// <summary>The reactions a bubble's menu offers, as on the PC.</summary>
    public IReadOnlyList<string> ReactionChoices { get; } = ["👍", "❤️", "😂", "😮", "🙏"];

    public string SelectedMessageText => SelectedMessage switch
    {
        UserTurnItemViewModel user => Strings.LocalizeMobileTruncation(user.Text) ?? "",
        AssistantItemViewModel assistant => assistant.SelectionText,
        CompanionBubbleItemViewModel bubble => Strings.LocalizeMobileTruncation(bubble.Text) ?? "",
        _ => ""
    };

    public bool HasSelectedMessageText => !string.IsNullOrWhiteSpace(SelectedMessageText);

    /// <summary>The floating menu over the pressed message.</summary>
    public bool IsMessageMenuOpen => IsMessageActionsOpen && !IsEditingMessage;

    /// <summary>The editor sheet; dismissing it ends the message's actions.</summary>
    public bool IsMessageEditorOpen
    {
        get => IsMessageActionsOpen && IsEditingMessage && !ShowsLikePc;
        set
        {
            if (!value && IsMessageEditorOpen)
                CloseMessageActions();
        }
    }

    public bool HasMessageEditUnavailableReason => MessageEditUnavailableReason is not null;

    public bool CanEditSelectedMessage => SelectedUserMessage is { } user && CanEdit(user.Id, user.Text);

    private bool CanEdit(string messageId, string text) => _sink.SupportsMessageEditing
        && Guid.TryParse(messageId, out _)
        && !text.Contains(RemoteProtocol.MobileTruncationMarker, StringComparison.Ordinal)
        && !IsLoading && !IsConfirmingTranscript && !IsSavingMessageEdit;

    public string? MessageEditUnavailableReason => SelectedUserMessage is not { } user ? null
        : !_sink.SupportsMessageEditing ? Strings.Get("MessageEditUnavailable")
        : user.Text.Contains(RemoteProtocol.MobileTruncationMarker, StringComparison.Ordinal)
            ? Strings.Get("MessageEditTruncated")
        : !Guid.TryParse(user.Id, out _) ? Strings.Get("MessageEditPending")
        : null;

    [RelayCommand]
    private void OpenMessageActions(TranscriptItemViewModel item)
    {
        if (item is not (UserTurnItemViewModel or AssistantItemViewModel or CompanionBubbleItemViewModel) || HasOpenSheet
            || !Turns.Any(turn => turn.AllItems.Contains(item)))
            return;

        SelectedMessage = item;
        MessageActionError = null;
        IsMessageActionsOpen = true;
    }

    /// <summary>Reacts to the pressed bubble from its menu, then closes the menu.</summary>
    [RelayCommand]
    private void ReactToSelectedMessage(string? emoji)
    {
        if (SelectedMessage is CompanionBubbleItemViewModel { CanReact: true } bubble && !string.IsNullOrWhiteSpace(emoji))
            ReactToBubble(bubble, emoji);
        CloseMessageActions();
    }

    [RelayCommand]
    private void CloseMessageActions() => IsMessageActionsOpen = false;

    [RelayCommand]
    private void EditSelectedMessage()
    {
        if (!CanEditSelectedMessage)
            return;
        EditedMessageText = SelectedMessageText;
        MessageActionError = null;
        IsEditingMessage = true;
    }

    [RelayCommand]
    private void CancelMessageEdit()
    {
        CloseMessageActions();
        ReturnToComposer();
    }

    private bool CanSaveMessageEdit() => IsMessageActionsOpen && IsEditingMessage
        && CanEditSelectedMessage && EditedMessageText.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanSaveMessageEdit))]
    private async Task SaveMessageEditAsync()
    {
        if (!CanSaveMessageEdit() || SelectedUserMessage is not { } user)
            return;

        var chatId = ChatId;
        var host = Volatile.Read(ref _hostGeneration);
        var activation = _surfaceActivationGeneration;
        var version = _messageActionsVersion;
        var text = EditedMessageText.Trim();
        var requestId = _submittedMessageEditText == text
            ? _messageEditRequestId ?? Guid.NewGuid().ToString("N")
            : Guid.NewGuid().ToString("N");
        _messageEditRequestId = requestId;
        _submittedMessageEditText = text;
        IsSavingMessageEdit = true;
        ShowMessageEditError(null);

        // Unlike a new message, an edit uses the PC's current selections. Don't overtake a picker change
        // or rewind the conversation with a selection the PC didn't accept.
        var usesChatSettings = IsComposerEditing && !IsCompanion;
        if (usesChatSettings)
        {
            // A pending pick with no writer left is a failed write. An explicit retry can send it again.
            if (HasPendingConfiguration && _configurationGate.CurrentCount > 0)
                await FlushPendingConfigurationAsync();
            await _configurationGate.WaitAsync();
        }
        RemoteCommandResult result;
        try
        {
            if (!StillEditing())
                return;
            if (usesChatSettings && HasPendingConfiguration)
            {
                IsSavingMessageEdit = false;
                ShowMessageEditError(ErrorText ?? Strings.Get("MessageEditFailed"));
                return;
            }
            result = await SendMessageEditAsync(chatId, user.Id, text, requestId);
        }
        finally
        {
            if (usesChatSettings)
                _configurationGate.Release();
        }
        if (!StillEditing())
            return;

        IsSavingMessageEdit = false;
        if (!result.Ok)
        {
            if (!IsAmbiguousFailure(result))
                _messageEditRequestId = null;
            ShowMessageEditError(result.Error ?? Strings.Get("MessageEditFailed"));
            return;
        }

        CloseMessageActions();
        ChatActivitySubmitted?.Invoke(chatId, text);
        MessageEditAccepted?.Invoke(chatId);

        bool StillEditing() => IsCurrentHost(host) && _surfaceActivationGeneration == activation
            && version == _messageActionsVersion && ChatId == chatId;
    }

    private void ShowMessageEditError(string? error)
    {
        if (IsComposerEditing)
            ErrorText = error;
        else
            MessageActionError = error;
    }

    private async Task<RemoteCommandResult> SendMessageEditAsync(Guid chatId, string messageId, string text, string requestId)
    {
        try
        {
            var command = new RemoteCommand(RemoteProtocol.Actions.EditMessage)
            {
                RequestId = requestId
            }.With("chatId", chatId.ToString()).With("messageId", messageId).With("message", text);
            // The composer shows the model, agent and tools the chat has now, so the edit goes with those, as it would on
            // the PC. From a sheet, which shows none, it goes with what the message was first sent with.
            if (IsComposerEditing)
                command.With("settings", "chat");
            return await _sink.SendCommandAsync(command);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Message edit failed: {ex}");
            return new RemoteCommandResult { Error = Strings.Get("MessageEditFailed"), IsOutcomeUnknown = true };
        }
    }

    partial void OnIsMessageActionsOpenChanged(bool value)
    {
        if (value)
            return;
        _messageActionsVersion++;
        IsEditingMessage = false;
        IsSavingMessageEdit = false;
        EditedMessageText = "";
        MessageActionError = null;
        SelectedMessage = null;
        _messageEditRequestId = null;
        _submittedMessageEditText = null;
    }

    private void ResetMessageActions()
    {
        CloseMessageActions();
        // A comment being written stays with its chat's draft, as a dismissed sheet keeps it.
        IsCommentEditorOpen = false;
        IsCommentsSheetOpen = false;
    }

    public event Action<Guid>? MessageEditAccepted;
}
