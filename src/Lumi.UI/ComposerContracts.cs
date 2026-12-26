using System.Collections;
using System.ComponentModel;
using System.Windows.Input;

namespace Lumi.UI;

// A composer's own parts and the bars above it, as the shared pieces bind to them. Each app's own view models implement
// these, with the desktop's names.

/// <summary>The messages that wait for Lumi's reply to end, in the order they will be sent.</summary>
public interface IQueuedSends : INotifyPropertyChanged
{
    /// <summary>Each is an <see cref="IQueuedSend"/>.</summary>
    ICollection QueuedSends { get; }
    bool HasQueuedSends { get; }

    /// <summary>Lumi replies: a message can join that reply instead of waiting for its end.</summary>
    bool IsBusy { get; }
    string QueuedSendActionLabel { get; }
    string? QueuedSendActionHelp { get; }
}

public interface IQueuedSend : INotifyPropertyChanged
{
    int Position { get; }

    /// <summary>The message on one line.</summary>
    string Text { get; }
    int AttachmentCount { get; }
    bool HasAttachments { get; }
    bool CanSteerNow { get; }

    /// <summary>An action on it is still on its way.</summary>
    bool IsPending { get; }
    ICommand SteerNowCommand { get; }
    ICommand EditCommand { get; }
    ICommand RemoveCommand { get; }
}

/// <summary>A chat whose work is held, or broke off, and the ways on.</summary>
public interface IContinuation : INotifyPropertyChanged
{
    bool ShowContinuationStatus { get; }

    /// <summary>Held by Pause, also while it still stops. Otherwise the reply broke off.</summary>
    bool IsPaused { get; }
    bool IsResumePending { get; }

    /// <summary>It is on its way into or out of the pause.</summary>
    bool IsContinuationPending { get; }
    string PauseStatusTitle { get; }
    string PauseStatusDescription { get; }

    /// <summary>Lumi works, and its work can be held.</summary>
    bool CanPauseChat { get; }
    ICommand PauseChatCommand { get; }
    ICommand StopGenerationCommand { get; }
    ICommand ResumeChatCommand { get; }

    /// <summary>Goes on without the connectors that are still starting. Null when none hold it up.</summary>
    ICommand? SkipConnectorStartupCommand { get; }
}

/// <summary>What waits for the user's approval in the chat, though its cards may be out of view.</summary>
public interface IApprovalsWaiting : INotifyPropertyChanged
{
    bool HasPendingPermissionRequests { get; }
    string ApprovalsWaitingText { get; }

    /// <summary>Brings the cards into view.</summary>
    ICommand ReviewPendingApprovalsCommand { get; }

    /// <summary>Several wait that one tap may allow, each this once.</summary>
    bool CanAllowAllPendingApprovals { get; }
    string AllowAllApprovalsLabel { get; }
    ICommand AllowAllPendingApprovalsCommand { get; }
}

/// <summary>A model picked while Lumi works: when it takes over.</summary>
public interface IModelSwitchNotice : INotifyPropertyChanged
{
    bool HasModelSwitchNotice { get; }
    string? ModelSwitchNoticeText { get; }
    bool IsModelSwitchPending { get; }
    bool IsModelSwitchInProgress { get; }
    bool IsModelSwitchApplied { get; }

    /// <summary>The running work can move over now.</summary>
    bool CanSwitchModelNow { get; }
    string? SwitchModelNowToolTip { get; }
    ICommand SwitchModelNowCommand { get; }
}

/// <summary>An earlier message is being edited in the composer: what sending the edit does.</summary>
public interface IMessageEdit : INotifyPropertyChanged
{
    bool IsEditingMessage { get; }
    string? EditingMessageStatusText { get; }
    ICommand CancelComposerEditCommand { get; }

    /// <summary>The files sending can put back, drawn by the app that offers them. Null when there are none.</summary>
    object? EditFileRewind { get; }
    bool IsCheckingEditFiles { get; }
    string? EditRewindNote { get; }
    bool HasEditRewindNote { get; }
}

/// <summary>One of the user's bubbles in My Lumi is being edited in the composer, which changes it in place.</summary>
public interface ICompanionEdit : INotifyPropertyChanged
{
    bool IsCompanionEditing { get; }

    /// <summary>What the bubble says now, on a line or two.</summary>
    string CompanionEditingPreview { get; }
    ICommand CancelCompanionEditCommand { get; }
}

/// <summary>The answer the next message replies to.</summary>
public interface IReplyDraft : INotifyPropertyChanged
{
    bool HasPendingReply { get; }
    string PendingReplyTitle { get; }
    string PendingReplyPreview { get; }

    /// <summary>Shows the quoted words where they are in the conversation.</summary>
    ICommand JumpToPendingReplySourceCommand { get; }
    ICommand CancelReplyCommand { get; }
}

/// <summary>The comments the next message carries, which can go with nothing typed.</summary>
public interface ICommentDrafts : INotifyPropertyChanged
{
    /// <summary>Each is an <see cref="ICommentDraft"/>.</summary>
    IEnumerable PendingComments { get; }
    bool HasPendingComments { get; }
    string PendingCommentsTitle { get; }
    ICommand ClearCommentsCommand { get; }
}

/// <summary>A note on part of an answer, or of a page, that waits for the next message.</summary>
public interface ICommentDraft : INotifyPropertyChanged
{
    /// <summary>The words it is about, on one line.</summary>
    string QuotePreview { get; }

    /// <summary>It was made on a page of the chat's browser, where its place carries the same <see cref="Number"/>.</summary>
    bool IsBrowserComment { get; }
    int Number { get; }

    /// <summary>What was written. Empty when the comment only points at its words.</summary>
    string Text { get; }
    bool HasText { get; }
    bool IsEditing { get; }

    /// <summary>The comment itself while it is edited, so its editor is only built then.</summary>
    ICommentDraft? EditingSelf { get; }

    /// <summary>What is being written, kept apart until it is saved.</summary>
    string Draft { get; set; }
    ICommand EditCommand { get; }
    ICommand SaveCommand { get; }
    ICommand CancelEditCommand { get; }
    ICommand RemoveCommand { get; }

    /// <summary>Shows the words it is about where they are.</summary>
    ICommand ShowSourceCommand { get; }
}

/// <summary>A file the next message carries.</summary>
public interface IDraftFile : IFileChip
{
    bool IsRemovable { get; }
    ICommand RemoveCommand { get; }
}

/// <summary>
/// Voice typing's cards, inside the composer: asking before the one-time download, its progress, and what stopped it.
/// One shows at a time.
/// </summary>
public interface IVoiceCards : INotifyPropertyChanged
{
    bool IsVoiceSetupVisible { get; }

    /// <summary>What setting it up involves, with the download's size.</summary>
    string VoiceSetupMessage { get; }

    /// <summary>Who hears the voice, which depends on the computer that turns it into words.</summary>
    string VoicePrivacyNote { get; }
    string VoiceLanguagesNote { get; }
    ICommand DownloadVoiceModelCommand { get; }

    bool IsVoiceDownloadVisible { get; }
    double VoiceDownloadPercent { get; }
    string VoiceDownloadText { get; }

    bool IsVoiceProblemVisible { get; }
    string VoiceProblemTitle { get; }
    string VoiceProblemMessage { get; }
    string VoiceProblemDetail { get; }
    bool IsVoiceMicrophoneProblem { get; }

    /// <summary>Nothing was heard, which is nobody's fault.</summary>
    bool IsVoiceNoSpeech { get; }
    ICommand RetryVoiceCommand { get; }
    bool CanOpenMicrophoneSettings { get; }
    ICommand OpenMicrophoneSettingsCommand { get; }

    /// <summary>Puts the card away. On the download's it also stops the download.</summary>
    ICommand DismissVoiceCommand { get; }
}

/// <summary>What could be said next, once a reply has ended.</summary>
public interface IFollowUps : INotifyPropertyChanged
{
    /// <summary>They are still being written.</summary>
    bool IsSuggestionsGenerating { get; }
    bool HasSuggestions { get; }
    string? SuggestionA { get; }
    string? SuggestionB { get; }
    string? SuggestionC { get; }

    /// <summary>Sends the one it is given.</summary>
    ICommand SelectSuggestionCommand { get; }
}

/// <summary>A model as the composer's picker lists it, next to its name.</summary>
public interface IModelRow
{
    string DisplayName { get; }

    /// <summary>The account after a pinned row's name: pinned models are listed without their account's heading.</summary>
    string? PinnedProviderSuffix { get; }

    /// <summary>A few words when there is something to do before it can be used.</summary>
    string? Status { get; }
    bool HasStatus { get; }
    string? CostBadge { get; }
    bool HasCostBadge { get; }

    /// <summary>How much it holds, in few characters.</summary>
    string? ContextShort { get; }
    string? DetailsToolTip { get; }
}
