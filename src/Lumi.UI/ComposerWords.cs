namespace Lumi.UI;

/// <summary>How the bars above a composer put what they know.</summary>
public static class ComposerWords
{
    /// <param name="isPaused">Held by Pause, also while it still stops. Otherwise the reply broke off.</param>
    public static string PauseTitle(bool isPaused, bool isPausing, bool isResuming) => UIText.Lookup(
        isResuming ? "Chat_Resuming" : !isPaused ? "Chat_Interrupted" : isPausing ? "Chat_Pausing" : "Chat_Paused");

    /// <inheritdoc cref="PauseTitle"/>
    public static string PauseDescription(bool isPaused, bool isPausing, bool isResuming) => UIText.Lookup(
        isResuming ? "Chat_ResumingDescription"
        : !isPaused ? "Chat_InterruptedDescription"
        : isPausing ? "Chat_PausingDescription"
        : "Chat_PauseDescription");

    /// <summary>What a queued message can do before its turn: join the reply, or go out at once when there is none.</summary>
    public static string QueuedSendAction(bool isBusy) => UIText.Lookup(isBusy ? "Chat_QueuedSteerNow" : "Steer_SendNow");

    public static string? QueuedSendActionHelp(bool isBusy) => isBusy ? UIText.Lookup("Chat_QueuedSteerNowHelp") : null;
}