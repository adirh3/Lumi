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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStrategyPage))]
    private ChatWorkspacePage? _strategyPage;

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
    public bool HasStrategyPage => StrategyPage is not null;
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public Geometry Icon => IconFor(Page);

    internal static Geometry IconFor(WorkspacePage page) => page switch
    {
        WorkspacePage.Plan => WorkspaceIcons.Plan,
        WorkspacePage.Agents => WorkspaceIcons.Agents,
        WorkspacePage.GitChanges => WorkspaceIcons.Changes,
        WorkspacePage.Diff => WorkspaceIcons.Edits,
        WorkspacePage.Skill => WorkspaceIcons.Skills,
        WorkspacePage.FilePreview => WorkspaceIcons.File,
        WorkspacePage.Browser => WorkspaceIcons.Browser,
        WorkspacePage.Desktop => WorkspaceIcons.Desktop,
        WorkspacePage.App => WorkspaceIcons.Apps,
        _ => WorkspaceIcons.Workspace,
    };
}
