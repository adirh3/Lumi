using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>What the chat's messages and agents ask of it: opening what they name, and sending a message again.</summary>
public sealed partial class MobileChatViewModel
{
    private MessageSource? _messages;

    private MessageSource Messages => _messages ??= new MessageSource
    {
        DisplayModel = model => DisplayModel(model) ?? (ShowsLikePc ? Strings.Get("Chat_ModelNotRecorded") : null),
        OpenActions = OpenMessageActions,
        CanEdit = message => ShowsLikePc && !IsBusy && CanEdit(message.Id, message.Text)
            && (!IsComposerEditing || message.IsBeingEdited),
        Edit = EditMessage,
        Resend = message => _ = SendAgainAsync(message),
        Retry = error => _ = TryAgainAsync(error),
        SendNow = message => SendSteeredNowCommand.Execute(message),
        OpenPage = url => PageRequested?.Invoke(url),
        OpenChat = (chatId, title) => LinkedChatOpenRequested?.Invoke(chatId, title),
        ShowMessage = messageId => MessageRequested?.Invoke(messageId),
        OpenJob = name => JobRequested?.Invoke(name),
    };

    /// <summary>A web page a message names is to open.</summary>
    public event Action<string>? PageRequested;

    /// <summary>A job that woke this chat is to open, by its name.</summary>
    public event Action<string>? JobRequested;

    /// <summary>A message of this chat is to come into view.</summary>
    public event Action<Guid>? MessageRequested;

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
        if (IsComposerEditing)
        {
            ReturnToComposer();
            return;
        }

        if (HasOpenSheet)
            return;

        SelectedMessage = message;
        if (!CanEditSelectedMessage)
        {
            SelectedMessage = null;
            return;
        }

        EditedMessageText = SelectedMessageText;
        MessageActionError = null;
        IsEditingMessage = true;
        IsMessageActionsOpen = true;
        ReturnToComposer();
    }

    /// <summary>Sends the message an error answered again. The error offers it again when the PC didn't take it.</summary>
    private async Task TryAgainAsync(ErrorItemViewModel error)
    {
        var turn = Turns.FirstOrDefault(turn => turn.Items.Contains(error));
        error.ShowRetryButton = !await SendAgainAsync(turn?.Items.FirstOrDefault() as UserTurnItemViewModel);
    }

    /// <returns>Whether the PC took it.</returns>
    private async Task<bool> SendAgainAsync(UserTurnItemViewModel? message)
    {
        if (message is null || !message.HasContent || !CanEdit(message.Id, message.Text))
        {
            ErrorText = Strings.Get("MessageEditUnavailable");
            return false;
        }

        var surface = CurrentSurface;
        var activation = _surfaceActivationGeneration;
        var host = Volatile.Read(ref _hostGeneration);
        ErrorText = null;
        var result = await SendMessageEditAsync(surface.ChatId, message.Id, message.Text, Guid.NewGuid().ToString("N"));
        if (!IsCurrentHost(host) || !IsCurrentSurfaceActivation(surface, activation))
            return result.Ok;

        if (!result.Ok)
        {
            ErrorText = result.Error ?? Strings.Get("MessageEditFailed");
            return false;
        }

        ChatActivitySubmitted?.Invoke(surface.ChatId, message.Text);
        MessageEditAccepted?.Invoke(surface.ChatId);
        return true;
    }

    // ── What an agent did ──

    /// <summary>What an agent was asked and what it answered is open, over the chat or beside it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet), nameof(HasSidePanelOpen))]
    private bool _isAgentSheetOpen;

    /// <summary>The agent the sheet is about. It stays while the sheet slides away.</summary>
    [ObservableProperty] private AgentRunViewModel? _selectedAgent;

    private void OpenAgent(AgentRunViewModel agent)
    {
        SelectedAgent?.SetOpen(false);
        SelectedAgent = agent;
        IsAgentSheetOpen = true;
        agent.SetOpen(true);
    }

    partial void OnIsAgentSheetOpenChanged(bool value)
    {
        if (!value)
        {
            SelectedAgent?.SetOpen(false);
            return;
        }

        if (!UseSidePanels)
            return;
        IsPlanOpen = false;
        CloseFilePreview();
    }

    /// <summary>The open agent stays the one its line shows, though that is drawn anew or folds with the work around it.</summary>
    private void FollowOpenAgent()
    {
        if (!IsAgentSheetOpen || SelectedAgent is not { } open)
            return;

        var line = FindAgent(open.Id);
        if (line is null)
            open.ReadAgain();
        else if (!ReferenceEquals(line, open))
        {
            line.OpenInPlaceOf(open);
            SelectedAgent = line;
        }
    }

    private void ResetAgentSheet()
    {
        IsAgentSheetOpen = false;
        SelectedAgent = null;
    }
}
