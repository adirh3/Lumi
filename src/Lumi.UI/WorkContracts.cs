using System.Collections;
using System.ComponentModel;
using System.Windows.Input;
using StrataTheme.Controls;

namespace Lumi.UI;

// What the shared work templates bind to. Each app's own items implement these: the desktop's from the
// chat's messages, the phone's from what the PC sends. A template shows a contract and nothing else, so
// the same facts look the same in both.

/// <summary>What Lumi thought before acting or answering.</summary>
public interface IReasoning : INotifyPropertyChanged
{
    /// <summary>Its first line, beside the label.</summary>
    string? Summary { get; }
    string Content { get; }
    bool IsActive { get; }
    bool IsExpanded { get; set; }
}

/// <summary>Steps taken together, as one card; a single step stands as a chip of its own.</summary>
public interface IToolGroup : INotifyPropertyChanged
{
    string Label { get; }
    string? Meta { get; }
    string IconKey { get; }
    bool HasFailures { get; }
    bool IsActive { get; }
    bool IsExpanded { get; set; }

    /// <summary>How far along the work is, in percent, or -1 when unknown.</summary>
    double ProgressValue { get; }

    bool IsSingleTool { get; }

    /// <summary>The only step, shown by its own row's template.</summary>
    object? SingleTool { get; }

    /// <summary>The steps at work now, listed in the live card as <see cref="IActivityPreview"/>.</summary>
    IEnumerable ActivityPreview { get; }
    bool HasActivityPreview { get; }

    /// <summary>"+2 more" when more steps are at work than the live card lists.</summary>
    string? AdditionalActivityLabel { get; }

    /// <summary>Every step, each shown by its own row's template.</summary>
    IEnumerable ToolCalls { get; }
}

/// <summary>A step at work, as the live card lists it.</summary>
public interface IActivityPreview
{
    string Label { get; }
    string? Detail { get; }
    string IconKey { get; }

    /// <summary>The detail is a command line, set in the console's typeface.</summary>
    bool IsCommand { get; }

    /// <summary>A plan's steps (<see cref="IPlanStep"/>), listed instead of a label.</summary>
    IEnumerable? Steps { get; }
    bool HasSteps { get; }
    DateTimeOffset? RunningSince { get; }
}

/// <summary>A finished lone step, folded into one chip that opens onto its details.</summary>
public interface ISingleTool : INotifyPropertyChanged
{
    string Label { get; }
    string? Meta { get; }
    string IconKey { get; }
    bool HasError { get; }
    bool IsActive { get; }
    bool IsExpanded { get; set; }

    /// <summary>Opens the step somewhere else instead of in place.</summary>
    ICommand? HeaderCommand { get; }
    ICommand? ShowDiffCommand { get; }
    bool HasDiff { get; }

    /// <summary>What the step was given, as <c>**Key:** value</c> lines, and what it reported.</summary>
    string? InputParameters { get; }
    string? ResultText { get; }
    bool HasDetails { get; }

    IImageStep? ImageStep { get; }
    IPlan? Plan { get; }
    bool IsPlan { get; }
    string? TerminalCommand { get; }
    string? TerminalOutput { get; }
    bool IsTerminal { get; }
}

/// <summary>One step inside a card.</summary>
public interface IToolCall : INotifyPropertyChanged
{
    string ToolName { get; }
    string? LiveDetail { get; }
    string IconKey { get; }
    bool IsCompact { get; }
    StrataAiToolCallStatus Status { get; }
    bool IsExpanded { get; set; }
    ICommand? HeaderCommand { get; }
    ICommand? ShowDiffCommand { get; }
    bool HasDiff { get; }
    string? InputParameters { get; }
    string? ProgressText { get; }
    string? ResultText { get; }
    double DurationMs { get; }
    DateTimeOffset? RunningSince { get; }
}

/// <summary>A command and its output inside a card.</summary>
public interface ITerminalStep : INotifyPropertyChanged
{
    string ToolName { get; }
    string Command { get; }
    string Output { get; }
    StrataAiToolCallStatus Status { get; }
    bool IsRunningInBackground { get; }
    bool IsExpanded { get; set; }
    double DurationMs { get; }
    DateTimeOffset? RunningSince { get; }
}

/// <summary>A plan, listed as its steps (<see cref="IPlanStep"/>).</summary>
public interface IPlan : INotifyPropertyChanged
{
    IEnumerable Steps { get; }
}

/// <summary>One step of a plan: done, being worked on, failed, blocked, or still to come.</summary>
public interface IPlanStep
{
    string Title { get; }
    bool IsDone { get; }
    bool IsCurrent { get; }
    bool IsFailed { get; }
    bool IsBlocked { get; }
}

/// <summary>A step that created images, which each app draws with its own item template.</summary>
public interface IImageStep
{
    IEnumerable Images { get; }
    bool HasImages { get; }
}

/// <summary>The "Worked for" line of a finished turn, folding the work before its answer.</summary>
public interface IWorkSummary : INotifyPropertyChanged
{
    string Label { get; }
    bool HasFailures { get; }
    bool IsExpanded { get; set; }

    /// <summary>The folded items, each shown by its own template.</summary>
    IEnumerable InnerItems { get; }
}

/// <summary>The files a turn changed, with the lines they gained and lost.</summary>
public interface IFileChanges : INotifyPropertyChanged
{
    string Label { get; }
    string TotalStatsAdded { get; }
    string TotalStatsRemoved { get; }
    bool HasTotalRemovals { get; }

    /// <summary>The files, as <see cref="IFileChange"/>.</summary>
    IEnumerable FileChanges { get; }
}

public interface IFileChange : INotifyPropertyChanged
{
    string FilePath { get; }
    string FileName { get; }
    string? DirectoryHint { get; }
    string IconKey { get; }

    /// <summary>Lumi made it rather than changed it, and that in a word.</summary>
    bool IsCreate { get; }
    string ActionLabel { get; }
    string StatsAdded { get; }
    string StatsRemoved { get; }
    bool HasRemovals { get; }

    /// <summary>Null where the app has no diff to open. The row is then only read.</summary>
    ICommand? ShowDiffCommand { get; }
}

/// <summary>Does nothing, for a row that opens nothing: a button without a command would be drawn as disabled.</summary>
public sealed class NoCommand : ICommand
{
    public static readonly NoCommand Instance = new();

    event EventHandler? ICommand.CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter)
    {
    }
}

/// <summary>An answer whose interactive blocks are live; every other text only previews them.</summary>
public interface IInteractiveAnswer
{
    IReadOnlyDictionary<string, string>? InteractionStates { get; }
}