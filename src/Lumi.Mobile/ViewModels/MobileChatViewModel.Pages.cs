using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.UI;
using Lumi.ViewModels;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// The chat's plan, what one agent did, or a skill's instructions, on a page of its own: in a desktop window, and wherever the
/// Workspace led to it. A page keeps what it shows until its pane is gone.
/// </summary>
/// <param name="kind">The plan, the agents or the skills.</param>
public sealed partial class ChatPageViewModel(WorkspaceCategory kind, ICommand back, ICommand close) : ObservableObject
{
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string? _subtitle;

    /// <summary>The plan, or the instructions.</summary>
    [ObservableProperty] private string? _text;
    [ObservableProperty] private AgentRunViewModel? _run;

    /// <summary>In place of the instructions: that they are on their way, or didn't come.</summary>
    [ObservableProperty] private string? _note;

    internal WorkspaceCategory Kind => kind;
    public Geometry Icon => WorkspaceIconMap.For(kind);
    public ICommand BackCommand => back;
    public ICommand CloseCommand => close;

    internal ChatPageViewModel Show(string? plan)
    {
        var summary = WorkspacePlanSummary.Parse(plan);
        Title = summary.Title ?? Strings.Get("Plan");
        Subtitle = summary.HasTasks ? UIText.Format("Workspace_PlanProgress", summary.CompletedCount, summary.TaskCount) : null;
        Text = Strings.LocalizeMobileTruncation(plan);
        return this;
    }

    internal void ShowSkill(string? instructions)
    {
        Text = Strings.LocalizeMobileTruncation(instructions);
        Note = instructions is null ? Strings.Get("LibraryFullDetailsFailed") : null;
    }

    internal ChatPageViewModel Show(AgentRunViewModel run)
    {
        Title = run.DisplayName;
        Subtitle = UIText.Lookup("Workspace_Agents");
        Run = run;
        return this;
    }
}

/// <summary>The chat's plan, after its last answer.</summary>
public sealed class PlanCardViewModel(ICommand open) : TranscriptItemViewModel("plan", "plan"), IPlanCard
{
    public string StatusText => Strings.Get("Plan");
    public ICommand? OpenCommand { get; } = open;
}

// The chat's plan and what an agent did: a sheet over the chat on a phone, a panel beside it where two panes fit, and in a
// desktop window, or once the Workspace is open, a page where a file opens.
public sealed partial class MobileChatViewModel
{
    [ObservableProperty] private string? _planContent;

    /// <summary>The plan is open. Chat-level state, opened from the chat's title, its details or the plan's chip.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet), nameof(HasSidePanelOpen), nameof(IsPlanSheetOpen))]
    private bool _isPlanOpen;

    /// <summary>What an agent was asked and what it answered is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet), nameof(HasSidePanelOpen), nameof(IsAgentSheetOpen))]
    private bool _isAgentOpen;

    /// <summary>The agent that is open. It stays while its sheet slides away.</summary>
    [ObservableProperty] private AgentRunViewModel? _selectedAgent;

    /// <summary>
    /// With room for two panes, the plan and an agent's work open as a panel beside the chat rather than a sheet
    /// over it, so the conversation stays readable and the composer usable.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet), nameof(HasSidePanelOpen))]
    private bool _useSidePanels;

    /// <summary>The one of the two, or the skill, that is open where a file opens.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    private ChatPageViewModel? _page;

    private PlanCardViewModel? _planCard;

    /// <summary>A supporting panel is open beside the chat.</summary>
    public bool HasSidePanelOpen => UseSidePanels && (IsPlanSheetOpen || IsAgentSheetOpen);

    /// <summary>The plan's and the agent's sheets, for one that has no page.</summary>
    public bool IsPlanSheetOpen
    {
        get => IsPlanOpen && Page is null;
        set => IsPlanOpen = value;
    }

    public bool IsAgentSheetOpen
    {
        get => IsAgentOpen && Page is null;
        set => IsAgentOpen = value;
    }

    public bool HasPlan => !string.IsNullOrWhiteSpace(PlanContent);

    [RelayCommand]
    private void OpenPlan() => IsPlanOpen = true;

    partial void OnPlanContentChanged(string? value)
    {
        OnPropertyChanged(nameof(HasPlan));
        PlacePlan();

        // A plan that disappears must not leave an empty sheet hanging over the conversation.
        if (!HasPlan)
            IsPlanOpen = false;
        else if (Page is { Kind: WorkspaceCategory.Plan } page)
            page.Show(value);
    }

    partial void OnIsPlanOpenChanged(bool value)
    {
        if (value)
            OpenPage(() => NewPage(WorkspaceCategory.Plan).Show(PlanContent), other: () => IsAgentOpen = false);
        else if (Page is { Kind: WorkspaceCategory.Plan })
            Page = null;
    }

    partial void OnIsAgentOpenChanged(bool value)
    {
        if (value)
            OpenPage(() => SelectedAgent is { } run ? NewPage(WorkspaceCategory.Agents).Show(run) : null, other: () => IsPlanOpen = false);
        else
        {
            SelectedAgent?.SetOpen(false);
            if (Page is { Kind: WorkspaceCategory.Agents })
                Page = null;
        }
    }

    partial void OnSelectedAgentChanged(AgentRunViewModel? value)
    {
        if (value is not null && Page is { Kind: WorkspaceCategory.Agents } page)
            page.Show(value);
    }

    private ChatPageViewModel NewPage(WorkspaceCategory kind) => new(kind, LeavePaneCommand, CloseWorkspaceCommand);

    /// <summary>Opens a skill's page. Its instructions are read by who asked for it.</summary>
    internal ChatPageViewModel OpenSkillPage(string name)
    {
        var page = NewPage(WorkspaceCategory.Skills);
        page.Title = name;
        page.Subtitle = UIText.Lookup("Workspace_Skill");
        page.Note = Strings.Get("LoadingDetails");
        Page = page;
        IsPlanOpen = IsAgentOpen = false;
        ClosePane();
        return page;
    }

    /// <summary>
    /// Beside the chat there is room for one thing, as on the desktop: what opens takes the other's place, so neither lands
    /// hidden underneath. The page is there first, so its pane is never empty between the two.
    /// </summary>
    private void OpenPage(Func<ChatPageViewModel?> page, Action other)
    {
        if (ShowsLikePc || Workspace is not null)
            Page = page();
        else if (!UseSidePanels)
            return;

        other();
        ClosePane();
    }

    /// <summary>What opens in the pane takes the place of a page there, and of the plan or the agent beside the chat.</summary>
    private void LeavePages()
    {
        if (UseSidePanels || Page is not null)
            IsPlanOpen = IsAgentOpen = false;
        Page = null;
    }

    private void OpenAgent(AgentRunViewModel agent)
    {
        SelectedAgent?.SetOpen(false);
        SelectedAgent = agent;
        IsAgentOpen = true;
        agent.SetOpen(true);
    }

    /// <summary>The open agent stays the one its line shows, though that is drawn anew or folds with the work around it.</summary>
    private void FollowOpenAgent()
    {
        if (!IsAgentOpen || SelectedAgent is not { } open)
            return;

        var line = FindAgent(open.Id);
        if (line is null)
            open.ReadAgain();
        else if (!ReferenceEquals(line, open))
        {
            line.OpenInPlaceOf(open);
            SelectedAgent = line;
        }
    }

    private void ResetAgent()
    {
        IsAgentOpen = false;
        SelectedAgent = null;
    }

    /// <summary>
    /// As on the desktop, a chip after the chat's last answer opens its plan. While Lumi works on the next one it stays
    /// where it is. An earlier page of the conversation has none.
    /// </summary>
    private void PlacePlan()
    {
        var place = !HasPlan || !IsLatestWindow || IsCompanion ? null
            : Turns.LastOrDefault(static turn => turn.HasFinalAnswer) ?? (IsBusy ? null : Turns.LastOrDefault());
        foreach (var turn in Turns)
            turn.PlanCard = ReferenceEquals(turn, place) ? _planCard ??= new PlanCardViewModel(OpenPlanCommand) : null;
    }
}
