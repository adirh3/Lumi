using System.Collections;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Media;
using StrataTheme.Controls;

namespace Lumi.UI;

// What the shared message templates bind to, as WorkContracts does for Lumi's work. What an app can't do is
// null: the template then shows the piece without that action.

/// <summary>A message of the user's: its words, what it answers and what went with it.</summary>
public interface IUserMessage : INotifyPropertyChanged
{
    /// <summary>A device label in the metadata, or a chat that opens the bubble with its own header.</summary>
    string? ExternalSender { get; }
    IMessageSender? Sender { get; }
    bool HasSender { get; }
    bool IsExpanded { get; set; }
    double CollapsedTextHeight { get; }
    string Content { get; }
    bool HasContent { get; }
    string TimestampText { get; }
    string? TimestampToolTip { get; }

    /// <summary>The answer it replies to. Null for most messages, so the quote is built only for those that have one.</summary>
    IReplyQuote? DisplayReply { get; }
    bool HasReply { get; }

    /// <summary>What went along, each shown by its own template; null when there is none.</summary>
    IEnumerable? DisplayComments { get; }
    bool HasComments { get; }
    IEnumerable? DisplayAttachments { get; }
    bool HasAttachments { get; }
    IEnumerable? DisplayReferencedChats { get; }
    bool HasReferencedChats { get; }
    IEnumerable? DisplaySkills { get; }
    bool HasSkills { get; }
    IEnumerable? DisplayRunOptions { get; }
    bool HasRunOptions { get; }

    bool IsEditEnabled { get; }

    /// <summary>The composer holds it, to change what was sent.</summary>
    bool IsBeingEdited { get; }
    ICommand? BeginEditCommand { get; }
    ICommand? ResendCommand { get; }

    /// <summary>A new chat can branch off from here.</summary>
    bool CanFork { get; }

    /// <summary>What still changes on it once it was sent.</summary>
    ISentState Source { get; }

    /// <summary>Hands a message still on its way to Lumi at once, interrupting what it is doing.</summary>
    ICommand? SendNowCommand { get; }

    /// <summary>
    /// Take a message still on its way to Lumi back before it reads it, without interrupting what it is doing: into
    /// the composer, to be changed, into the queue, to follow the reply, or away.
    /// </summary>
    ICommand? EditSteerCommand { get; }
    ICommand? QueueSteerCommand { get; }
    ICommand? CancelSteerCommand { get; }
}

/// <summary>What still changes on a sent message: how far it got into a running reply, and what became of its files.</summary>
public interface ISentState : INotifyPropertyChanged
{
    bool HasSteerBadge { get; }
    string SteerBadgeText { get; }
    bool IsSteerInProgress { get; }
    bool IsSteerDelivered { get; }
    bool IsSteerFailed { get; }
    bool ShowSteerDot { get; }
    bool CanSendNow { get; }

    /// <summary>It can be taken back unread (<see cref="IUserMessage.QueueSteerCommand"/>, <see cref="IUserMessage.CancelSteerCommand"/>).</summary>
    bool CanWithdraw { get; }

    /// <summary>It can be taken back into the composer whole (<see cref="IUserMessage.EditSteerCommand"/>).</summary>
    bool CanEditSteer { get; }

    /// <summary>What going back to this message did to the files Lumi had changed, shown by the app's own template.</summary>
    object? FileRewind { get; }
    bool HasFileRewind { get; }
}

/// <summary>The answer a message replies to, as its quote shows it.</summary>
public interface IReplyQuote
{
    string ReplyAuthor { get; }
    string ReplyPreview { get; }
    ICommand? OpenReplySourceCommand { get; }
}

/// <summary>A note on part of an answer, as the message that carried it shows it.</summary>
public interface ISentComment
{
    string QuotePreview { get; }
    string Text { get; }
    bool HasText { get; }
    ICommand? OpenCommand { get; }
}

/// <summary>A file someone attached or Lumi made.</summary>
public interface IFileChip : INotifyPropertyChanged
{
    string FileName { get; }

    /// <summary>How big it is, or what kind of file where the size isn't known.</summary>
    string? FileSize { get; }
    IImage? IconImage { get; }
    bool IsPreviewable { get; }
    bool IsEdited { get; }
}

/// <summary>A skill a message used.</summary>
public interface ISkillChip
{
    string Name { get; }
    string? Description { get; }
    ICommand? OpenCommand { get; }
}

/// <summary>Another chat, brought into a message or started by Lumi.</summary>
public interface IChatChip
{
    string Title { get; }
    ICommand? OpenCommand { get; }
}

/// <summary>The chat that sent a message. Its name remains even when it can no longer be opened.</summary>
public interface IMessageSender : IChatChip
{
    string? Caption { get; }
    bool CanOpen { get; }
    ICompanionProfile? Profile => null;
}

/// <summary>How a message asked Lumi to work: on its own, in parallel, with research.</summary>
public interface IRunOptionChip
{
    string Label { get; }
    string IconKey { get; }
}

/// <summary>A chip standing between the messages, where it happened.</summary>
public interface IChipRow
{
    /// <summary>The chip, shown by its own template.</summary>
    object Chip { get; }
}

/// <summary>A page an answer came from (<see cref="AnswerSources"/>).</summary>
public interface IAnswerSource
{
    string Title { get; }
    string? Snippet => null;
    string Domain { get; }
    string Url { get; }

    /// <summary>The site's initial and colour, standing in for its icon.</summary>
    string InitialLetter { get; }
    IBrush AccentBrush { get; }
    ICommand OpenCommand { get; }
}

/// <summary>Something went wrong, with a way to try again where there is one.</summary>
public interface IErrorMessage : INotifyPropertyChanged
{
    string Content { get; }
    ICommand? RetryCommand { get; }
    bool ShowRetryButton { get; }
}

/// <summary>A card where the work waits for the user to allow something.</summary>
public interface IApprovalCard
{
    IApprovalRequest Request { get; }
}

/// <summary>What Lumi wants to do and the answers it takes. Once it has one, the card is a line that says how it went.</summary>
public interface IApprovalRequest : INotifyPropertyChanged
{
    string Title { get; }
    string? IconKey { get; }

    /// <summary>The pill while it waits.</summary>
    string StatusText { get; }

    /// <summary>Why, in Lumi's words.</summary>
    string? Intention { get; }

    /// <summary>The exact thing to allow: a command, a file, a page.</summary>
    string? Subject { get; }
    bool IsCommand { get; }

    /// <summary>What the automatic reviewer made of it.</summary>
    string? ReviewerReason { get; }
    string? CardWarning { get; }

    /// <summary>It asks to go past the sandbox.</summary>
    bool IsEscalation { get; }

    /// <summary>There is more to read before answering: an edit's diff, or a tool's arguments.</summary>
    bool HasAnyDetail { get; }
    bool AreDetailsOpen { get; set; }
    string? Diff { get; }
    bool HasDiff { get; }
    string? Detail { get; }

    string AllowLabel { get; }
    bool ShowAllowOnce { get; }
    bool ShowAllowForChat { get; }
    bool ShowAllowForProject { get; }
    string AllowForProjectShortLabel { get; }

    /// <summary>Allowing lets the sandbox reach one more folder, so that answer leads.</summary>
    bool IsSandboxGrant { get; }
    bool CanTurnOffSandbox { get; }

    /// <summary>What remembering the answer covers.</summary>
    string? RememberHint { get; }
    bool HasRememberHint { get; }

    ICommand AllowOnceCommand { get; }
    ICommand AllowForChatCommand { get; }
    ICommand AllowForProjectCommand { get; }
    ICommand TurnOffSandboxCommand { get; }
    ICommand DenyCommand { get; }

    /// <summary>Denying with a note, which tells Lumi what to do instead.</summary>
    bool IsFeedbackOpen { get; }
    string Feedback { get; set; }
    ICommand OpenFeedbackCommand { get; }
    ICommand CancelFeedbackCommand { get; }
    ICommand SendFeedbackCommand { get; }

    StrataApprovalStatus CardStatus { get; }
    string? ReceiptText { get; }

    /// <summary>Why an answer didn't go through.</summary>
    string? Error { get; }
}

/// <summary>Lumi made or changed a plan.</summary>
public interface IPlanCard : INotifyPropertyChanged
{
    string StatusText { get; }
    ICommand? OpenCommand { get; }
}

/// <summary>What stands for a kind of agent: a letter and a colour.</summary>
public interface IAgentFace
{
    string Initial { get; }

    /// <summary>One of the theme's chart colours, from 1.</summary>
    int AccentIndex { get; }
}

/// <summary>An agent Lumi gave part of the work: one line, with how it stands.</summary>
public interface IAgentRun : IAgentFace, INotifyPropertyChanged
{
    string DisplayName { get; }
    string Title { get; }
    StrataAiToolCallStatus Status { get; }
    string StatusText { get; }
    double DurationMs { get; }
    DateTimeOffset? StartedAt { get; }

    /// <summary>Opens the agent's own work. Null where the app can't show it.</summary>
    ICommand? OpenRunCommand { get; }
}

/// <summary>What an agent's own page says before its work: why it failed, and the task it was given.</summary>
public interface IAgentRunBrief : INotifyPropertyChanged
{
    bool HasError { get; }
    string? ErrorText { get; }
    bool HasPrompt { get; }

    /// <summary>A long task folds to its opening lines until the reader asks for the rest.</summary>
    bool IsPromptLong { get; }
    string PromptPreview { get; }

    /// <summary>The whole task, as markdown. Null while it is folded, so that one is never laid out.</summary>
    string? ExpandedPrompt { get; }
    string PromptToggleLabel { get; }
    ICommand TogglePromptCommand { get; }
}

/// <summary>Agents working at the same time, as one card.</summary>
public interface IAgentGroup : INotifyPropertyChanged
{
    string HeaderLabel { get; }
    string? Meta { get; }
    bool HasFailed { get; }
    bool IsActive { get; }
    bool IsExpanded { get; set; }
    double ProgressValue { get; }

    /// <summary>The agents, as <see cref="IAgentRun"/>.</summary>
    IEnumerable Subagents { get; }
}

/// <summary>What woke a chat without the user: a job on its schedule, its script, or another chat.</summary>
public interface IJobWake : INotifyPropertyChanged
{
    string JobName { get; }

    /// <summary>Why it ran, in a few words.</summary>
    string ReasonText { get; }
    bool IsScheduled { get; }
    bool IsScript { get; }
    bool IsChatEvent { get; }
    bool IsFailed { get; }

    /// <summary>The card only says where a job that has nothing new stands.</summary>
    bool IsStatusLine { get; }
    string DurationText { get; }
    bool HasDuration { get; }
    string BodyText { get; }
    bool HasBody { get; }
    string TimestampText { get; }
    bool HasTimestamp { get; }

    bool IsExpanded { get; }
    ICommand ToggleExpandedCommand { get; }
    string Instructions { get; }
    bool HasInstructions { get; }
    string DisplayOutput { get; }
    bool HasOutput { get; }
    string RunText { get; }
    bool HasRunText { get; }
    bool HasActions { get; }
    string SourceChatTitle { get; }
    bool CanOpenSourceChat { get; }
    ICommand? OpenSourceChatCommand { get; }
    bool CanOpenJob { get; }
    ICommand? OpenJobCommand { get; }
}
