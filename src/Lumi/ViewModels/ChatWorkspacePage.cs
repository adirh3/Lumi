using System.ComponentModel;
using Avalonia.Controls.Templates;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Lumi.ViewModels;

/// <summary>
/// An optional default page shared by related chats. Templates build separate controls per window;
/// the key preserves navigation and dismissal while switching between those chats.
/// </summary>
public abstract partial class ChatWorkspacePage : ObservableObject
{
    public abstract Guid Key { get; }
    public abstract string Title { get; }
    public abstract double AutoOpenWidth { get; }
    public abstract IDataTemplate PageTemplate { get; }
    public abstract IDataTemplate ChatActionTemplate { get; }
    public abstract IDataTemplate HeaderActionsTemplate { get; }
    public abstract IDataTemplate OverviewTemplate { get; }

    [ObservableProperty] private string? _status;
}

/// <summary>Where a person's Pause, Resume and Cancel commands go when they control more than a single session.</summary>
internal interface IChatPauseTarget : INotifyPropertyChanged
{
    bool NeedsResume { get; }
    string InterruptedTitle { get; }
    string InterruptedDescription { get; }
    Task<string?> SetPausedAsync(bool paused);
    Task<string?> CancelPausedAsync();
}
