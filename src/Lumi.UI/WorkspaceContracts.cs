using System.ComponentModel;
using System.Windows.Input;

namespace Lumi.UI;

// What the Workspace's overview lists besides the pieces of a chat it shares with the transcript (IRunningAgent,
// IFileChange, ISkillChip, IAnswerSource). Each app's own rows implement these, with the desktop's names.

/// <summary>A job attached to the chat, with how it stands.</summary>
public interface IWorkspaceJob : INotifyPropertyChanged
{
    string Name { get; }
    string Description { get; }

    /// <summary>"Next run tomorrow 08:00 · Every day at 08:00".</summary>
    string MetaText { get; }
    bool IsRunning { get; }
    bool IsFailed { get; }

    /// <summary>It runs, or will.</summary>
    bool IsActiveTile { get; }
    ICommand OpenCommand { get; }
}

/// <summary>A file Lumi delivered.</summary>
public interface IWorkspaceFile : IFileChip
{
    string FilePath { get; }
    ICommand OpenCommand { get; }

    /// <summary>Reads it in the Workspace, by its path, where opening it leaves the app. Null where opening it does that already.</summary>
    ICommand? PreviewCommand { get; }
}

/// <summary>An app or a canvas a tool opened.</summary>
public interface IWorkspaceApp : INotifyPropertyChanged
{
    string Title { get; }
    string Subtitle { get; }
    ICommand OpenCommand { get; }
}
