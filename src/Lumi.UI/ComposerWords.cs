namespace Lumi.UI;

/// <summary>How a composer and the bars above it put what they know.</summary>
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

    public static string ReplyTitle(string author) => string.Format(UIText.Lookup("Chat_ReplyingTo"), author);

    /// <summary>"1 comment", "3 comments".</summary>
    public static string CommentsTitle(int count) => count == 1
        ? UIText.Lookup("Chat_CommentsOne")
        : string.Format(UIText.Lookup("Chat_CommentsMany"), count);

    /// <summary>What an empty composer says: what is being written, or what goes along with nothing written.</summary>
    public static string Placeholder(bool isEditing, bool isPaused, bool hasComments, bool hasReply) => UIText.Lookup(
        isEditing ? "Chat_EditPlaceholder"
        : isPaused ? "Chat_PausedPlaceholder"
        : hasComments ? "Chat_CommentsPlaceholder"
        : hasReply ? "Chat_ReplyPlaceholder"
        : "Chat_Placeholder");
}