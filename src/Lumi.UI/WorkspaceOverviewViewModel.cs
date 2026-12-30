using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.UI;
using StrataTheme.Controls;

namespace Lumi.ViewModels;

/// <summary>
/// The Workspace's home: everything Lumi did in a chat at a glance, the plan, agents, jobs, git changes, delivered files,
/// edits, skills, links, sources, the user's messages and the activity timeline, searchable in one place. A category bar
/// keeps every kind one click away: it narrows the overview to that kind's full list. Each app fills the lists with its own
/// rows, then calls <see cref="Refresh"/>.
/// </summary>
public sealed partial class WorkspaceOverviewViewModel : ObservableObject
{
    private const int PlanPreviewSteps = 3;

    private readonly Action<WorkspaceCategory, GitFileChangeViewModel?> _openPage;
    private readonly bool _hasAgentsPage;
    private readonly IWorkspaceSection[] _chatContent;
    private readonly IWorkspaceSection[] _sections;
    private string? _plan;

    /// <param name="openPage">
    /// Opens a kind's own page: the plan, every agent, the git changes (at one file, if given), the browser or the desktop.
    /// </param>
    /// <param name="hasAgentsPage">The app has a page for every agent. Without one, the overview narrows to them.</param>
    public WorkspaceOverviewViewModel(Action<WorkspaceCategory, GitFileChangeViewModel?> openPage, bool hasAgentsPage)
    {
        _openPage = openPage;
        _hasAgentsPage = hasAgentsPage;
        _chatContent = [Agents, Jobs, Apps, Files, Edits, Skills, Links, Sources, Messages, Activity];
        _sections = [.. _chatContent, GitFiles];
        foreach (var section in _sections)
            section.ShowAllRequested = category => Category = category;
        SetPlan(null);
    }

    /// <summary>Whose Workspace this is. Another chat's starts at its beginning.</summary>
    [ObservableProperty] private object? _chat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private ChatWorkspacePage? _strategyPage;

    // ── Sections (newest first) ──
    public WorkspaceSection<IRunningAgent> Agents { get; } = new(WorkspaceCategory.Agents, 2,
        static (run, q) => Contains(run.DisplayName, q) || Contains(run.Title, q) || Contains(run.ModelDisplayName, q),
        static run => run.Status == StrataAiToolCallStatus.InProgress);
    public WorkspaceSection<IWorkspaceJob> Jobs { get; } = new(WorkspaceCategory.Jobs, 3,
        static (job, q) => Contains(job.Name, q) || Contains(job.Description, q) || Contains(job.MetaText, q),
        static job => job.IsRunning);
    public WorkspaceSection<GitFileChangeViewModel> GitFiles { get; } = new(WorkspaceCategory.Changes, 3,
        static (file, q) => Contains(file.RelativePath, q));
    public WorkspaceSection<IWorkspaceApp> Apps { get; } = new(WorkspaceCategory.Apps, 3,
        static (app, q) => Contains(app.Title, q) || Contains(app.Subtitle, q));
    public WorkspaceSection<IWorkspaceFile> Files { get; } = new(WorkspaceCategory.Files, 3,
        static (file, q) => Contains(file.FileName, q) || Contains(file.FilePath, q));
    public WorkspaceSection<IFileChange> Edits { get; } = new(WorkspaceCategory.Edits, 3,
        static (change, q) => Contains(change.FileName, q) || Contains(change.FilePath, q));
    public WorkspaceSection<ISkillChip> Skills { get; } = new(WorkspaceCategory.Skills, 3,
        static (skill, q) => Contains(skill.Name, q) || Contains(skill.Description, q));
    public WorkspaceSection<IAnswerSource> Links { get; } = new(WorkspaceCategory.Links, 3, MatchesSource);
    public WorkspaceSection<IAnswerSource> Sources { get; } = new(WorkspaceCategory.Sources, 3, MatchesSource);
    public WorkspaceSection<WorkspaceUserMessageItem> Messages { get; } = new(WorkspaceCategory.Messages, 3,
        static (message, q) => Contains(message.Preview, q) || Contains(message.MetaText, q) || Contains(message.NumberLabel, q));
    public WorkspaceSection<WorkspaceActivityItem> Activity { get; } = new(WorkspaceCategory.Activity, 3,
        static (activity, q) => Contains(activity.Title, q) || Contains(activity.Subtitle, q));

    /// <summary>True when this chat produced anything the overview lists. Git is the repository's state, so it is searched
    /// with the rest but never counts as chat content.</summary>
    public bool HasContent => HasPlan || _chatContent.Any(static section => section.TotalCount > 0);

    /// <summary>Nothing to show from this chat, the repository, the browser or the desktop.</summary>
    public bool ShowEmptyState => !HasContent && !HasGit && !HasBrowser && !HasDesktop && StrategyPage is null;

    // ── Category bar: every kind of content one click away ──

    /// <summary>The chips above the overview, in display order. A new kind of content is one chip here plus its section.</summary>
    public IReadOnlyList<WorkspaceCategoryChip> Categories { get; } =
    [
        new(WorkspaceCategory.All, UIText.Lookup("Workspace_All")),
        new(WorkspaceCategory.Plan, UIText.Lookup("Workspace_Plan"), opensPage: true),
        new(WorkspaceCategory.Agents, UIText.Lookup("Workspace_Agents")),
        new(WorkspaceCategory.Jobs, UIText.Lookup("Workspace_Jobs")),
        new(WorkspaceCategory.Changes, UIText.Lookup("Workspace_Changes")),
        new(WorkspaceCategory.Apps, UIText.Lookup("Workspace_Apps")),
        new(WorkspaceCategory.Files, UIText.Lookup("Workspace_Files")),
        new(WorkspaceCategory.Edits, UIText.Lookup("Workspace_Edits")),
        new(WorkspaceCategory.Skills, UIText.Lookup("Workspace_Skills")),
        new(WorkspaceCategory.Links, UIText.Lookup("Workspace_Links")),
        new(WorkspaceCategory.Sources, UIText.Lookup("Workspace_Sources")),
        new(WorkspaceCategory.Messages, UIText.Lookup("Workspace_Messages")),
        new(WorkspaceCategory.Activity, UIText.Lookup("Workspace_Activity")),
        new(WorkspaceCategory.Browser, UIText.Lookup("Browser_Title"), opensPage: true),
        new(WorkspaceCategory.Desktop, UIText.Lookup("Desktop_Title"), opensPage: true),
    ];

    /// <summary>The kind the overview is narrowed to; <see cref="WorkspaceCategory.All"/> shows everything.</summary>
    [ObservableProperty] private WorkspaceCategory _category = WorkspaceCategory.All;

    /// <summary>The chat has a browser page, or a captured window, to show.</summary>
    [ObservableProperty] private bool _hasBrowser;
    [ObservableProperty] private bool _hasDesktop;

    partial void OnHasBrowserChanged(bool value) => Refresh();
    partial void OnHasDesktopChanged(bool value) => Refresh();

    partial void OnCategoryChanged(WorkspaceCategory value)
    {
        foreach (var section in _sections)
            section.SetFocus(value);

        OnPropertyChanged(nameof(ShowAgentsHeading));
        Refresh();
    }

    /// <summary>A chip click: narrow to that kind, or open the page of the plan, the browser or the desktop.</summary>
    [RelayCommand]
    private void SelectCategory(WorkspaceCategory category)
    {
        if (category is WorkspaceCategory.Plan or WorkspaceCategory.Browser or WorkspaceCategory.Desktop)
            _openPage(category, null);
        else
            Category = category == Category ? WorkspaceCategory.All : category;
    }

    /// <summary>From one kind back to everything. False when it shows everything already.</summary>
    public bool ShowEverything()
    {
        if (Category == WorkspaceCategory.All)
            return false;

        Category = WorkspaceCategory.All;
        return true;
    }

    private void RefreshCategories()
    {
        // A kind that emptied (a cleared or rebuilt chat) hands the overview back to everything.
        if (!IsAvailable(Category))
        {
            Category = WorkspaceCategory.All; // re-enters through Refresh
            return;
        }

        foreach (var chip in Categories)
        {
            var section = SectionFor(chip.Category);
            chip.IsAvailable = IsAvailable(chip.Category);
            chip.IsSelected = chip.Category == Category;
            chip.CountLabel = section?.CountLabel;
            chip.IsLive = section?.IsLive == true;
        }
    }

    private bool IsAvailable(WorkspaceCategory category) => category switch
    {
        WorkspaceCategory.All => true,
        WorkspaceCategory.Plan => HasPlan,
        WorkspaceCategory.Changes => HasGit,
        WorkspaceCategory.Browser => HasBrowser,
        WorkspaceCategory.Desktop => HasDesktop,
        _ => SectionFor(category)?.TotalCount > 0,
    };

    private IWorkspaceSection? SectionFor(WorkspaceCategory category)
        => Array.Find(_sections, section => section.Category == category);

    // ── Plan at a glance ──
    [ObservableProperty] private string _planTitle = "";
    [ObservableProperty] private string? _planSummaryText;
    [ObservableProperty] private string? _planProgressLabel;
    [ObservableProperty] private double _planProgress;
    [ObservableProperty] private bool _hasPlanProgress;
    public ObservableCollection<WorkspacePlanStep> PlanSteps { get; } = [];
    public bool HasPlan => _plan is not null;
    public bool HasPlanSteps => PlanSteps.Count > 0;

    /// <summary>A plan written as prose (no bullets) previews its first line instead.</summary>
    public bool HasPlanSummaryText => !HasPlanSteps && !string.IsNullOrWhiteSpace(PlanSummaryText);

    public bool ShowPlan => HasPlan && Category == WorkspaceCategory.All && (!HasSearch || Contains(_plan, SearchText.Trim()));

    /// <summary>The chat's plan, as markdown. Null when it has none.</summary>
    public void SetPlan(string? markdown)
    {
        _plan = markdown;
        var summary = WorkspacePlanSummary.Parse(markdown);
        PlanTitle = summary.Title ?? UIText.Lookup("Plan_Title");
        PlanSummaryText = summary.Summary;
        HasPlanProgress = summary.HasTasks;
        PlanProgress = summary.HasTasks ? summary.CompletedCount * 100d / summary.TaskCount : 0;
        PlanProgressLabel = summary.HasTasks
            ? UIText.Format("Workspace_PlanProgress", summary.CompletedCount, summary.TaskCount)
            : null;

        PlanSteps.Clear();
        foreach (var step in summary.UpcomingSteps(PlanPreviewSteps))
            PlanSteps.Add(step);

        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(HasPlanSteps));
        OnPropertyChanged(nameof(HasPlanSummaryText));
        Refresh();
    }

    [RelayCommand]
    private void OpenPlan() => _openPage(WorkspaceCategory.Plan, null);

    // ── Git changes at a glance ──
    /// <summary>What changed in the repository the chat works in: its branch, totals and kinds.</summary>
    [ObservableProperty] private GitChangesViewModel? _git;

    public bool HasGit => Git is not null;
    public bool ShowGit => HasGit && GitFiles.IsShown;

    public void SetGit(GitChangesViewModel? git)
    {
        Git = git;
        GitFiles.SetItems(git?.AllFiles ?? [], isCut: git?.IsTruncated == true);
        Refresh();
    }

    [RelayCommand]
    private void OpenGit(GitFileChangeViewModel? file) => _openPage(WorkspaceCategory.Changes, file);

    // ── Agents at a glance ──
    /// <summary>"2 running of 5", beside the agents' heading.</summary>
    [ObservableProperty] private string? _agentsSummary;

    /// <summary>The heading leads to every agent, so it goes once they are all here and have no page.</summary>
    public bool ShowAgentsHeading => _hasAgentsPage || !Agents.IsFocused;

    /// <summary>Shows the runs in the order given: running agents lead, then newest first.</summary>
    public void SetAgents(IReadOnlyList<IRunningAgent> ordered, string? summary)
    {
        // Runs update many times a second while agents stream; only a first/last run can change what
        // the rest of the workspace shows. The category bar still follows the count and live dot.
        var hadAgents = Agents.TotalCount > 0;
        Agents.SetItems(ordered);
        AgentsSummary = summary;
        if (hadAgents != (Agents.TotalCount > 0) || HasSearch)
            Refresh();
        else
            RefreshCategories();
    }

    [RelayCommand]
    private void OpenAgents()
    {
        if (_hasAgentsPage)
            _openPage(WorkspaceCategory.Agents, null);
        else
            Category = WorkspaceCategory.Agents;
    }

    // ── Search ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearch))]
    private string _searchText = "";

    public bool HasSearch => !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>True when a search is active but nothing in the workspace matches it.</summary>
    [ObservableProperty] private bool _searchHasNoMatches;

    partial void OnSearchTextChanged(string value)
    {
        foreach (var section in _sections)
            section.SetQuery(value);

        Refresh();
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    /// <summary>Brings the category bar and what shows in line with the lists, once they were filled.</summary>
    public void Refresh()
    {
        RefreshCategories();

        SearchHasNoMatches = HasSearch
            && !ShowPlan
            && !ShowGit
            && !_chatContent.Any(static section => section.IsShown);

        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowPlan));
        OnPropertyChanged(nameof(HasGit));
        OnPropertyChanged(nameof(ShowGit));
    }

    private static bool MatchesSource(IAnswerSource source, string query)
        => Contains(source.Title, query) || Contains(source.Domain, query) || Contains(source.Url, query);

    private static bool Contains(string? haystack, string needle)
        => !string.IsNullOrEmpty(haystack) && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
