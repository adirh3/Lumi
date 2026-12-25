using System.Collections;
using System.ComponentModel;
using System.Windows.Input;

namespace Lumi.UI;

// The bars above a composer, as the shared pieces bind to them. Each app's own view models implement these, with the
// desktop's names.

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
    ICommand StopGenerationCommand { get; }
    ICommand ResumeChatCommand { get; }

    /// <summary>Goes on without the connectors that are still starting. Null when none hold it up.</summary>
    ICommand? SkipConnectorStartupCommand { get; }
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