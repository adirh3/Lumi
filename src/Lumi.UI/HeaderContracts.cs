using System.Collections;
using System.ComponentModel;
using System.Windows.Input;

namespace Lumi.UI;

// What a chat's header shows, with the cards it opens, as the shared pieces bind to it. Each app's own view models
// implement these, with the desktop's names.

/// <summary>Who a chat is: its mark, title and project on the header's pill, and what else it holds on top of its menu.</summary>
public interface IChatFacts : INotifyPropertyChanged
{
    string? CurrentChatTitle { get; }

    /// <summary>Null when it has neither a project nor an agent: the title stands on its own.</summary>
    ChatMark? HeaderMark { get; }
    string? ProjectBadgeText { get; }

    /// <summary>Lumi works in it: the mark wears a dot that breathes.</summary>
    bool IsBusy { get; }

    string? AgentBadgeText { get; }
    string? SelectedAgentGlyph { get; }
    string? HeaderModelText { get; }

    /// <summary>When it started, how long it is and what it produced.</summary>
    string? HeaderDetailsText { get; }
}

/// <summary>Where a chat works: its branch and folder, in the project's own checkout or in a worktree, and what changed there.</summary>
public interface ICheckout : INotifyPropertyChanged
{
    string GitBranchLabel { get; }
    string? GitFolderName { get; }
    bool IsWorktreeMode { get; }
    string GitCheckoutModeLabel { get; }

    /// <summary>The chat has started. Before that, its card leads with the choice of checkout instead of what changed.</summary>
    bool IsChatVisible { get; }
    string GitChangesLabel { get; }
    IChangeTotals? WorkspaceGit { get; }
}

/// <summary>Where a chat that hasn't started will work, beside its project on the composer.</summary>
public interface INewChatCheckout : ICheckout
{
    bool ShowComposerCheckout { get; }

    /// <summary>It starts in a worktree that is made then, from the branch and clean.</summary>
    bool IsWorktreePending { get; }
    bool IsRefreshingGitStatus { get; }
    bool ShowCheckoutChanges { get; }
    ICommand ShowGitChangesCommand { get; }
}

/// <summary>How much changed in a checkout.</summary>
public interface IChangeTotals
{
    string TotalFilesLabel { get; }
    bool HasTotalStats { get; }
    string TotalAddedLabel { get; }
    string TotalRemovedLabel { get; }
}

/// <summary>How full a chat's context window is, what fills it, and the way to make room in it.</summary>
public interface IContextWindow : INotifyPropertyChanged
{
    int ContextUsagePercent { get; }

    /// <summary>The ring's arc, in degrees.</summary>
    double ContextUsageSweep { get; }

    /// <summary>It is filling up: the ring warms and says how full it is.</summary>
    bool IsContextUsageHigh { get; }

    string? ContextModelDisplay { get; }
    string ContextDetailsTierDisplay { get; }
    string ContextHealthDisplay { get; }
    string TokenUsageSummary { get; }
    string ContextUsageDetailDisplay { get; }
    string ContextRemainingDisplay { get; }
    bool HasContextCompactionThreshold { get; }
    string ContextCompactionHeadroomDisplay { get; }

    /// <summary>What fills it: the conversation, the instructions and the tools, as <see cref="IContextShare"/>.</summary>
    IEnumerable ContextBreakdownItems { get; }
    bool HasContextBreakdown { get; }

    bool IsContextPanelBusy { get; }
    bool HasContextDetailsError { get; }
    string? ContextDetailsError { get; }
    bool HasContextLastCompactionDisplay { get; }
    string? ContextLastCompactionDisplay { get; }

    string? SessionCostDisplay => null;
    bool ShowsCopilotCreditUsage { get; }
    string? CopilotCreditsDisplay { get; }
    string CopilotCreditUsageDetail { get; }

    bool CanRefreshContextDetails { get; }
    ICommand RefreshContextDetailsCommand { get; }
    bool CanCompactContext { get; }
    ICommand CompactContextCommand { get; }
}

/// <summary>One part of what fills a context window.</summary>
public interface IContextShare
{
    string Label { get; }
    string ShareDisplay { get; }
    string TokensDisplay { get; }
}

/// <summary>What still runs in a chat: summed up on the header's pill, and listed with the way to stop it on its card.</summary>
public interface IRunningWork : INotifyPropertyChanged
{
    string HeaderRunningText { get; }

    /// <summary>The first few agents at work, as <see cref="IAgentFace"/>.</summary>
    IEnumerable HeaderRunningAgents { get; }
    bool HasRunningSubagents { get; }
    bool HasRunningCommands { get; }

    string BackgroundActivityText { get; }

    /// <summary>Everything that runs, as <see cref="IRunningTask"/>.</summary>
    IEnumerable RunningSessionActivities { get; }
    bool HasRunningSessionActivities { get; }
    bool HasBackgroundActivityNotice { get; }
    string? BackgroundActivityNotice { get; }
    ICommand StopGenerationCommand { get; }
}

/// <summary>An agent at work that has its own line in the chat, with what it is doing right now.</summary>
public interface IRunningAgent : IAgentRun
{
    string? ModelDisplayName { get; }
    string? LatestActivityText { get; }

    /// <summary>In percent, or negative while unknown.</summary>
    double ProgressValue { get; }
}

/// <summary>A command, an agent or another task that runs. Its row opens an agent's run, or shows the newest output.</summary>
public interface IRunningTask : INotifyPropertyChanged
{
    /// <summary>What the row draws: the task itself, or the <see cref="IRunningAgent"/> it is.</summary>
    object Presented { get; }
    ICommand ActivateCommand { get; }

    string Title { get; }

    /// <summary>Who runs it: the agent's name, or the kind of task.</summary>
    string Owner { get; }
    string Initial { get; }
    int AccentIndex { get; }
    bool IsCommand { get; }

    /// <summary>The command line, the agent's model, or more about the task.</summary>
    string Detail { get; }

    /// <summary>What it is doing right now.</summary>
    string? Activity { get; }
    DateTimeOffset StartedAt { get; }

    /// <summary>In percent, or negative while unknown.</summary>
    double ProgressValue { get; }

    bool CanExpand { get; }
    bool IsExpanded { get; }
    string? Output { get; }
}