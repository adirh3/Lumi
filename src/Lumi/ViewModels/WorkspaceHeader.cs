using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Lumi.ViewModels;

/// <summary>
/// What the Workspace header shows for the page on screen. Each Workspace view owns one (two windows
/// can show the same chat, each on its own page), so it lives beside the view rather than on the chat.
/// </summary>
public sealed partial class WorkspaceHeader : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverview), nameof(IsFilePreview), nameof(IsApp), nameof(Icon))]
    private WorkspacePage _page = WorkspacePage.Overview;

    /// <summary>The Factory on its page, whose header says how it stands and pauses or resumes it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFactory))]
    private FactoryViewModel? _factory;

    [ObservableProperty] private string _title = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSubtitle))]
    private string? _subtitle;

    /// <summary>The app page shows a canvas that is running (its header offers to close it).</summary>
    [ObservableProperty] private bool _canCloseApp;

    /// <summary>The git changes page shows one file's diff, so the header steps between files.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsGitFileSteps))]
    private bool _isGitFile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsGitFileSteps))]
    private bool _canGoToPreviousGitFile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsGitFileSteps))]
    private bool _canGoToNextGitFile;

    /// <summary>Previous/next only appear when there is somewhere to go.</summary>
    public bool ShowsGitFileSteps => IsGitFile && (CanGoToPreviousGitFile || CanGoToNextGitFile);

    public bool IsOverview => Page == WorkspacePage.Overview;
    public bool IsFilePreview => Page == WorkspacePage.FilePreview;
    public bool IsApp => Page == WorkspacePage.App;
    public bool IsFactory => Factory is not null;
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public Geometry Icon => WorkspaceIconMap.For(Page);
}
